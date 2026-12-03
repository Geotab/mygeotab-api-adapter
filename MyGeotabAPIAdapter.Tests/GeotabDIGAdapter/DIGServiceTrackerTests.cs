using Dapper;
using GeotabDIGAdapter;
using Moq;
using Moq.Protected;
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
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
// The API Adapter's ServiceTracker has the same name, and the enclosing namespace wins over a using directive.
using DIGServiceTracker = GeotabDIGAdapter.ServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how the Geotab DIG Adapter's <see cref="DIGServiceTracker"/> recovers when a write of a service
    /// tracking record fails: the next write must go ahead, whichever service makes it, and the cached record must keep
    /// the values that were saved, including its cumulative metrics. Also how its reads end at a stop while the cache waits
    /// on the database.
    /// </summary>
    public class DIGServiceTrackerTests
    {
        // How long a write that should go ahead may take before it is treated as hung. Unblocked, each write here takes
        // milliseconds.
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(5);

        // How long a write that the transaction retry policy retries may take: the policy waits 2-5 seconds before its
        // first retry.
        static readonly TimeSpan RetriedCompletionTimeout = TimeSpan.FromSeconds(30);

        // A failure that the transaction retry policy treats as transient, so that it retries the transaction.
        const string DeadlockVictimMessage = "Transaction (Process ID 64) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction.";

        const string SavedAdapterVersion = "5.2.0.0";
        const string SavedAdapterMachineName = "ADAPTER-HOST-1";
        const long SavedFeedVersion = 100;
        const int SavedLastBatchSize = 4;
        const long SavedSuccessCount = 10;
        const long SavedFailureCount = 1;
        static readonly DateTime SavedEntitiesLastProcessedUtc = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);
        static readonly DateTime SavedRecordLastChangedUtc = new(2026, 10, 1, 8, 0, 1, DateTimeKind.Utc);

        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// A <see cref="DIGServiceTracker"/> under test, the cached records that it reads and changes, the context to
        /// give it, and the stand-ins for its cache and for the repository that runs its metrics statement.
        /// </summary>
        sealed record TrackerUnderTest(DIGServiceTracker Tracker, Dictionary<string, DbGdaOServiceTracking> CachedRecords,
            IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> Context,
            Mock<IGenericGenericDbObjectCache<DbGdaOServiceTracking, AdapterGenericDbObjectCache<DbGdaOServiceTracking>>> Cache,
            Mock<IBaseRepository<DbGdaOServiceTracking>> Repository);

        /// <summary>
        /// What a metrics statement that the tracker ran sent to the database, apart from its times.
        /// </summary>
        sealed record MetricsStatement(string ServiceId, int LastBatchSize, int SuccessCount, int FailureCount)
        {
            public static MetricsStatement Of(object parameters)
            {
                var dynamicParameters = (DynamicParameters)parameters;
                return new(dynamicParameters.Get<string>("ServiceId"), dynamicParameters.Get<int>("LastBatchSize"),
                    dynamicParameters.Get<int>("SuccessCount"), dynamicParameters.Get<int>("FailureCount"));
            }
        }

        /// <summary>
        /// The values of a <see cref="DbGdaOServiceTracking"/> that the tracker changes, for comparing a record with what
        /// it held before.
        /// </summary>
        sealed record TrackedValues(string AdapterVersion, string AdapterMachineName, DateTime? EntitiesLastProcessedUtc,
            long? LastProcessedFeedVersion, int? LastBatchSize, long? SuccessCount, long? FailureCount, DateTime RecordLastChangedUtc,
            Common.DatabaseWriteOperationType DatabaseWriteOperationType)
        {
            public static TrackedValues Of(DbGdaOServiceTracking record) => new(record.AdapterVersion, record.AdapterMachineName,
                record.EntitiesLastProcessedUtc, record.LastProcessedFeedVersion, record.LastBatchSize, record.SuccessCount,
                record.FailureCount, record.RecordLastChangedUtc, record.DatabaseWriteOperationType);
        }

        /// <summary>
        /// Creates a tracker whose cache holds a saved record for every <see cref="DIGAdapterService"/> except those in
        /// <paramref name="servicesWithoutRecords"/>, which the tracker inserts while it is being created. Each write that
        /// the tracker hands to the persister runs <paramref name="persist"/>, which can fail the write or hold it. Each
        /// metrics statement that the tracker runs, formatted for <paramref name="providerType"/>, runs
        /// <paramref name="runMetricsStatement"/> with the statement's SQL and parameters, which returns the rows that the
        /// statement updated or fails it; by default, it updates one row.
        /// </summary>
        static TrackerUnderTest CreateTracker(Func<List<DbGdaOServiceTracking>, Task> persist,
            Func<string, object, Task<IEnumerable<DbGdaOServiceTracking>>> runMetricsStatement = null,
            ConnectionInfo.DataAccessProviderType providerType = ConnectionInfo.DataAccessProviderType.SQLServer,
            params DIGAdapterService[] servicesWithoutRecords)
        {
            runMetricsStatement ??= (_, _) => UpdateOneRowAsync();
            var cachedRecords = new Dictionary<string, DbGdaOServiceTracking>();
            long id = 1;
            foreach (var digAdapterService in Enum.GetValues<DIGAdapterService>().Except(servicesWithoutRecords))
            {
                cachedRecords[digAdapterService.ToString()] = new DbGdaOServiceTracking
                {
                    id = id++,
                    ServiceId = digAdapterService.ToString(),
                    AdapterVersion = SavedAdapterVersion,
                    AdapterMachineName = SavedAdapterMachineName,
                    EntitiesLastProcessedUtc = SavedEntitiesLastProcessedUtc,
                    LastProcessedFeedVersion = SavedFeedVersion,
                    LastBatchSize = SavedLastBatchSize,
                    SuccessCount = SavedSuccessCount,
                    FailureCount = SavedFailureCount,
                    RecordLastChangedUtc = SavedRecordLastChangedUtc
                };
            }

            // Like AdapterGenericDbObjectCache, the cache hands out the cached instances themselves.
            var cache = new Mock<IGenericGenericDbObjectCache<DbGdaOServiceTracking, AdapterGenericDbObjectCache<DbGdaOServiceTracking>>>();
            cache
                .Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>()))
                .ReturnsAsync((string serviceId) => cachedRecords.GetValueOrDefault(serviceId));

            var persister = new Mock<IGenericEntityPersister<DbGdaOServiceTracking>>();
            persister
                .Setup(entityPersister => entityPersister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    It.IsAny<IEnumerable<DbGdaOServiceTracking>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbGdaOServiceTracking> entities,
                    CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) => persist(entities.ToList()));

            var repository = new Mock<IBaseRepository<DbGdaOServiceTracking>>();
            repository
                .Setup(repo => repo.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns((string sql, object parameters, CancellationTokenSource _, bool _, IDatabaseUnitOfWorkContext _) => runMetricsStatement(sql, parameters));

            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context
                .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>()))
                .Returns(() => CreateUnitOfWork());
            context
                .Setup(unitOfWorkContext => unitOfWorkContext.ProviderType)
                .Returns(providerType);

            var tracker = new DIGServiceTracker(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), persister.Object, cache.Object, context.Object, _ => repository.Object);
            return new TrackerUnderTest(tracker, cachedRecords, context.Object, cache, repository);
        }

        /// <summary>
        /// Creates a <see cref="UnitOfWork"/> over a stand-in connection, whose transaction commits and rolls back without
        /// a database.
        /// </summary>
        static UnitOfWork CreateUnitOfWork()
        {
            var connection = new Mock<DbConnection>();
            connection
                .Protected()
                .Setup<DbTransaction>("BeginDbTransaction", ItExpr.IsAny<IsolationLevel>())
                .Returns(new Mock<DbTransaction>().Object);
            return new UnitOfWork(connection.Object, 30);
        }

        static Task FailWriteAsync() => Task.FromException(new SimulatedFailureException("Simulated failure of a service tracking write."));

        static Task FailWriteTransientlyAsync() => Task.FromException(new Exception(DeadlockVictimMessage));

        static Task<IEnumerable<DbGdaOServiceTracking>> UpdateOneRowAsync() => Task.FromResult<IEnumerable<DbGdaOServiceTracking>>([new DbGdaOServiceTracking { id = 1 }]);

        static Task<IEnumerable<DbGdaOServiceTracking>> UpdateNoRowAsync() => Task.FromResult(Enumerable.Empty<DbGdaOServiceTracking>());

        static Task<IEnumerable<DbGdaOServiceTracking>> FailStatementAsync() => Task.FromException<IEnumerable<DbGdaOServiceTracking>>(new SimulatedFailureException("Simulated failure of a metrics statement."));

        static Task<IEnumerable<DbGdaOServiceTracking>> FailStatementTransientlyAsync() => Task.FromException<IEnumerable<DbGdaOServiceTracking>>(new Exception(DeadlockVictimMessage));

        /// <summary>
        /// One failed tracking write must not stop the next one, by this service or any other. The failed write used to
        /// leave a flag set that made every later write wait for ever, which stopped every service while the process kept
        /// running.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateDbOServiceTrackingRecordAsync_AfterAFailedWrite_TheNextWriteGoesAhead()
        {
            var persistCallCount = 0;
            var underTest = CreateTracker(_ => ++persistCallCount == 1 ? FailWriteAsync() : Task.CompletedTask);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200, cancellationToken: TestContext.Current.CancellationToken));

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.TelemetryDataService, DateTime.UtcNow, 300),
                CompletionTimeout, "Another service's tracking write after a failed one", TestContext.Current.CancellationToken);
            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200),
                CompletionTimeout, "The failed service's next tracking write", TestContext.Current.CancellationToken);
            Assert.Equal(3, persistCallCount);
        }

        /// <summary>
        /// The same holds for the write that records the adapter's version and machine name.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateDbOServiceTrackingRecordAsync_WithAdapterVersion_AfterAFailedWrite_TheNextWriteGoesAhead()
        {
            var persistCallCount = 0;
            var underTest = CreateTracker(_ => ++persistCallCount == 1 ? FailWriteAsync() : Task.CompletedTask);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, "5.3.0.0", "ADAPTER-HOST-2", cancellationToken: TestContext.Current.CancellationToken));

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.TelemetryDataService, "5.3.0.0", "ADAPTER-HOST-2"),
                CompletionTimeout, "Another service's tracking write after a failed one", TestContext.Current.CancellationToken);
            Assert.Equal(2, persistCallCount);
        }

        /// <summary>
        /// The same holds for the write that records a batch's metrics.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_AfterAFailedWrite_TheNextWriteGoesAhead()
        {
            var statementCount = 0;
            var underTest = CreateTracker(_ => Task.CompletedTask, (_, _) => ++statementCount == 1 ? FailStatementAsync() : UpdateOneRowAsync());

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2));

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.TelemetryDataService, DateTime.UtcNow, 7, 5, 2),
                CompletionTimeout, "Another service's tracking write after a failed one", TestContext.Current.CancellationToken);
            Assert.Equal(2, statementCount);
        }

        /// <summary>
        /// After a failed write, the tracker must not report that a write is still in progress, and waiting for the write
        /// in progress to end must return.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsUpdatingAndWaitIfUpdatingAsync_AfterAFailedWrite_ReportNoWriteInProgress()
        {
            var underTest = CreateTracker(_ => FailWriteAsync());

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200, cancellationToken: TestContext.Current.CancellationToken));

            Assert.False(underTest.Tracker.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(underTest.Tracker.WaitIfUpdatingAsync, CompletionTimeout, "WaitIfUpdatingAsync after a failed write",
                TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// A failed write must leave the cached record holding the values that were saved, because the tracker hands that
        /// same record to its callers.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WhenTheWriteFails_LeavesTheCachedRecordAsSaved()
        {
            var underTest = CreateTracker(_ => FailWriteAsync());
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200, cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(savedValues, TrackedValues.Of(record));
            var recordReadBack = await underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.DeviceSubscriptionService, TestContext.Current.CancellationToken);
            Assert.Equal(SavedFeedVersion, recordReadBack.LastProcessedFeedVersion);
        }

        /// <summary>
        /// The same holds for the write that records the adapter's version and machine name.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WithAdapterVersion_WhenTheWriteFails_LeavesTheCachedRecordAsSaved()
        {
            var underTest = CreateTracker(_ => FailWriteAsync());
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, "5.3.0.0", "ADAPTER-HOST-2", cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(savedValues, TrackedValues.Of(record));
        }

        /// <summary>
        /// A failed metrics write must leave the record's cumulative counts as saved, because the tracker hands that same
        /// record to its callers.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_WhenTheWriteFails_LeavesTheCachedRecordAsSaved()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask, (_, _) => FailStatementAsync());
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2));

            Assert.Equal(savedValues, TrackedValues.Of(record));
        }

        /// <summary>
        /// Each service writes its metrics inside the transaction retry policy, which retries a transient failure such as
        /// a deadlock. The retry must go ahead and count the batch once: each attempt sends the database the batch's own
        /// counts, for the database to add to its totals, never a total computed from the cached record. The retry used to
        /// wait for ever on the flag that the failed attempt had left set.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_RetriedAfterATransientFailure_CountsTheBatchOnce()
        {
            var statements = new List<MetricsStatement>();
            var underTest = CreateTracker(_ => Task.CompletedTask, (_, parameters) =>
            {
                statements.Add(MetricsStatement.Of(parameters));
                return statements.Count == 1 ? FailStatementTransientlyAsync() : UpdateOneRowAsync();
            });
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);
            var retryPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            await AsyncAssert.CompletesWithinAsync(
                () => retryPolicy.ExecuteAsync(async pollyContext =>
                    await underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2),
                    new Context()),
                RetriedCompletionTimeout, "A metrics write retried after a deadlock", TestContext.Current.CancellationToken);

            var batch = new MetricsStatement(DIGAdapterService.DeviceSubscriptionService.ToString(), 7, 5, 2);
            Assert.Equal(new[] { batch, batch }, statements);
            Assert.Equal(savedValues, TrackedValues.Of(record));
        }

        /// <summary>
        /// A metrics write that succeeds leaves the cached record as it was, because the caller's transaction may still
        /// roll back; the next read reloads the record from the database instead. The write runs in the caller's unit of
        /// work, not on a connection of its own, and doesn't go through the entity persister.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_WhenTheWriteSucceeds_LeavesTheCachedRecordAndReloadsItOnTheNextRead()
        {
            var persistCallCount = 0;
            var underTest = CreateTracker(_ =>
            {
                persistCallCount++;
                return Task.CompletedTask;
            });
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);

            await underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2);

            Assert.Equal(savedValues, TrackedValues.Of(record));
            Assert.Equal(0, persistCallCount);
            underTest.Repository.Verify(repo => repo.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), false, underTest.Context), Times.Once);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Never);

            await underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.DeviceSubscriptionService, TestContext.Current.CancellationToken);

            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Once);
        }

        /// <summary>
        /// A metrics statement that updates no row, because the service's tracking record is missing, must fail, so that the
        /// caller's transaction rolls back rather than losing the batch's counts silently. The failure must not stop the next
        /// write, and must leave the cache as it was.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_WhenNoRowIsUpdated_FailsAndTheNextWriteGoesAhead()
        {
            var statementCount = 0;
            var underTest = CreateTracker(_ => Task.CompletedTask, (_, _) => ++statementCount == 1 ? UpdateNoRowAsync() : UpdateOneRowAsync());
            var record = underTest.CachedRecords[DIGAdapterService.DeviceSubscriptionService.ToString()];
            var savedValues = TrackedValues.Of(record);

            var exception = await Assert.ThrowsAsync<Exception>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2));

            Assert.Contains(DIGAdapterService.DeviceSubscriptionService.ToString(), exception.Message);
            Assert.False(underTest.Tracker.IsUpdating);
            Assert.Equal(savedValues, TrackedValues.Of(record));
            await underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.DeviceSubscriptionService, TestContext.Current.CancellationToken);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Never);

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.TelemetryDataService, DateTime.UtcNow, 7, 5, 2),
                CompletionTimeout, "Another service's tracking write after one that updated no row", TestContext.Current.CancellationToken);
            Assert.Equal(2, statementCount);
        }

        /// <summary>
        /// Only the metrics statement may save the batch metrics. The other tracking writes save the whole cached record
        /// through the entity persister, which writes the columns that this list names; a cached copy older than the
        /// database would otherwise overwrite the saved totals.
        /// </summary>
        [Fact]
        public void TrackingRecord_BatchMetrics_AreNotWrittenByTheEntityPersister()
        {
            var writtenColumns = PropertyHelper.GetInsertablePropertyNames(typeof(DbGdaOServiceTracking));

            Assert.DoesNotContain(nameof(DbGdaOServiceTracking.SuccessCount), writtenColumns);
            Assert.DoesNotContain(nameof(DbGdaOServiceTracking.FailureCount), writtenColumns);
            Assert.DoesNotContain(nameof(DbGdaOServiceTracking.LastBatchSize), writtenColumns);
            Assert.Contains(nameof(DbGdaOServiceTracking.EntitiesLastProcessedUtc), writtenColumns);
        }

        /// <summary>
        /// The metrics statement adds the batch's counts to the totals that the database holds, for the service's row
        /// only, and returns the id of the row it updated, on each database provider.
        /// </summary>
        [Theory]
        [InlineData(ConnectionInfo.DataAccessProviderType.PostgreSQL,
            @"UPDATE gda.""OServiceTracking""",
            @"""SuccessCount"" = COALESCE(""SuccessCount"", 0) + @SuccessCount",
            @"""FailureCount"" = COALESCE(""FailureCount"", 0) + @FailureCount",
            @"""LastBatchSize"" = @LastBatchSize",
            @"WHERE ""ServiceId"" = @ServiceId",
            @"RETURNING ""id""")]
        [InlineData(ConnectionInfo.DataAccessProviderType.SQLServer,
            "UPDATE gda.OServiceTracking",
            "SuccessCount = COALESCE(SuccessCount, 0) + @SuccessCount",
            "FailureCount = COALESCE(FailureCount, 0) + @FailureCount",
            "LastBatchSize = @LastBatchSize",
            "OUTPUT inserted.id",
            "WHERE ServiceId = @ServiceId")]
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync_Statement_AddsTheBatchToTheSavedTotalsAndReturnsTheId(ConnectionInfo.DataAccessProviderType providerType, params string[] expectedFragments)
        {
            string sql = null;
            var underTest = CreateTracker(_ => Task.CompletedTask, (statementSql, _) =>
            {
                sql = statementSql;
                return UpdateOneRowAsync();
            }, providerType);

            await underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2);

            var normalizedSql = string.Join(' ', sql.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            foreach (var expectedFragment in expectedFragments)
            {
                Assert.Contains(expectedFragment, normalizedSql);
            }
        }

        /// <summary>
        /// While it is being created, the tracker inserts a record for any service that has none, inside the same retry
        /// policy. A transient failure of that insert must be retried to completion. It used to stop the adapter from
        /// starting: the retry waited for ever, and so did the tracker's constructor.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task Constructor_WhenInsertingAMissingRecordFailsTransiently_RetriesAndCompletes()
        {
            var persistCallCount = 0;

            await AsyncAssert.CompletesWithinAsync(
                () => Task.Run(() => CreateTracker(_ => ++persistCallCount == 1 ? FailWriteTransientlyAsync() : Task.CompletedTask,
                    servicesWithoutRecords: [DIGAdapterService.TelemetryDataService]), TestContext.Current.CancellationToken),
                RetriedCompletionTimeout, "Creating a tracker whose insert of a missing record was retried", TestContext.Current.CancellationToken);

            Assert.Equal(2, persistCallCount);
        }

        /// <summary>
        /// Tracking writes run one at a time: a write that starts while another is in progress waits for it to end.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateDbOServiceTrackingRecordAsync_WhileAnotherWriteIsInProgress_WaitsForItToEnd()
        {
            var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstWriteMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var persistCallCount = 0;
            var statementCount = 0;
            var underTest = CreateTracker(async _ =>
            {
                if (Interlocked.Increment(ref persistCallCount) == 1)
                {
                    firstWriteStarted.SetResult();
                    await firstWriteMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
            }, (_, _) =>
            {
                Interlocked.Increment(ref statementCount);
                return UpdateOneRowAsync();
            });

            var firstWrite = underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200, cancellationToken: TestContext.Current.CancellationToken);
            await firstWriteStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            var secondWrite = underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.TelemetryDataService, DateTime.UtcNow, 7, 5, 2);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

            Assert.True(underTest.Tracker.IsUpdating);
            Assert.Equal(1, Volatile.Read(ref persistCallCount));
            Assert.Equal(0, Volatile.Read(ref statementCount));
            Assert.False(secondWrite.IsCompleted);

            firstWriteMayEnd.SetResult();
            await Task.WhenAll(firstWrite, secondWrite).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(1, persistCallCount);
            Assert.Equal(1, statementCount);
            Assert.False(underTest.Tracker.IsUpdating);
        }

        /// <summary>
        /// Waiting for the write in progress to end returns only once that write has ended.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WaitIfUpdatingAsync_WhileAWriteIsInProgress_ReturnsOnceItEnds()
        {
            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writeMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var underTest = CreateTracker(async _ =>
            {
                writeStarted.SetResult();
                await writeMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
            });

            var write = underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 200, cancellationToken: TestContext.Current.CancellationToken);
            await writeStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            var waitForWrite = underTest.Tracker.WaitIfUpdatingAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

            Assert.False(waitForWrite.IsCompleted);

            writeMayEnd.SetResult();
            await Task.WhenAll(write, waitForWrite).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.False(underTest.Tracker.IsUpdating);
        }

        /// <summary>
        /// A read that finds the cache stale reloads it from the database, through a retry policy that takes no token, so
        /// during a database outage the reload never ends. A stop must end the read's wait for it at once, and leave the
        /// cache stale, so that the next read reloads it again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetDbOServiceTrackingRecordAsync_CancelledWhileReloadingAStaleCache_ThrowsOperationCanceled_AndLeavesTheCacheStale()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask);
            var reloadNeverEnds = new TaskCompletionSource();
            underTest.Cache
                .Setup(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()))
                .Returns(reloadNeverEnds.Task);
            // A successful metrics write marks the cache stale.
            await underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2);
            using var cancellationTokenSource = new CancellationTokenSource();

            var read = underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.TelemetryDataService, cancellationTokenSource.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            Assert.False(read.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => read.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Once);

            underTest.Cache
                .Setup(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()))
                .Returns(Task.CompletedTask);
            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.TelemetryDataService, TestContext.Current.CancellationToken),
                CompletionTimeout, "The next read", TestContext.Current.CancellationToken);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Exactly(2));
        }

        /// <summary>
        /// A read that waits for another read's reload of a stale cache must end at a stop too, while the other read's
        /// reload goes on.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetDbOServiceTrackingRecordAsync_CancelledWhileAnotherReadReloadsAStaleCache_ThrowsOperationCanceled()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask);
            var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            underTest.Cache
                .Setup(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()))
                .Returns(() =>
                {
                    reloadStarted.TrySetResult();
                    // Never ends while the test runs.
                    return Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken);
                });
            await underTest.Tracker.UpdateDbOServiceTrackingRecordWithMetricsAsync(underTest.Context, DIGAdapterService.DeviceSubscriptionService, DateTime.UtcNow, 7, 5, 2);
            var readHoldingTheReload = underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.TelemetryDataService, TestContext.Current.CancellationToken);
            await reloadStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            using var cancellationTokenSource = new CancellationTokenSource();

            var waitingRead = underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.DeviceProvisioningService, cancellationTokenSource.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            Assert.False(waitingRead.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => waitingRead.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.False(readHoldingTheReload.IsCompleted);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Once);
        }

        /// <summary>
        /// A read of a cache that isn't stale can still wait on the database: the cache refreshes itself once its update
        /// interval has elapsed, through a retry policy that takes no token. A stop must end the read's wait for that
        /// refresh at once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetDbOServiceTrackingRecordAsync_CancelledWhileTheCacheRefreshesItself_ThrowsOperationCanceled()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask);
            var refreshNeverEnds = new TaskCompletionSource<DbGdaOServiceTracking>();
            underTest.Cache
                .Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>()))
                .Returns(refreshNeverEnds.Task);
            using var cancellationTokenSource = new CancellationTokenSource();

            var read = underTest.Tracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.TelemetryDataService, cancellationTokenSource.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            Assert.False(read.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => read.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            underTest.Cache.Verify(objectCache => objectCache.UpdateAsync(It.IsAny<bool>(), It.IsAny<IList<DbGdaOServiceTracking>>()), Times.Never);
        }

        /// <summary>
        /// The same holds for a read of the whole list.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GetDbOServiceTrackingListAsync_CancelledWhileTheCacheRefreshesItself_ThrowsOperationCanceled()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask);
            var refreshNeverEnds = new TaskCompletionSource<List<DbGdaOServiceTracking>>();
            underTest.Cache
                .Setup(objectCache => objectCache.GetObjectsAsync())
                .Returns(refreshNeverEnds.Task);
            using var cancellationTokenSource = new CancellationTokenSource();

            var read = underTest.Tracker.GetDbOServiceTrackingListAsync(cancellationTokenSource.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            Assert.False(read.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => read.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
        }
    }
}
