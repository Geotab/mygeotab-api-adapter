using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Npgsql;
using Polly;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="UnitOfWorkPartialCommitDatabaseTests"/> one at a time, because they share one database.
    /// </summary>
    [CollectionDefinition(nameof(UnitOfWorkPartialCommitDatabaseTestCollection), DisableParallelization = true)]
    public class UnitOfWorkPartialCommitDatabaseTestCollection
    {
    }

    /// <summary>
    /// Runs a reference processor's Step 2 against a real database, as DeviceProcessor2 does it: inside the transaction
    /// retry policy, one <see cref="UnitOfWork"/> runs the Devices2 merge on the base connection and updates the
    /// service's tracking row on the bulk connection. Between the merge and the commit, the bulk connection's session is
    /// ended from another connection, so that the base transaction commits and the bulk commit then fails - a partial
    /// commit. The merge is a refresh's (it marks every device missing from the staging table as deleted) and empties the
    /// staging table as its last statement, so running it again on top of the committed attempt would mark every device
    /// deleted.
    /// <para>
    /// Opt-in, because each test needs a database it may change: set MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch adapter database at
    /// the current version. Without a connection string, a test is skipped. A test refuses to run if the database holds
    /// devices or service tracking rows that these tests didn't create, which means that the adapter has used it, or that
    /// another test run used it at the same time (see <see cref="GcapDatabaseTestSupport"/>). A test
    /// stages, merges and deletes the devices with ids 990000001 to 990000005, sets the DeviceProcessor2 tracking row, and
    /// its refresh merges mark the NoDevice placeholder deleted; afterwards it deletes its devices and staged rows, and
    /// puts the tracking row and the placeholder back as they were. The login must be able to end its own sessions and
    /// see them end: on SQL Server, KILL needs ALTER ANY CONNECTION, and seeing another session needs VIEW SERVER STATE.
    /// </para>
    /// </summary>
    [Collection(nameof(UnitOfWorkPartialCommitDatabaseTestCollection))]
    public class UnitOfWorkPartialCommitDatabaseTests
    {
        internal const string MergeFunctionSQL_Postgres = @"SELECT public.""spMerge_stg_Devices2""(@SetEntityStatusDeletedForMissingDevices::boolean);";
        internal const string MergeProcedureSQL_SQLServer = @"EXEC [dbo].[spMerge_stg_Devices2] @SetEntityStatusDeletedForMissingDevices = @SetEntityStatusDeletedForMissingDevices;";
        internal const string ServiceId = "DeviceProcessor2";
        internal const long FirstTestDeviceId = 990000001;
        internal const int TestDeviceCount = 5;
        internal const long LastTestDeviceId = FirstTestDeviceId + TestDeviceCount - 1;
        // Unspecified, so that PostgreSQL stores it as-is in a timestamp without time zone, and it compares equal as read back.
        internal static readonly DateTime TrackingTimeBeforeTest = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        /// <summary>
        /// The service's tracking row as stored, so that it can be put back exactly (<see cref="DbOServiceTracking2"/>
        /// reports a null EntitiesLastProcessedUtc as a default date).
        /// </summary>
        sealed class TrackingRow
        {
            public string ServiceId { get; set; }
            public string AdapterVersion { get; set; }
            public string AdapterMachineName { get; set; }
            public DateTime? EntitiesLastProcessedUtc { get; set; }
            public long? LastProcessedFeedVersion { get; set; }
            public DateTime RecordLastChangedUtc { get; set; }
        }

        /// <summary>
        /// A Devices2 row with a negative id - the NoDevice placeholder - and what a refresh merge changes in it.
        /// </summary>
        sealed class PlaceholderDevice
        {
            public long id { get; set; }
            public int EntityStatus { get; set; }
            public DateTime RecordLastChangedUtc { get; set; }
        }

        /// <summary>
        /// Refuses a database that the adapter has used, then captures what a test changes in it, so that
        /// <see cref="DisposeAsync"/> can put it back: the service's tracking row, or its absence, and the placeholder rows
        /// in Devices2, which a refresh merge marks deleted. The test's own devices and staged rows are deleted. A run
        /// that is stopped before it restores leaves the database changed, and the next run starts from there.
        /// </summary>
        internal sealed class DatabaseRestorer : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly TrackingRow trackingRow;
            readonly List<PlaceholderDevice> placeholderDevices;

            DatabaseRestorer(string provider, string connectionString, TrackingRow trackingRow, List<PlaceholderDevice> placeholderDevices)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                this.trackingRow = trackingRow;
                this.placeholderDevices = placeholderDevices;
            }

            public static async Task<DatabaseRestorer> CaptureAsync(string provider, string connectionString)
            {
                using var connection = OpenConnection(provider, connectionString);
                var foreignDevices = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM public.""Devices2"" WHERE id >= 0 AND id NOT BETWEEN @First AND @Last;",
                    "SELECT COUNT(*) FROM [dbo].[Devices2] WHERE id >= 0 AND id NOT BETWEEN @First AND @Last;"),
                    new { First = FirstTestDeviceId, Last = LastTestDeviceId });
                var foreignTrackingRows = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM public.""OServiceTracking2"" WHERE ""ServiceId"" <> @ServiceId;",
                    "SELECT COUNT(*) FROM [dbo].[OServiceTracking2] WHERE ServiceId <> @ServiceId;"), new { ServiceId });
                Assert.True(foreignDevices == 0 && foreignTrackingRows == 0, $"The database holds {foreignDevices} device(s) and {foreignTrackingRows} service tracking row(s) that these tests didn't create, so the adapter has used it, or another test run used it at the same time. Point the tests at a scratch adapter database that one test run uses at a time.");

                var trackingRow = await connection.QuerySingleOrDefaultAsync<TrackingRow>(Sql(provider,
                    @"SELECT ""ServiceId"", ""AdapterVersion"", ""AdapterMachineName"", ""EntitiesLastProcessedUtc"", ""LastProcessedFeedVersion"", ""RecordLastChangedUtc"" FROM public.""OServiceTracking2"" WHERE ""ServiceId"" = @ServiceId;",
                    "SELECT ServiceId, AdapterVersion, AdapterMachineName, EntitiesLastProcessedUtc, LastProcessedFeedVersion, RecordLastChangedUtc FROM [dbo].[OServiceTracking2] WHERE ServiceId = @ServiceId;"), new { ServiceId });
                var placeholderDevices = await connection.QueryAsync<PlaceholderDevice>(Sql(provider,
                    @"SELECT id, ""EntityStatus"", ""RecordLastChangedUtc"" FROM public.""Devices2"" WHERE id < 0;",
                    "SELECT id, EntityStatus, RecordLastChangedUtc FROM [dbo].[Devices2] WHERE id < 0;"));
                return new DatabaseRestorer(provider, connectionString, trackingRow, placeholderDevices.ToList());
            }

            public async ValueTask DisposeAsync()
            {
                // Each step is attempted even if an earlier one fails, and the failures are reported together.
                var failures = new List<Exception>();
                async Task AttemptAsync(Func<Task> step)
                {
                    try
                    {
                        await step();
                    }
                    catch (Exception exception)
                    {
                        failures.Add(exception);
                    }
                }

                using var connection = OpenConnection(provider, connectionString);
                await AttemptAsync(() => connection.ExecuteAsync(Sql(provider, @"TRUNCATE TABLE public.""stg_Devices2"";", "TRUNCATE TABLE [dbo].[stg_Devices2];")));
                await AttemptAsync(() => connection.ExecuteAsync(Sql(provider,
                    @"DELETE FROM public.""Devices2"" WHERE id BETWEEN @First AND @Last;",
                    "DELETE FROM [dbo].[Devices2] WHERE id BETWEEN @First AND @Last;"), new { First = FirstTestDeviceId, Last = LastTestDeviceId }));
                // Dates are sent as datetime2: Dapper sends a DateTime as datetime, which SQL Server rounds to a 300th of a second.
                foreach (var placeholderDevice in placeholderDevices)
                {
                    var placeholderParameters = new DynamicParameters();
                    placeholderParameters.Add(nameof(PlaceholderDevice.id), placeholderDevice.id, DbType.Int64);
                    placeholderParameters.Add(nameof(PlaceholderDevice.EntityStatus), placeholderDevice.EntityStatus, DbType.Int32);
                    placeholderParameters.Add(nameof(PlaceholderDevice.RecordLastChangedUtc), placeholderDevice.RecordLastChangedUtc, DbType.DateTime2);
                    await AttemptAsync(() => connection.ExecuteAsync(Sql(provider,
                        @"UPDATE public.""Devices2"" SET ""EntityStatus"" = @EntityStatus, ""RecordLastChangedUtc"" = @RecordLastChangedUtc WHERE id = @id;",
                        "UPDATE [dbo].[Devices2] SET EntityStatus = @EntityStatus, RecordLastChangedUtc = @RecordLastChangedUtc WHERE id = @id;"), placeholderParameters));
                }
                if (trackingRow == null)
                {
                    await AttemptAsync(() => connection.ExecuteAsync(Sql(provider,
                        @"DELETE FROM public.""OServiceTracking2"" WHERE ""ServiceId"" = @ServiceId;",
                        "DELETE FROM [dbo].[OServiceTracking2] WHERE ServiceId = @ServiceId;"), new { ServiceId }));
                }
                else
                {
                    var trackingParameters = new DynamicParameters();
                    trackingParameters.Add(nameof(TrackingRow.ServiceId), trackingRow.ServiceId, DbType.String);
                    trackingParameters.Add(nameof(TrackingRow.AdapterVersion), trackingRow.AdapterVersion, DbType.String);
                    trackingParameters.Add(nameof(TrackingRow.AdapterMachineName), trackingRow.AdapterMachineName, DbType.String);
                    trackingParameters.Add(nameof(TrackingRow.EntitiesLastProcessedUtc), trackingRow.EntitiesLastProcessedUtc, DbType.DateTime2);
                    trackingParameters.Add(nameof(TrackingRow.LastProcessedFeedVersion), trackingRow.LastProcessedFeedVersion, DbType.Int64);
                    trackingParameters.Add(nameof(TrackingRow.RecordLastChangedUtc), trackingRow.RecordLastChangedUtc, DbType.DateTime2);
                    await AttemptAsync(() => connection.ExecuteAsync(Sql(provider,
                        @"UPDATE public.""OServiceTracking2"" SET ""AdapterVersion"" = @AdapterVersion, ""AdapterMachineName"" = @AdapterMachineName, ""EntitiesLastProcessedUtc"" = @EntitiesLastProcessedUtc, ""LastProcessedFeedVersion"" = @LastProcessedFeedVersion, ""RecordLastChangedUtc"" = @RecordLastChangedUtc WHERE ""ServiceId"" = @ServiceId;",
                        "UPDATE [dbo].[OServiceTracking2] SET AdapterVersion = @AdapterVersion, AdapterMachineName = @AdapterMachineName, EntitiesLastProcessedUtc = @EntitiesLastProcessedUtc, LastProcessedFeedVersion = @LastProcessedFeedVersion, RecordLastChangedUtc = @RecordLastChangedUtc WHERE ServiceId = @ServiceId;"), trackingParameters));
                }

                if (failures.Count != 0)
                {
                    throw new AggregateException("The database could not be put back as it was before the test.", failures);
                }
            }
        }

        /// <summary>
        /// The scratch database's connection string for the <paramref name="provider"/>, or a skip if none was supplied.
        /// </summary>
        internal static string ConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch adapter database to run this test.");
            }
            return connectionString;
        }

        internal static DbConnection OpenConnection(string provider, string connectionString)
        {
            DbConnection connection = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
            connection.Open();
            return connection;
        }

        internal static IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> CreateContext(string provider, string connectionString, int timeoutSecondsForDatabaseTasks = 30)
        {
            var connectionInfo = new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, timeoutSecondsForDatabaseTasks);
            return new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo)));
        }

        internal static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        /// <summary>
        /// Empties the staging table, removes the test devices and sets the service's tracking row to
        /// <see cref="TrackingTimeBeforeTest"/>. Run after <see cref="DatabaseRestorer.CaptureAsync"/>, which refuses a
        /// database that the adapter has used.
        /// </summary>
        internal static async Task ResetDatabaseAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider, @"TRUNCATE TABLE public.""stg_Devices2"";", "TRUNCATE TABLE [dbo].[stg_Devices2];"));
            await connection.ExecuteAsync(Sql(provider,
                @"DELETE FROM public.""Devices2"" WHERE id BETWEEN @First AND @Last;",
                "DELETE FROM [dbo].[Devices2] WHERE id BETWEEN @First AND @Last;"), new { First = FirstTestDeviceId, Last = LastTestDeviceId });
            await connection.ExecuteAsync(Sql(provider,
                @"UPDATE public.""OServiceTracking2"" SET ""EntitiesLastProcessedUtc"" = @Time, ""RecordLastChangedUtc"" = @Time WHERE ""ServiceId"" = @ServiceId;
                  INSERT INTO public.""OServiceTracking2"" (""ServiceId"", ""EntitiesLastProcessedUtc"", ""RecordLastChangedUtc"")
                  SELECT @ServiceId, @Time, @Time WHERE NOT EXISTS (SELECT 1 FROM public.""OServiceTracking2"" WHERE ""ServiceId"" = @ServiceId);",
                @"UPDATE [dbo].[OServiceTracking2] SET EntitiesLastProcessedUtc = @Time, RecordLastChangedUtc = @Time WHERE ServiceId = @ServiceId;
                  INSERT INTO [dbo].[OServiceTracking2] (ServiceId, EntitiesLastProcessedUtc, RecordLastChangedUtc)
                  SELECT @ServiceId, @Time, @Time WHERE NOT EXISTS (SELECT 1 FROM [dbo].[OServiceTracking2] WHERE ServiceId = @ServiceId);"),
                new { ServiceId, Time = TrackingTimeBeforeTest });
        }

        internal static List<DbStgDevice2> TestDevices()
        {
            var changedUtc = DateTime.UtcNow;
            return Enumerable.Range(0, TestDeviceCount).Select(index => new DbStgDevice2
            {
                id = FirstTestDeviceId + index,
                GeotabId = $"bT{index + 1}",
                ActiveFrom = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                DeviceType = "GO9",
                LicensePlate = $"TEST{index + 1}",
                LicenseState = "ON",
                Name = $"Test device {index + 1}",
                SerialNumber = $"G9TEST00000{index + 1}",
                VIN = $"TESTVIN{index + 1}",
                EntityStatus = 1,
                RecordLastChangedUtc = changedUtc,
                DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert
            }).ToList();
        }

        /// <summary>
        /// Step 1 of DeviceProcessor2: stages the test devices, on the bulk connection.
        /// </summary>
        internal static async Task StageTestDevicesAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            var persister = new GenericEntityPersister<DbStgDevice2>(new EntityPersistenceLogger());
            using var cancellationTokenSource = new CancellationTokenSource();
            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            await persister.PersistEntitiesToDatabaseAsync(context, TestDevices(), cancellationTokenSource, Logging.LogLevel.Debug);
            await unitOfWork.CommitAsync();
        }

        /// <summary>
        /// Runs the Devices2 merge in a unit of work of its own.
        /// </summary>
        internal static async Task MergeAsync(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, bool setEntityStatusDeletedForMissingDevices)
        {
            var stagingRepo = new BaseRepository<DbStgDevice2>(context);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            var parameters = new[] { new { SetEntityStatusDeletedForMissingDevices = setEntityStatusDeletedForMissingDevices } };
            await stagingRepo.ExecuteAsync(Sql(provider, MergeFunctionSQL_Postgres, MergeProcedureSQL_SQLServer), parameters, cancellationTokenSource);
            await unitOfWork.CommitAsync();
        }

        /// <summary>
        /// Ends the session of the unit of work's bulk connection from another connection. The server rolls back the
        /// bulk transaction, and the bulk connection's next request - its commit - fails.
        /// </summary>
        internal static async Task EndBulkSessionAsync(string provider, string connectionString, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            DbConnection bulkConnection = provider == "PostgreSQL" ? context.GetNpgsqlConnection() : context.GetSqlConnection();
            DbTransaction bulkTransaction = provider == "PostgreSQL" ? context.GetNpgsqlTransaction() : context.GetSqlTransaction();
            var sessionId = await bulkConnection.ExecuteScalarAsync<int>(Sql(provider, "SELECT pg_backend_pid();", "SELECT @@SPID;"), transaction: bulkTransaction);
            await EndSessionAsync(provider, connectionString, sessionId);
        }

        /// <summary>
        /// Ends the session of the unit of work's base connection from another connection. The server rolls back the base
        /// transaction, and the base connection's next request - its commit, the first of the two - fails, before anything
        /// is committed.
        /// </summary>
        internal static async Task EndBaseSessionAsync(string provider, string connectionString, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            var sessionId = await context.GetConnection().ExecuteScalarAsync<int>(Sql(provider, "SELECT pg_backend_pid();", "SELECT @@SPID;"), transaction: context.GetTransaction());
            await EndSessionAsync(provider, connectionString, sessionId);
        }

        /// <summary>
        /// Ends the session <paramref name="sessionId"/> from another connection, and waits until the server has ended it, so
        /// that the next request on that session's connection fails.
        /// </summary>
        internal static async Task EndSessionAsync(string provider, string connectionString, int sessionId)
        {
            using var adminConnection = OpenConnection(provider, connectionString);
            string sessionExistsSql;
            object sessionParameters;
            // A session id can be reused as soon as it is free - a SQL Server session id, or the operating system process id
            // of a PostgreSQL backend - so the session is told apart by the time it started too.
            if (provider == "PostgreSQL")
            {
                var backendStart = await adminConnection.ExecuteScalarAsync<string>("SELECT backend_start::text FROM pg_stat_activity WHERE pid = @SessionId;", new { SessionId = sessionId });
                Assert.True(backendStart != null, $"Session {sessionId} isn't visible to the test's login.");
                sessionExistsSql = "SELECT COUNT(*) FROM pg_stat_activity WHERE pid = @SessionId AND backend_start::text = @BackendStart;";
                sessionParameters = new { SessionId = sessionId, BackendStart = backendStart };
                await adminConnection.ExecuteScalarAsync<bool>("SELECT pg_terminate_backend(@SessionId);", new { SessionId = sessionId });
            }
            else
            {
                var loginTime = await adminConnection.ExecuteScalarAsync<DateTime?>("SELECT login_time FROM sys.dm_exec_sessions WHERE session_id = @SessionId;", new { SessionId = sessionId });
                Assert.True(loginTime != null, $"Session {sessionId} isn't visible to the test's login, which needs VIEW SERVER STATE to see it end.");
                sessionExistsSql = "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = @SessionId AND login_time = @LoginTime;";
                sessionParameters = new { SessionId = sessionId, LoginTime = loginTime };
                await adminConnection.ExecuteAsync($"KILL {sessionId};");
            }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await adminConnection.ExecuteScalarAsync<long>(sessionExistsSql, sessionParameters) != 0)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Session {sessionId} had not ended 30 seconds after it was ended.");
                }
                await Task.Delay(50);
            }
        }

        internal sealed record StepOutcome(int Attempts, Exception Thrown);

        /// <summary>
        /// Step 2 of DeviceProcessor2 on a refresh, statement for statement (DeviceProcessor2.ExecuteAsync): the merge,
        /// then the tracking update, then the commit, inside the transaction retry policy; on failure, log, roll back,
        /// rethrow. Before the first attempt's commit, <paramref name="beforeFirstCommit"/> runs.
        /// </summary>
        static async Task<StepOutcome> RunRefreshStep2Async(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<Task> beforeFirstCommit)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var dbStgDevice2Repo = new BaseRepository<DbStgDevice2>(context);
            var trackingPersister = new GenericEntityPersister<DbOServiceTracking2>(new EntityPersistenceLogger());
            var exceptionHelper = new ExceptionHelper();
            var tracking = await ReadTrackingRecordAsync(provider, context);
            var attempts = 0;
            Exception thrown = null;

            try
            {
                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                {
                    attempts++;
                    if (attempts > 3)
                    {
                        throw new InvalidOperationException("Stopped by the test after 3 attempts.");
                    }

                    using (var cancellationTokenSource = new CancellationTokenSource())
                    using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                    {
                        try
                        {
                            var parameters = new[]
                            {
                                new { SetEntityStatusDeletedForMissingDevices = true }
                            };
                            await dbStgDevice2Repo.ExecuteAsync(Sql(provider, MergeFunctionSQL_Postgres, MergeProcedureSQL_SQLServer), parameters, cancellationTokenSource);

                            // DbOServiceTracking, as ServiceTracker writes it: through the persister, which takes the bulk path.
                            tracking.EntitiesLastProcessedUtc = DateTime.UtcNow;
                            tracking.RecordLastChangedUtc = DateTime.UtcNow;
                            tracking.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update;
                            await trackingPersister.PersistEntitiesToDatabaseAsync(context, new List<DbOServiceTracking2> { tracking }, cancellationTokenSource, Logging.LogLevel.Debug);

                            if (attempts == 1)
                            {
                                await beforeFirstCommit();
                            }

                            // Commit transactions:
                            await adapterUOW.CommitAsync();
                        }
                        catch (Exception ex)
                        {
                            exceptionHelper.LogException(ex, NLogLogLevelName.Error, "Step 2 caught an exception");
                            await adapterUOW.RollBackAsync();
                            throw;
                        }
                    }
                }, new Context());
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
            return new StepOutcome(attempts, thrown);
        }

        /// <summary>
        /// Step 1 of DeviceProcessor2, statement for statement: the staging table is emptied on a standalone connection, then
        /// the test devices are staged on the bulk connection and committed, inside the transaction retry policy with the same
        /// failure handling as Step 2. The base transaction carries no work. Before the first attempt's commit,
        /// <paramref name="beforeFirstCommit"/> runs.
        /// </summary>
        static async Task<StepOutcome> RunStagingStep1Async(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<Task> beforeFirstCommit)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var dbStgDevice2Repo = new BaseRepository<DbStgDevice2>(context);
            var dbStgDevice2EntityPersister = new GenericEntityPersister<DbStgDevice2>(new EntityPersistenceLogger());
            var exceptionHelper = new ExceptionHelper();
            var attempts = 0;
            Exception thrown = null;

            try
            {
                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                {
                    attempts++;
                    if (attempts > 3)
                    {
                        throw new InvalidOperationException("Stopped by the test after 3 attempts.");
                    }

                    using (var cancellationTokenSource = new CancellationTokenSource())
                    using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                    {
                        try
                        {
                            // Truncate staging table in case it contains any data:
                            await dbStgDevice2Repo.ExecuteAsync(Sql(provider, @"TRUNCATE TABLE public.""stg_Devices2"";", "TRUNCATE TABLE [dbo].[stg_Devices2];"), null, cancellationTokenSource, true, context);

                            // DbStgDevice2:
                            await dbStgDevice2EntityPersister.PersistEntitiesToDatabaseAsync(context, TestDevices(), cancellationTokenSource, Logging.LogLevel.Debug);

                            if (attempts == 1)
                            {
                                await beforeFirstCommit();
                            }

                            // Commit transactions:
                            await adapterUOW.CommitAsync();
                        }
                        catch (Exception ex)
                        {
                            exceptionHelper.LogException(ex, NLogLogLevelName.Error, "Step 1 caught an exception");
                            await adapterUOW.RollBackAsync();
                            throw;
                        }
                    }
                }, new Context());
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
            return new StepOutcome(attempts, thrown);
        }

        /// <summary>
        /// The service's tracking row, read outside any unit of work, as ServiceTracker holds it in its cache.
        /// </summary>
        internal static async Task<DbOServiceTracking2> ReadTrackingRecordAsync(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            using var connection = OpenConnection(provider, ConnectionStringOrSkip(provider));
            return await connection.QuerySingleAsync<DbOServiceTracking2>(Sql(provider,
                @"SELECT * FROM public.""OServiceTracking2"" WHERE ""ServiceId"" = @ServiceId;",
                "SELECT * FROM [dbo].[OServiceTracking2] WHERE ServiceId = @ServiceId;"), new { ServiceId });
        }

        internal static async Task<int[]> TestDeviceStatusesAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var statuses = await connection.QueryAsync<int>(Sql(provider,
                @"SELECT ""EntityStatus"" FROM public.""Devices2"" WHERE id BETWEEN @First AND @Last ORDER BY id;",
                "SELECT EntityStatus FROM [dbo].[Devices2] WHERE id BETWEEN @First AND @Last ORDER BY id;"),
                new { First = FirstTestDeviceId, Last = LastTestDeviceId });
            return statuses.ToArray();
        }

        internal static async Task<long> StagedRowCountAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.ExecuteScalarAsync<long>(Sql(provider, @"SELECT COUNT(*) FROM public.""stg_Devices2"";", "SELECT COUNT(*) FROM [dbo].[stg_Devices2];"));
        }

        internal static async Task<DateTime> TrackingTimeAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.ExecuteScalarAsync<DateTime>(Sql(provider,
                @"SELECT ""EntitiesLastProcessedUtc"" FROM public.""OServiceTracking2"" WHERE ""ServiceId"" = @ServiceId;",
                "SELECT EntitiesLastProcessedUtc FROM [dbo].[OServiceTracking2] WHERE ServiceId = @ServiceId;"), new { ServiceId });
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task APartialCommit_SurfacesItsOwnFailure_IsNotRetried_AndTheNextRunRecovers(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);

            // The devices exist and are active; a refresh then stages all of them again.
            await StageTestDevicesAsync(context);
            await MergeAsync(provider, context, setEntityStatusDeletedForMissingDevices: false);
            await StageTestDevicesAsync(context);

            var outcome = await RunRefreshStep2Async(provider, context, () => EndBulkSessionAsync(provider, connectionString, context));

            // The committed merge kept every staged device active. Repeating it against the staging table it emptied
            // would have marked every one deleted.
            Assert.Equal(Enumerable.Repeat(1, TestDeviceCount), await TestDeviceStatusesAsync(provider, connectionString));
            Assert.Equal(1, outcome.Attempts);
            // The bulk commit's own failure surfaces - not the error from rolling back the committed base transaction -
            // marked as the failure of a partial commit.
            Assert.NotNull(outcome.Thrown);
            Assert.IsAssignableFrom<DbException>(outcome.Thrown);
            Assert.True(UnitOfWork.IsPartialCommitFailure(outcome.Thrown), $"Not marked as a partial commit failure: {outcome.Thrown}");
            // The base transaction's work stays committed; the bulk transaction's was rolled back, so the tracking row
            // keeps its last committed value - where a restarted service resumes from.
            Assert.Equal(0, await StagedRowCountAsync(provider, connectionString));
            Assert.Equal(TrackingTimeBeforeTest, await TrackingTimeAsync(provider, connectionString));

            // As after a restart, which the failure leads to: a new run, with nothing carried over in memory, stages the
            // devices again and merges them. It succeeds from the state the partial commit left: the devices stay active,
            // and the tracking row moves on.
            var restartedContext = CreateContext(provider, connectionString);
            await StageTestDevicesAsync(restartedContext);
            var nextRun = await RunRefreshStep2Async(provider, restartedContext, () => Task.CompletedTask);

            Assert.Equal(1, nextRun.Attempts);
            Assert.Null(nextRun.Thrown);
            Assert.Equal(Enumerable.Repeat(1, TestDeviceCount), await TestDeviceStatusesAsync(provider, connectionString));
            Assert.Equal(0, await StagedRowCountAsync(provider, connectionString));
            Assert.NotEqual(TrackingTimeBeforeTest, await TrackingTimeAsync(provider, connectionString));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ALostConnectionBeforeAnythingIsCommitted_IsNotAPartialCommit_AndIsRetried(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);
            await StageTestDevicesAsync(context);
            await MergeAsync(provider, context, setEntityStatusDeletedForMissingDevices: false);
            await StageTestDevicesAsync(context);

            var outcome = await RunRefreshStep2Async(provider, context, () => EndBaseSessionAsync(provider, connectionString, context));

            Assert.False(outcome.Thrown != null && UnitOfWork.IsPartialCommitFailure(outcome.Thrown), $"Marked as a partial commit failure although nothing was committed: {outcome.Thrown}");
            Assert.Equal(Enumerable.Repeat(1, TestDeviceCount), await TestDeviceStatusesAsync(provider, connectionString));
            // Rolling back a transaction whose connection was lost fails with an error the policy retries: SQL Server's "This
            // SqlTransaction has completed", or Npgsql's, which carries its report of the lost connection. Nothing was
            // committed, so the retry is safe, and it must stay: the retry merged the staged devices once and committed its
            // tracking update.
            Assert.Equal(2, outcome.Attempts);
            Assert.Null(outcome.Thrown);
            Assert.Equal(0, await StagedRowCountAsync(provider, connectionString));
            Assert.NotEqual(TrackingTimeBeforeTest, await TrackingTimeAsync(provider, connectionString));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AFailedBulkCommit_IsNotAPartialCommit_WhenTheBaseTransactionCarriedNoWork(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);

            var outcome = await RunStagingStep1Async(provider, context, () => EndBulkSessionAsync(provider, connectionString, context));

            // The base transaction committed first, but with no work in it, so the failed bulk commit left nothing
            // committed and isn't a partial commit.
            Assert.False(outcome.Thrown != null && UnitOfWork.IsPartialCommitFailure(outcome.Thrown), $"Marked as a partial commit failure although the committed transaction carried no work: {outcome.Thrown}");
            // Rolling back the bulk transaction whose connection was lost fails with an error the policy retries (SQL Server's
            // "This SqlTransaction has completed", or Npgsql's, which carries its report of the lost connection); the retry
            // staged the devices once.
            Assert.Equal(2, outcome.Attempts);
            Assert.Null(outcome.Thrown);
            Assert.Equal(TestDeviceCount, await StagedRowCountAsync(provider, connectionString));
        }
    }
}
