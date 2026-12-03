using Dapper;
using GeotabDIGAdapter;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;
// The API Adapter's ServiceTracker has the same name, and the enclosing namespace wins over a using directive.
using DIGServiceTracker = GeotabDIGAdapter.ServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="DIGServiceTrackerDatabaseTests"/> one at a time, because they share one database.
    /// </summary>
    [CollectionDefinition(nameof(DIGServiceTrackerDatabaseTestCollection), DisableParallelization = true)]
    public class DIGServiceTrackerDatabaseTestCollection
    {
    }

    /// <summary>
    /// Runs the Geotab DIG Adapter's <see cref="DIGServiceTracker"/> against a real database, with the real cache, entity
    /// persister and <see cref="UnitOfWork"/>, and writes a service's batch metrics as TelemetryDataService does: inside
    /// the transaction retry policy, in a unit of work whose only work is the tracking write. The tests check the
    /// cumulative SuccessCount and FailureCount that the database holds afterwards.
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if a service tracking
    /// row carries an AdapterVersion, which the adapter sets when it starts, so it has used the database. A test replaces
    /// every row of gda.OServiceTracking with rows of its own and deletes them afterwards, which leaves the table as the
    /// schema scripts create it. The login must be able to end its own sessions and see them end: on SQL Server, KILL
    /// needs ALTER ANY CONNECTION, and seeing another session needs VIEW SERVER STATE.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGServiceTrackerDatabaseTestCollection))]
    public class DIGServiceTrackerDatabaseTests
    {
        const DIGAdapterService TrackedService = DIGAdapterService.TelemetryDataService;
        const DIGAdapterService OtherService = DIGAdapterService.DeviceSubscriptionService;
        const int SavedLastBatchSize = 4;
        const long SavedSuccessCount = 10;
        const long SavedFailureCount = 1;
        // Unspecified, so that PostgreSQL stores it as-is in a timestamp without time zone.
        static readonly DateTime SavedTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        sealed class Metrics
        {
            public DateTime? EntitiesLastProcessedUtc { get; set; }
            public int? LastBatchSize { get; set; }
            public long? SuccessCount { get; set; }
            public long? FailureCount { get; set; }
        }

        /// <summary>
        /// Refuses a database that the adapter has used, replaces its service tracking rows with one per
        /// <see cref="DIGAdapterService"/> holding the saved metrics, and deletes them when disposed.
        /// </summary>
        sealed class TrackingRows : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;

            TrackingRows(string provider, string connectionString)
            {
                this.provider = provider;
                this.connectionString = connectionString;
            }

            public static async Task<TrackingRows> ReplaceAsync(string provider, string connectionString)
            {
                using var connection = OpenConnection(provider, connectionString);
                var rowsWithAdapterVersion = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""OServiceTracking"" WHERE ""AdapterVersion"" IS NOT NULL;",
                    "SELECT COUNT(*) FROM [gda].[OServiceTracking] WHERE AdapterVersion IS NOT NULL;"));
                Assert.True(rowsWithAdapterVersion == 0, $"{rowsWithAdapterVersion} service tracking row(s) carry an AdapterVersion, so the adapter has used the database. Point the tests at a scratch database.");

                var rows = new TrackingRows(provider, connectionString);
                await rows.DeleteAllAsync(connection);
                foreach (var digAdapterService in Enum.GetValues<DIGAdapterService>())
                {
                    await connection.ExecuteAsync(Sql(provider,
                        @"INSERT INTO gda.""OServiceTracking"" (""ServiceId"", ""EntitiesLastProcessedUtc"", ""LastBatchSize"", ""SuccessCount"", ""FailureCount"", ""RecordLastChangedUtc"") VALUES (@ServiceId, @Time, @LastBatchSize, @SuccessCount, @FailureCount, @Time);",
                        "INSERT INTO [gda].[OServiceTracking] (ServiceId, EntitiesLastProcessedUtc, LastBatchSize, SuccessCount, FailureCount, RecordLastChangedUtc) VALUES (@ServiceId, @Time, @LastBatchSize, @SuccessCount, @FailureCount, @Time);"),
                        new { ServiceId = digAdapterService.ToString(), Time = SavedTime, LastBatchSize = SavedLastBatchSize, SuccessCount = SavedSuccessCount, FailureCount = SavedFailureCount });
                }
                return rows;
            }

            Task DeleteAllAsync(DbConnection connection) => connection.ExecuteAsync(Sql(provider, @"DELETE FROM gda.""OServiceTracking"";", "DELETE FROM [gda].[OServiceTracking];"));

            public async ValueTask DisposeAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                await DeleteAllAsync(connection);
            }
        }

        /// <summary>
        /// The scratch database's connection string for the <paramref name="provider"/>, or a skip if none was supplied.
        /// </summary>
        static string DigConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch database holding the gda schema to run this test.");
            }
            return connectionString;
        }

        /// <summary>
        /// Creates a tracker as the adapter's dependency injection does: the tracker and its cache each get a context of
        /// their own, and the cache loads the tracking rows from the database when the tracker is created.
        /// </summary>
        static DIGServiceTracker CreateTracker(string provider, string connectionString)
        {
            var cache = new AdapterGenericDbObjectCache<DbGdaOServiceTracking>(new DateTimeHelper(), CreateContext(provider, connectionString));
            var cacheWrapper = new GenericGenericDbObjectCache<DbGdaOServiceTracking, AdapterGenericDbObjectCache<DbGdaOServiceTracking>>(new DbGdaOServiceTracking(), cache);
            var persister = new GenericEntityPersister<DbGdaOServiceTracking>(new EntityPersistenceLogger());
            return new DIGServiceTracker(new DateTimeHelper(), Mock.Of<IExceptionHelper>(), persister, cacheWrapper, CreateContext(provider, connectionString));
        }

        /// <summary>
        /// Writes a batch's metrics for <see cref="TrackedService"/> as TelemetryDataService.UpdateServiceTrackingRecordAsync
        /// does, running <paramref name="beforeCommit"/> in each attempt between the tracking write and the commit. The
        /// batch's EntitiesLastProcessedUtc is <paramref name="entitiesLastProcessedUtc"/>, or the current time if null. The
        /// <paramref name="cancellationToken"/>, the test's, stops the policy from starting another attempt once the test
        /// has timed out.
        /// </summary>
        static async Task UpdateServiceTrackingRecordAsync(DIGServiceTracker tracker, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext,
            int totalCount, int successCount, int failureCount, Func<Task> beforeCommit, CancellationToken cancellationToken, DateTime? entitiesLastProcessedUtc = null)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, attemptCancellationToken) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                try
                {
                    await tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(adapterContext, TrackedService, entitiesLastProcessedUtc ?? DateTime.UtcNow, totalCount, successCount, failureCount);
                    await beforeCommit();
                    await adapterUOW.CommitAsync();
                }
                catch (Exception exception)
                {
                    TestLogger.Info($"Attempt failed: {exception.GetType().Name}: {exception.Message}");
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), cancellationToken);
        }

        static async Task<Metrics> ReadSavedMetricsAsync(string provider, string connectionString, DIGAdapterService digAdapterService)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.QuerySingleAsync<Metrics>(Sql(provider,
                @"SELECT ""EntitiesLastProcessedUtc"", ""LastBatchSize"", ""SuccessCount"", ""FailureCount"" FROM gda.""OServiceTracking"" WHERE ""ServiceId"" = @ServiceId;",
                "SELECT EntitiesLastProcessedUtc, LastBatchSize, SuccessCount, FailureCount FROM [gda].[OServiceTracking] WHERE ServiceId = @ServiceId;"),
                new { ServiceId = digAdapterService.ToString() });
        }

        static void AssertMetrics(int expectedLastBatchSize, long expectedSuccessCount, long expectedFailureCount, int? lastBatchSize, long? successCount, long? failureCount, string what)
        {
            Assert.True((expectedLastBatchSize, expectedSuccessCount, expectedFailureCount) == (lastBatchSize, successCount, failureCount),
                $"{what}: expected LastBatchSize {expectedLastBatchSize}, SuccessCount {expectedSuccessCount}, FailureCount {expectedFailureCount}; found {lastBatchSize}, {successCount}, {failureCount}.");
        }

        /// <summary>
        /// Waits until the <paramref name="task"/> has completed, or a query in the test's database is blocked by another
        /// session. Any blocked query counts, whichever of the unit of work's connections holds the lock: only the test
        /// uses its scratch database.
        /// </summary>
        static async Task WaitUntilCompletedOrBlockedAsync(Task task, string provider, string connectionString)
        {
            using var adminConnection = OpenConnection(provider, connectionString);
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (!task.IsCompleted)
            {
                var blockedQueries = await adminConnection.ExecuteScalarAsync<long>(Sql(provider,
                    "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0;",
                    "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0;"));
                if (blockedQueries != 0)
                {
                    return;
                }
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"The read had neither completed nor been blocked after {WaitTimeout.TotalSeconds} seconds.");
                }
                await Task.Delay(50);
            }
        }

        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MetricsUpdate_RetriedAfterTheCommitFails_CountsTheBatchOnce(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var trackingRows = await TrackingRows.ReplaceAsync(provider, connectionString);
            var tracker = CreateTracker(provider, connectionString);
            // On PostgreSQL the service's session uses a time zone other than UTC, so that a time sent as timestamptz,
            // which the database converts in the session's time zone, would be stored shifted.
            var serviceContext = CreateContext(provider, provider == "PostgreSQL" ? $"{connectionString};Timezone=America/Toronto" : connectionString);

            // A UTC time with microseconds, which both databases store exactly: a time zone shift or a rounding on the
            // way to the database would change it.
            var entitiesLastProcessedUtc = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(1234560);

            // The first attempt's commit fails after its tracking write succeeded: the base connection's session is ended,
            // so the server rolls its transaction back, and the retry policy runs the transaction again. The unit of work
            // commits the base transaction first, so nothing it holds - the tracking write, whichever of its transactions
            // carries it - has been committed when that commit fails.
            var attempts = 0;
            await UpdateServiceTrackingRecordAsync(tracker, serviceContext, 6, 5, 1, async () =>
            {
                if (++attempts == 1)
                {
                    await EndBaseSessionAsync(provider, connectionString, serviceContext);
                }
            }, TestContext.Current.CancellationToken, entitiesLastProcessedUtc);

            Assert.True(attempts == 2, $"Expected the failed commit to be retried once; {attempts} attempt(s) reached the commit.");
            var saved = await ReadSavedMetricsAsync(provider, connectionString, TrackedService);
            AssertMetrics(6, SavedSuccessCount + 5, SavedFailureCount + 1, saved.LastBatchSize, saved.SuccessCount, saved.FailureCount, "Saved");
            Assert.True(saved.EntitiesLastProcessedUtc == entitiesLastProcessedUtc,
                $"Saved EntitiesLastProcessedUtc: expected {entitiesLastProcessedUtc:O}; found {saved.EntitiesLastProcessedUtc:O}.");
            var cached = await tracker.GetDbOServiceTrackingRecordAsync(TrackedService, TestContext.Current.CancellationToken);
            AssertMetrics(6, SavedSuccessCount + 5, SavedFailureCount + 1, cached.LastBatchSize, cached.SuccessCount, cached.FailureCount, "Cached");
        }

        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MetricsUpdate_WhenAnotherServiceReadsTheTrackerBeforeTheCommit_TheNextBatchKeepsTheCommittedCounts(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var trackingRows = await TrackingRows.ReplaceAsync(provider, connectionString);
            var tracker = CreateTracker(provider, connectionString);
            var serviceContext = CreateContext(provider, connectionString);

            // Between the first batch's tracking write and its commit, another service reads its own tracking record from
            // the shared tracker, as each service does when it checks its prerequisites.
            Task concurrentRead = null;
            await UpdateServiceTrackingRecordAsync(tracker, serviceContext, 6, 5, 1, async () =>
            {
                Assert.True(concurrentRead == null, "The first batch's transaction was retried; this test expects one attempt.");
                concurrentRead = Task.Run(() => tracker.GetDbOServiceTrackingRecordAsync(OtherService));
                await WaitUntilCompletedOrBlockedAsync(concurrentRead, provider, connectionString);
            }, TestContext.Current.CancellationToken);
            await concurrentRead.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            await UpdateServiceTrackingRecordAsync(tracker, serviceContext, 3, 2, 1, () => Task.CompletedTask, TestContext.Current.CancellationToken);

            var saved = await ReadSavedMetricsAsync(provider, connectionString, TrackedService);
            AssertMetrics(3, SavedSuccessCount + 5 + 2, SavedFailureCount + 1 + 1, saved.LastBatchSize, saved.SuccessCount, saved.FailureCount, "Saved");
        }

        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TrackingWriteWithoutMetrics_AfterAnotherServiceReadTheTrackerBeforeABatchCommitted_KeepsTheCommittedCounts(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var trackingRows = await TrackingRows.ReplaceAsync(provider, connectionString);
            var tracker = CreateTracker(provider, connectionString);
            var serviceContext = CreateContext(provider, connectionString);

            // As in the test above, another service reads the shared tracker between a batch's tracking write and its
            // commit, which on PostgreSQL leaves the cache holding the totals without the batch.
            Task concurrentRead = null;
            await UpdateServiceTrackingRecordAsync(tracker, serviceContext, 6, 5, 1, async () =>
            {
                Assert.True(concurrentRead == null, "The batch's transaction was retried; this test expects one attempt.");
                concurrentRead = Task.Run(() => tracker.GetDbOServiceTrackingRecordAsync(OtherService));
                await WaitUntilCompletedOrBlockedAsync(concurrentRead, provider, connectionString);
            }, TestContext.Current.CancellationToken);
            await concurrentRead.WaitAsync(WaitTimeout, TestContext.Current.CancellationToken);

            // Then the service's next iteration finds no work and writes its tracking record without metrics, as
            // DeviceSubscriptionService does, to show that it is running. That write must not save the cached totals.
            using (var adapterUOW = serviceContext.CreateUnitOfWork(Databases.AdapterDatabase))
            {
                await tracker.UpdateDbOServiceTrackingRecordAsync(serviceContext, TrackedService, DateTime.UtcNow, cancellationToken: TestContext.Current.CancellationToken);
                await adapterUOW.CommitAsync();
            }

            var saved = await ReadSavedMetricsAsync(provider, connectionString, TrackedService);
            AssertMetrics(6, SavedSuccessCount + 5, SavedFailureCount + 1, saved.LastBatchSize, saved.SuccessCount, saved.FailureCount, "Saved");
        }
    }
}
