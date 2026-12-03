using Moq;
using Moq.Protected;
using MyGeotabAPIAdapter.Configuration;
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

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how <see cref="ServiceTracker{T}"/> recovers when a write of a service tracking record fails: the
    /// next write must go ahead, whichever service makes it, and the cached record must keep the values that were saved.
    /// Also how a wait for the cache reload lock ends when the adapter stops.
    /// </summary>
    public class ServiceTrackerTests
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
        const string ThisMachineName = "ADAPTER-HOST-2";
        const long SavedFeedVersion = 100;
        static readonly DateTime SavedEntitiesLastProcessedUtc = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);
        static readonly DateTime SavedRecordLastChangedUtc = new(2026, 10, 1, 8, 0, 1, DateTimeKind.Utc);

        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// A <see cref="ServiceTracker{T}"/> under test, the cached records that it reads and changes, and the context
        /// to give it.
        /// </summary>
        sealed record TrackerUnderTest(ServiceTracker<DbOServiceTracking2> Tracker,
            Dictionary<string, DbOServiceTracking2> CachedRecords, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> Context);

        /// <summary>
        /// The values of a <see cref="DbOServiceTracking2"/> that the tracker changes, for comparing a record with what it
        /// held before.
        /// </summary>
        sealed record TrackedValues(string AdapterVersion, string AdapterMachineName, DateTime? EntitiesLastProcessedUtc,
            long? LastProcessedFeedVersion, DateTime RecordLastChangedUtc, Common.DatabaseWriteOperationType DatabaseWriteOperationType)
        {
            public static TrackedValues Of(DbOServiceTracking2 record) => new(record.AdapterVersion, record.AdapterMachineName,
                record.EntitiesLastProcessedUtc, record.LastProcessedFeedVersion, record.RecordLastChangedUtc, record.DatabaseWriteOperationType);
        }

        /// <summary>
        /// Creates a tracker as <see cref="CreateTracker(Func{List{DbOServiceTracking2}, Task}, IGcapWriterStatusReporter, AdapterService[])"/>
        /// does, with the batch manifest switched off and a strict writer status store, so that any gcap call fails the test.
        /// </summary>
        static TrackerUnderTest CreateTracker(Func<List<DbOServiceTracking2>, Task> persist, params AdapterService[] servicesWithoutRecords)
        {
            return CreateTracker(persist, CreateReporter(false, new Mock<IGcapWriterStatusStore>(MockBehavior.Strict)), servicesWithoutRecords);
        }

        /// <summary>
        /// Creates a writer status reporter for this copy (<see cref="ThisMachineName"/>) over <paramref name="store"/>.
        /// </summary>
        static GcapWriterStatusReporter CreateReporter(bool enableBatchManifest, Mock<IGcapWriterStatusStore> store)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(enableBatchManifest);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns(ThisMachineName);
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(5, 3, 0, 0));
            return new GcapWriterStatusReporter(configuration.Object, environment.Object, Mock.Of<IExceptionHelper>(), store.Object);
        }

        /// <summary>
        /// A writer status store that records each start and announces each write, adding "announce ServiceId" to
        /// <paramref name="calls"/>.
        /// </summary>
        static Mock<IGcapWriterStatusStore> CreateRecordingStore(List<string> calls)
        {
            var store = new Mock<IGcapWriterStatusStore>();
            store
                .Setup(writerStatusStore => writerStatusStore.RecordStartAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(0);
            store
                .Setup(writerStatusStore => writerStatusStore.AnnounceTrackingWriteAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Callback<IDatabaseUnitOfWorkContext, string, string, long, CancellationToken>((_, serviceId, _, _, _) => calls.Add($"announce {serviceId}"))
                .ReturnsAsync(1);
            return store;
        }

        /// <summary>
        /// Creates a tracker whose cache holds a saved record for every <see cref="AdapterService"/> except those in
        /// <paramref name="servicesWithoutRecords"/>, which the tracker inserts while it is being created. Each write that
        /// the tracker hands to the persister runs <paramref name="persist"/>, which can fail the write or hold it.
        /// </summary>
        static TrackerUnderTest CreateTracker(Func<List<DbOServiceTracking2>, Task> persist, IGcapWriterStatusReporter gcapWriterStatusReporter, params AdapterService[] servicesWithoutRecords)
        {
            var cachedRecords = new Dictionary<string, DbOServiceTracking2>();
            long id = 1;
            foreach (var adapterService in Enum.GetValues<AdapterService>().Except(servicesWithoutRecords))
            {
                cachedRecords[adapterService.ToString()] = new DbOServiceTracking2
                {
                    id = id++,
                    ServiceId = adapterService.ToString(),
                    AdapterVersion = SavedAdapterVersion,
                    AdapterMachineName = SavedAdapterMachineName,
                    EntitiesLastProcessedUtc = SavedEntitiesLastProcessedUtc,
                    LastProcessedFeedVersion = SavedFeedVersion,
                    RecordLastChangedUtc = SavedRecordLastChangedUtc
                };
            }

            // Like AdapterGenericDbObjectCache, the cache hands out the cached instances themselves.
            var cache = new Mock<IGenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>>();
            cache
                .Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>()))
                .ReturnsAsync((string serviceId) => cachedRecords.GetValueOrDefault(serviceId));

            var persister = new Mock<IGenericEntityPersister<DbOServiceTracking2>>();
            persister
                .Setup(entityPersister => entityPersister.PersistEntitiesToDatabaseAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    It.IsAny<IEnumerable<DbOServiceTracking2>>(), It.IsAny<CancellationTokenSource>(), It.IsAny<Logging.LogLevel>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, IEnumerable<DbOServiceTracking2> entities,
                    CancellationTokenSource _, Logging.LogLevel _, bool _, bool _) => persist(entities.ToList()));

            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context
                .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>()))
                .Returns(() => CreateUnitOfWork());

            var tracker = new ServiceTracker<DbOServiceTracking2>(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), persister.Object, cache.Object, context.Object, gcapWriterStatusReporter, Mock.Of<IAdapterStopTokens>());
            return new TrackerUnderTest(tracker, cachedRecords, context.Object);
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
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200));

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.StatusDataProcessor2, DateTime.UtcNow, 300),
                CompletionTimeout, "Another service's tracking write after a failed one", TestContext.Current.CancellationToken);
            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200),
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
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, "5.3.0.0", "ADAPTER-HOST-2"));

            await AsyncAssert.CompletesWithinAsync(
                () => underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.StatusDataProcessor2, "5.3.0.0", "ADAPTER-HOST-2"),
                CompletionTimeout, "Another service's tracking write after a failed one", TestContext.Current.CancellationToken);
            Assert.Equal(2, persistCallCount);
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
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200));

            Assert.False(underTest.Tracker.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(underTest.Tracker.WaitIfUpdatingAsync, CompletionTimeout, "WaitIfUpdatingAsync after a failed write",
                TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// A failed write must leave the cached record holding the values that were saved, because the tracker hands that
        /// same record to its callers, such as a service that rolls its data feed back to the record's
        /// <see cref="DbOServiceTracking2.LastProcessedFeedVersion"/>.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WhenTheWriteFails_LeavesTheCachedRecordAsSaved()
        {
            var underTest = CreateTracker(_ => FailWriteAsync());
            var record = underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200));

            Assert.Equal(savedValues, TrackedValues.Of(record));
            var recordReadBack = await underTest.Tracker.GetDVIRLogService2InfoAsync();
            Assert.Equal(SavedFeedVersion, recordReadBack.LastProcessedFeedVersion);
        }

        /// <summary>
        /// The same holds for the write that records the adapter's version and machine name.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WithAdapterVersion_WhenTheWriteFails_LeavesTheCachedRecordAsSaved()
        {
            var underTest = CreateTracker(_ => FailWriteAsync());
            var record = underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, "5.3.0.0", "ADAPTER-HOST-2"));

            Assert.Equal(savedValues, TrackedValues.Of(record));
        }

        /// <summary>
        /// A successful write updates the cached record, so that the tracker reports the new values without reloading.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WhenTheWriteSucceeds_UpdatesTheCachedRecord()
        {
            var underTest = CreateTracker(_ => Task.CompletedTask);
            var entitiesLastProcessedUtc = new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc);

            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, entitiesLastProcessedUtc, 200);

            var record = underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()];
            Assert.Equal(200, record.LastProcessedFeedVersion);
            Assert.Equal(entitiesLastProcessedUtc, record.EntitiesLastProcessedUtc);
            Assert.True(record.RecordLastChangedUtc > SavedRecordLastChangedUtc);
        }

        /// <summary>
        /// Each service writes its tracking record inside the transaction retry policy, which retries a transient failure
        /// such as a deadlock. The retry must go ahead and save the record. It used to wait for ever on the flag that the
        /// failed attempt had left set.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task UpdateDbOServiceTrackingRecordAsync_RetriedAfterATransientFailure_SavesTheRecord()
        {
            var persistedFeedVersions = new List<long?>();
            var underTest = CreateTracker(entities =>
            {
                persistedFeedVersions.Add(entities.Single().LastProcessedFeedVersion);
                return persistedFeedVersions.Count == 1 ? FailWriteTransientlyAsync() : Task.CompletedTask;
            });
            var retryPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            await AsyncAssert.CompletesWithinAsync(
                () => retryPolicy.ExecuteAsync(async pollyContext =>
                    await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200), new Context()),
                RetriedCompletionTimeout, "A tracking write retried after a deadlock", TestContext.Current.CancellationToken);

            Assert.Equal(new long?[] { 200, 200 }, persistedFeedVersions);
            Assert.Equal(200, underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()].LastProcessedFeedVersion);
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
                    AdapterService.DVIRLogProcessor2), TestContext.Current.CancellationToken),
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
            var underTest = CreateTracker(async _ =>
            {
                if (Interlocked.Increment(ref persistCallCount) == 1)
                {
                    firstWriteStarted.SetResult();
                    await firstWriteMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
                }
            });

            var firstWrite = underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);
            await firstWriteStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            var secondWrite = underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.StatusDataProcessor2, DateTime.UtcNow, 300);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

            Assert.True(underTest.Tracker.IsUpdating);
            Assert.Equal(1, Volatile.Read(ref persistCallCount));
            Assert.False(secondWrite.IsCompleted);

            firstWriteMayEnd.SetResult();
            await Task.WhenAll(firstWrite, secondWrite).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(2, persistCallCount);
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

            var write = underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);
            await writeStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            var waitForWrite = underTest.Tracker.WaitIfUpdatingAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

            Assert.False(waitForWrite.IsCompleted);

            writeMayEnd.SetResult();
            await Task.WhenAll(write, waitForWrite).WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.False(underTest.Tracker.IsUpdating);
        }

        /// <summary>
        /// With the Cloud Analytics Publisher's batch manifest switched on, each tracking write of a service that has
        /// recorded its writer status is announced, after the write and in the same unit of work, with the id of the
        /// tracking row written; a write of a service that hasn't recorded it isn't.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WithTheBatchManifestSwitchedOn_AnnouncesEachWriteOfARegisteredServiceAfterIt()
        {
            var calls = new List<string>();
            var store = CreateRecordingStore(calls);
            var reporter = CreateReporter(true, store);
            var underTest = CreateTracker(entities =>
            {
                calls.Add($"persist {entities.Single().ServiceId}");
                return Task.CompletedTask;
            }, reporter);
            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, true);

            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);
            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, "5.3.0.0", ThisMachineName);
            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.StatusDataProcessor2, DateTime.UtcNow, 300);

            Assert.Equal(new[] { "persist DVIRLogProcessor2", "announce DVIRLogProcessor2", "persist DVIRLogProcessor2", "announce DVIRLogProcessor2", "persist StatusDataProcessor2" }, calls);
            var trackingId = underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()].id;
            store.Verify(writerStatusStore => writerStatusStore.AnnounceTrackingWriteAsync(underTest.Context, "DVIRLogProcessor2", ThisMachineName, trackingId, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// With the switch off, a tracking write announces nothing, even for a service that has recorded its writer status.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WithTheBatchManifestSwitchedOff_AnnouncesNothingEvenForARegisteredService()
        {
            var calls = new List<string>();
            var store = CreateRecordingStore(calls);
            var reporter = CreateReporter(false, store);
            var underTest = CreateTracker(_ => Task.CompletedTask, reporter);
            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, true);

            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);
            await underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, "5.3.0.0", ThisMachineName);

            Assert.Empty(calls);
        }

        /// <summary>
        /// The announce is part of the tracking write: if it fails, the write fails, and the cached record keeps the values
        /// that were saved.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_WhenTheAnnounceFails_FailsTheWriteAndLeavesTheCachedRecordAsSaved()
        {
            var store = CreateRecordingStore(new List<string>());
            store
                .Setup(writerStatusStore => writerStatusStore.AnnounceTrackingWriteAsync(It.IsAny<IDatabaseUnitOfWorkContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SimulatedFailureException("Simulated failure of a writer status announce."));
            var reporter = CreateReporter(true, store);
            var underTest = CreateTracker(_ => Task.CompletedTask, reporter);
            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, true);
            var record = underTest.CachedRecords[AdapterService.DVIRLogProcessor2.ToString()];
            var savedValues = TrackedValues.Of(record);

            await Assert.ThrowsAsync<SimulatedFailureException>(() =>
                underTest.Tracker.UpdateDbOServiceTrackingRecordAsync(underTest.Context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200));

            Assert.Equal(savedValues, TrackedValues.Of(record));
        }

        /// <summary>
        /// The records the tracker inserts while it is being created, for services that have none, aren't announced,
        /// whatever the switch: they're written before any service has recorded its writer status, and each service's own
        /// start refresh, which is announced, follows before it writes anything.
        /// </summary>
        [Fact]
        public async Task Constructor_InsertingAMissingRecord_DoesNotAnnounceIt()
        {
            var calls = new List<string>();
            var store = CreateRecordingStore(calls);
            var reporter = CreateReporter(true, store);
            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, true);

            CreateTracker(entities =>
            {
                calls.AddRange(entities.Select(entity => $"insert {entity.ServiceId}"));
                return Task.CompletedTask;
            }, reporter, AdapterService.DVIRLogProcessor2);

            Assert.Equal(new[] { "insert DVIRLogProcessor2" }, calls);
        }

        /// <summary>
        /// A tracker of the first-generation services (OServiceTracking) announces nothing: those services write no table
        /// that the Cloud Analytics Publisher reads.
        /// </summary>
        [Fact]
        public async Task UpdateDbOServiceTrackingRecordAsync_OfAFirstGenerationTracker_AnnouncesNothing()
        {
            var calls = new List<string>();
            var store = CreateRecordingStore(calls);
            var reporter = CreateReporter(true, store);
            await reporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, true);
            var cachedRecords = Enum.GetValues<AdapterService>().ToDictionary(adapterService => adapterService.ToString(), adapterService => new DbOServiceTracking
            {
                id = (long)adapterService + 1,
                ServiceId = adapterService.ToString(),
                RecordLastChangedUtc = SavedRecordLastChangedUtc
            });
            var cache = new Mock<IGenericGenericDbObjectCache<DbOServiceTracking, AdapterGenericDbObjectCache<DbOServiceTracking>>>();
            cache.Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>())).ReturnsAsync((string serviceId) => cachedRecords.GetValueOrDefault(serviceId));
            var context = Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            var tracker = new ServiceTracker<DbOServiceTracking>(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbOServiceTracking>>(), cache.Object, context, reporter, Mock.Of<IAdapterStopTokens>());

            await tracker.UpdateDbOServiceTrackingRecordAsync(context, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);

            Assert.Empty(calls);
        }

        /// <summary>
        /// A read made while another read reloads the cached records waits for the reload lock. During a database outage
        /// that reload retries, and holds the lock, until the adapter stops. The stop must end the wait at once, with an
        /// <see cref="OperationCanceledException"/>, even while the reload holding the lock has not ended: here it ignores
        /// the stop, so that only the tracker's own wait is tested (the cache ends its own retries, as its tests show).
        /// Without the stop token, the wait lasted as long as the reload, and held the adapter's stop until the host gave up.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AReadWaitingForTheCacheReloadLock_WhenTheAdapterStops_EndsWithOperationCanceledException()
        {
            // How long the waiting read may take to end once the adapter stops. The stop ends the wait at once; the margin is
            // for a busy machine.
            var promptStopLimit = TimeSpan.FromSeconds(2);
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var cachedRecords = Enum.GetValues<AdapterService>().ToDictionary(adapterService => adapterService.ToString(), adapterService => new DbOServiceTracking2
            {
                id = (long)adapterService + 1,
                ServiceId = adapterService.ToString(),
                RecordLastChangedUtc = SavedRecordLastChangedUtc
            });
            var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reloadMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task HoldTheReloadAsync()
            {
                reloadStarted.TrySetResult();
                await reloadMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
            }
            var cache = new Mock<IGenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>>();
            cache.Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>())).ReturnsAsync((string serviceId) => cachedRecords.GetValueOrDefault(serviceId));
            cache.Setup(objectCache => objectCache.UpdateAsync(true, It.IsAny<IList<DbOServiceTracking2>>())).Returns(() => HoldTheReloadAsync());
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context
                .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>()))
                .Returns(() => CreateUnitOfWork());
            var tracker = new ServiceTracker<DbOServiceTracking2>(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbOServiceTracking2>>(),
                cache.Object, context.Object, CreateReporter(false, new Mock<IGcapWriterStatusStore>(MockBehavior.Strict)), adapterStopTokens);

            // A tracking write marks the cached records stale, so that the next read reloads them.
            await tracker.UpdateDbOServiceTrackingRecordAsync(context.Object, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, 200);
            var reloadingRead = tracker.GetDVIRLogService2InfoAsync();
            try
            {
                await reloadStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
                var waitingRead = tracker.GetStatusDataService2InfoAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
                Assert.False(waitingRead.IsCompleted);

                adapterStopTokens.SignalStop();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingRead.WaitAsync(promptStopLimit, TestContext.Current.CancellationToken));
                Assert.False(reloadingRead.IsCompleted);
            }
            finally
            {
                reloadMayEnd.TrySetResult();
            }
            await reloadingRead.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// The tracker can't be created without the adapter's stop signals, so that no caller can silently leave its reload
        /// waits without a stop.
        /// </summary>
        [Fact]
        public void Constructor_WithoutAdapterStopTokens_ThrowsArgumentNullException()
        {
            var exception = Assert.Throws<ArgumentNullException>(() => new ServiceTracker<DbOServiceTracking2>(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(),
                Mock.Of<IGenericEntityPersister<DbOServiceTracking2>>(), Mock.Of<IGenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>>(),
                Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), CreateReporter(false, new Mock<IGcapWriterStatusStore>(MockBehavior.Strict)), null));

            Assert.Equal("adapterStopTokens", exception.ParamName);
        }
    }
}
