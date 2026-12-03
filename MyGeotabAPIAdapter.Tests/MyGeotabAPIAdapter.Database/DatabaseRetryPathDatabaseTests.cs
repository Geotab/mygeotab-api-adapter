using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// DeviceProcessor2's two steps against a real database, as the service runs them - each with a token source created
    /// outside the transaction retry policy, as the service creates its iteration's - when a connection is lost part-way
    /// through: the step is retried, and the retry succeeds, on both engines. Also a duplicate key that recurs on every
    /// attempt, which the policy retries only a few times.
    /// <para>
    /// Opt-in, like <see cref="UnitOfWorkPartialCommitDatabaseTests"/>, whose scratch database, environment variables, test
    /// devices, tracking row and restorer these tests share, and whose collection, so that the two never run at the same time.
    /// A test is skipped without a connection string, and refuses to run against a database that the adapter has used.
    /// </para>
    /// </summary>
    [Collection(nameof(UnitOfWorkPartialCommitDatabaseTestCollection))]
    public class DatabaseRetryPathDatabaseTests
    {
        const int MaxAttemptsBeforeTheTestStops = 3;
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Step 1 of DeviceProcessor2, statement for statement (DeviceProcessor2.ExecuteAsync): inside the transaction retry
        /// policy, the staging table is emptied on a standalone connection, then the test devices are staged on the bulk
        /// connection and committed; on failure, log, roll back, rethrow. The token source is created once, outside the policy,
        /// as the service creates it for each iteration. In the first attempt, <paramref name="beforeFirstWrite"/> runs before
        /// the devices are staged.
        /// </summary>
        static async Task<StepOutcome> RunStagingStep1Async(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<Task> beforeFirstWrite)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var dbStgDevice2Repo = new BaseRepository<DbStgDevice2>(context);
            var dbStgDevice2EntityPersister = new GenericEntityPersister<DbStgDevice2>(new EntityPersistenceLogger());
            var exceptionHelper = new ExceptionHelper();
            var attempts = 0;
            Exception thrown = null;

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        attempts++;
                        if (attempts > MaxAttemptsBeforeTheTestStops)
                        {
                            throw new InvalidOperationException($"Stopped by the test after {MaxAttemptsBeforeTheTestStops} attempts.");
                        }

                        using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                // Truncate staging table in case it contains any data:
                                await dbStgDevice2Repo.ExecuteAsync(Sql(provider, @"TRUNCATE TABLE public.""stg_Devices2"";", "TRUNCATE TABLE [dbo].[stg_Devices2];"), null, cancellationTokenSource, true, context);

                                if (attempts == 1)
                                {
                                    await beforeFirstWrite();
                                }

                                // DbStgDevice2:
                                await dbStgDevice2EntityPersister.PersistEntitiesToDatabaseAsync(context, TestDevices(), cancellationTokenSource, Logging.LogLevel.Debug);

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
            }
            return new StepOutcome(attempts, thrown);
        }

        /// <summary>
        /// Step 2 of DeviceProcessor2 on a refresh, statement for statement: inside the transaction retry policy, the merge on
        /// the base connection, then the tracking update on the bulk connection, then the commit; on failure, log, roll back,
        /// rethrow. The token source is created once, outside the policy. In the first attempt,
        /// <paramref name="beforeFirstMerge"/> runs before the merge.
        /// </summary>
        static async Task<StepOutcome> RunRefreshStep2Async(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<Task> beforeFirstMerge)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var dbStgDevice2Repo = new BaseRepository<DbStgDevice2>(context);
            var trackingPersister = new GenericEntityPersister<DbOServiceTracking2>(new EntityPersistenceLogger());
            var exceptionHelper = new ExceptionHelper();
            var tracking = await ReadTrackingRecordAsync(provider, context);
            var attempts = 0;
            Exception thrown = null;

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        attempts++;
                        if (attempts > MaxAttemptsBeforeTheTestStops)
                        {
                            throw new InvalidOperationException($"Stopped by the test after {MaxAttemptsBeforeTheTestStops} attempts.");
                        }

                        using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                if (attempts == 1)
                                {
                                    await beforeFirstMerge();
                                }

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
            }
            return new StepOutcome(attempts, thrown);
        }

        /// <summary>
        /// Inserts the first test device into Devices2 inside the transaction retry policy, in a unit of work of its own per
        /// attempt, until the policy gives up - or the test does, two attempts after the policy should have.
        /// </summary>
        static async Task<StepOutcome> InsertTheFirstTestDeviceAsync(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var devices2Repo = new BaseRepository<DbDevice2>(context);
            var exceptionHelper = new ExceptionHelper();
            var maxAttempts = DatabaseResilienceHelper.MaxPKViolationRetries + 3;
            var attempts = 0;
            Exception thrown = null;

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        attempts++;
                        if (attempts > maxAttempts)
                        {
                            throw new InvalidOperationException($"Stopped by the test after {maxAttempts} attempts.");
                        }

                        using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                var parameters = new[]
                                {
                                    new { Id = FirstTestDeviceId, RecordLastChangedUtc = DateTime.UtcNow }
                                };
                                await devices2Repo.ExecuteAsync(Sql(provider,
                                    @"INSERT INTO public.""Devices2"" (id, ""GeotabId"", ""DeviceType"", ""Name"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@Id, 'bT1', 'GO9', 'Test device 1', 1, @RecordLastChangedUtc);",
                                    "INSERT INTO [dbo].[Devices2] (id, GeotabId, DeviceType, Name, EntityStatus, RecordLastChangedUtc) VALUES (@Id, 'bT1', 'GO9', 'Test device 1', 1, @RecordLastChangedUtc);"), parameters, cancellationTokenSource);
                                await adapterUOW.CommitAsync();
                            }
                            catch (Exception ex)
                            {
                                exceptionHelper.LogException(ex, NLogLogLevelName.Error, "The insert caught an exception");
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
            }
            return new StepOutcome(attempts, thrown);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStagingWriteWhoseConnectionWasLost_IsRetried_AndTheRetrySucceeds(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);

            // The bulk connection's session is ended before the devices are staged on it, so the persister's write fails. The
            // base transaction carries no work, so nothing has been committed.
            var outcome = await RunStagingStep1Async(provider, context, () => EndBulkSessionAsync(provider, connectionString, context));

            // The policy retries the step, and the retry - with the iteration's token source, which the failed write must not
            // have cancelled - staged the devices once.
            Assert.Null(outcome.Thrown);
            Assert.Equal(2, outcome.Attempts);
            Assert.Equal(TestDeviceCount, await StagedRowCountAsync(provider, connectionString));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AMergeWhoseConnectionWasLost_IsRetried_AndTheRetryMergesOnce(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);

            // The devices exist and are active; a refresh then stages all of them again.
            await StageTestDevicesAsync(context);
            await MergeAsync(provider, context, setEntityStatusDeletedForMissingDevices: false);
            await StageTestDevicesAsync(context);

            // The base connection's session is ended before the merge, so the merge - a statement, not a commit - fails.
            var outcome = await RunRefreshStep2Async(provider, context, () => EndBaseSessionAsync(provider, connectionString, context));

            // The server rolled back the failed attempt, so the retry merged the staged devices once: they stay active, the
            // staging table is empty, and the tracking row moved on.
            Assert.Null(outcome.Thrown);
            Assert.Equal(2, outcome.Attempts);
            Assert.Equal(Enumerable.Repeat(1, TestDeviceCount), await TestDeviceStatusesAsync(provider, connectionString));
            Assert.Equal(0, await StagedRowCountAsync(provider, connectionString));
            Assert.NotEqual(TrackingTimeBeforeTest, await TrackingTimeAsync(provider, connectionString));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ADuplicateKeyThatRecursOnEveryAttempt_IsRetriedOnlyAFewTimes(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await using var restorer = await DatabaseRestorer.CaptureAsync(provider, connectionString);
            await ResetDatabaseAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);

            // The first test device already exists, so inserting it again violates the primary key on every attempt.
            await StageTestDevicesAsync(context);
            await MergeAsync(provider, context, setEntityStatusDeletedForMissingDevices: false);

            var outcome = await InsertTheFirstTestDeviceAsync(provider, context);

            Assert.NotNull(outcome.Thrown);
            if (provider == "SQLServer")
            {
                // The policy retries SQL Server's primary key violation, but only a few times.
                Assert.Equal(DatabaseResilienceHelper.MaxPKViolationRetries + 1, outcome.Attempts);
                Assert.Contains("Violation of PRIMARY KEY constraint", outcome.Thrown.Message);
            }
            else
            {
                // PostgreSQL reports a duplicate key in other words, which the policy doesn't retry.
                Assert.Equal(1, outcome.Attempts);
            }
            Assert.Equal(Enumerable.Repeat(1, TestDeviceCount), await TestDeviceStatusesAsync(provider, connectionString));
        }
    }
}
