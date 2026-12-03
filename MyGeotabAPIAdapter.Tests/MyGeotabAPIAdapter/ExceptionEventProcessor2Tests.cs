using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering which <see cref="ExceptionEvent"/>s returned by the feed <see cref="ExceptionEventProcessor2"/> maps
    /// for staging, depending on whether zone stops are tracked and on the device filter, what it records for a batch that
    /// has nothing left to persist, that stopping it ends the zone-stop filter's wait for the Rule cache, and that a batch
    /// fetched but not written is fetched again.
    /// </summary>
    public class ExceptionEventProcessor2Tests
    {
        const long FeedVersionReached = 42;

        // The Rules as the Rule cache's feed returns them, in full.
        static readonly Rule ZoneStopRule = new() { Id = Id.Create("aZoneStopRule1"), BaseType = ExceptionRuleBaseType.ZoneStop };
        static readonly Rule CustomRule = new() { Id = Id.Create("aCustomRule1"), BaseType = ExceptionRuleBaseType.Custom };

        /// <summary>
        /// Builds an <see cref="ExceptionEvent"/> as the ExceptionEvent feed returns it: its <see cref="Rule"/> carries only
        /// the Rule's Id.
        /// </summary>
        static ExceptionEvent BuildExceptionEvent(string id, Rule rule, string deviceId = "b1") => new()
        {
            Id = Id.Create(id),
            ActiveFrom = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc),
            ActiveTo = new DateTime(2026, 10, 1, 8, 5, 0, DateTimeKind.Utc),
            Device = new Go9 { Id = Id.Create(deviceId) },
            Rule = new Rule { Id = Id.Create(rule.Id.ToString()) }
        };

        /// <summary>
        /// Builds an <see cref="ExceptionEventProcessor2"/> over a single batch of <paramref name="exceptionEvents"/>, with
        /// a real <see cref="GeotabZoneStopFilterer"/> on <paramref name="ruleCacher"/> (by default, a real <see cref="Rule"/>
        /// cache whose feed returned <see cref="ZoneStopRule"/> and <see cref="CustomRule"/>), and with
        /// <paramref name="deviceFilterer"/> (by default, one that keeps every event). Each mapped <see cref="ExceptionEvent"/>
        /// is added to <paramref name="mappedExceptionEvents"/>; the first mapping cancels the run, so it ends before anything
        /// is written to the database.
        /// </summary>
        static async Task<(ExceptionEventProcessor2 Processor, Mock<IServiceTracker<DbOServiceTracking2>> ServiceTracker)> BuildProcessorAsync(
            bool trackZoneStops, List<ExceptionEvent> exceptionEvents, CancellationTokenSource stoppingTokenSource,
            List<ExceptionEvent> mappedExceptionEvents, IGeotabDeviceFilterer deviceFilterer = null, IGenericGeotabObjectCacher<Rule> ruleCacher = null)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(trackZoneStops);
            adapterConfiguration.Setup(configuration => configuration.EnableRuleCache).Returns(true);
            adapterConfiguration.Setup(configuration => configuration.ExceptionEventFeedIntervalSeconds).Returns(30);
            adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);

            var myGeotabAPIHelper = new Mock<IMyGeotabAPIHelper>();
            var ruleFeedResults = new Queue<FeedResult<Rule>>(
            [
                new FeedResult<Rule> { Data = [ZoneStopRule, CustomRule], ToVersion = 100 },
                new FeedResult<Rule> { Data = [], ToVersion = 100 }
            ]);
            myGeotabAPIHelper
                .Setup(helper => helper.GetFeedAsync<Rule>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => ruleFeedResults.Dequeue());
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(true);
            if (ruleCacher == null)
            {
                var populatedRuleCacher = new GenericGeotabObjectCacher<Rule>(adapterConfiguration.Object, dateTimeHelper.Object, myGeotabAPIHelper.Object, Mock.Of<IAdapterStopTokens>());
                using var cacheCancellationTokenSource = new CancellationTokenSource();
                await populatedRuleCacher.InitializeAsync(cacheCancellationTokenSource, DateTime.UtcNow.Date, 60, 1440, 5000, true);
                ruleCacher = populatedRuleCacher;
            }
            var awaiter = new NoWaitAwaiter(stoppingTokenSource);
            var zoneStopFilterer = new GeotabZoneStopFilterer(adapterConfiguration.Object, awaiter, ruleCacher, myGeotabAPIHelper.Object);

            var serviceTracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            serviceTracker
                .Setup(tracker => tracker.GetExceptionEventService2InfoAsync())
                .ReturnsAsync(new DbOServiceTracking2());

            var geotabIdConverter = new Mock<IGeotabIdConverter>();
            geotabIdConverter.Setup(converter => converter.ToLong(It.IsAny<Id>())).Returns(1);

            var mapper = new Mock<IGeotabExceptionEventDbStgExceptionEvent2ObjectMapper>();
            mapper
                .Setup(objectMapper => objectMapper.CreateEntity(It.IsAny<ExceptionEvent>(), It.IsAny<long>(), It.IsAny<long?>()))
                .Callback((ExceptionEvent exceptionEvent, long deviceId, long? driverId) =>
                {
                    mappedExceptionEvents.Add(exceptionEvent);
                    stoppingTokenSource.Cancel();
                })
                .Returns(() => new DbStgExceptionEvent2());

            // A batch with nothing to persist goes on to commit its tracking update.
            var adapterContext = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            adapterContext.Setup(context => context.TimeoutSecondsForDatabaseTasks).Returns(30);
            adapterContext
                .Setup(context => context.CreateUnitOfWork(Databases.AdapterDatabase))
                .Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));

            var processor = new ExceptionEventProcessor2(adapterConfiguration.Object, new Mock<IAdapterEnvironment<DbOServiceTracking2>>().Object,
                awaiter, new Mock<IExceptionHelper>().Object, new Mock<IGenericEntityPersister<DbStgExceptionEvent2>>().Object,
                new SingleBatchExceptionEventFeeder(exceptionEvents) { LastFeedVersion = FeedVersionReached }, deviceFilterer ?? new PassThroughDeviceFilterer(), geotabIdConverter.Object,
                mapper.Object, zoneStopFilterer, myGeotabAPIHelper.Object, serviceTracker.Object, new InertStateMachine(), adapterContext.Object,
                new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict),
                new Mock<IExceptionEventRuleIdResolver>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>());
            return (processor, serviceTracker);
        }

        /// <summary>
        /// Runs <see cref="ExceptionEventProcessor2"/> over a single batch of <paramref name="exceptionEvents"/> and returns
        /// the <see cref="ExceptionEvent"/>s that it passed to the mapper. The first mapping cancels the run, so it ends
        /// before anything is written to the database.
        /// </summary>
        static async Task<List<ExceptionEvent>> GetMappedExceptionEventsAsync(bool trackZoneStops, List<ExceptionEvent> exceptionEvents, CancellationToken testCancellationToken,
            IGeotabDeviceFilterer deviceFilterer = null)
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(testCancellationToken);
            var mappedExceptionEvents = new List<ExceptionEvent>();
            var (processor, _) = await BuildProcessorAsync(trackZoneStops, exceptionEvents, stoppingTokenSource, mappedExceptionEvents, deviceFilterer: deviceFilterer);

            // The run ends at the cancellation check that follows the mapping of the batch, with the stop's cancellation
            // rethrown as itself. Reaching the end of the iteration without mapping anything instead ends the run without an
            // exception, and fails this assertion.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunExecuteAsync(processor, stoppingTokenSource.Token));

            return mappedExceptionEvents;
        }

        /// <summary>
        /// Runs the processor's loop directly, so that the test controls its stopping token. The loop is
        /// <see cref="Microsoft.Extensions.Hosting.BackgroundService"/>'s protected ExecuteAsync method.
        /// </summary>
        static Task RunExecuteAsync(ExceptionEventProcessor2 processor, CancellationToken stoppingToken) =>
            (Task)typeof(ExceptionEventProcessor2)
                .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(processor, [stoppingToken])!;

        /// <summary>
        /// With zone stops not tracked, exceptions of ZoneStop rules are not to be persisted, so the processor must not
        /// map them for staging. The batch also holds an event of another rule, which must still be mapped.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WhenZoneStopsAreNotTracked_DoesNotMapZoneStopExceptionEvents()
        {
            var zoneStopExceptionEvent = BuildExceptionEvent("aZoneStopEvent1", ZoneStopRule);
            var customExceptionEvent = BuildExceptionEvent("aCustomEvent1", CustomRule);

            var mappedExceptionEvents = await GetMappedExceptionEventsAsync(trackZoneStops: false, [zoneStopExceptionEvent, customExceptionEvent],
                TestContext.Current.CancellationToken);

            Assert.Equal(new[] { customExceptionEvent.Id }, mappedExceptionEvents.Select(exceptionEvent => exceptionEvent.Id));
        }

        /// <summary>
        /// With zone stops tracked, exceptions of ZoneStop rules are mapped for staging like any other.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WhenZoneStopsAreTracked_MapsZoneStopExceptionEvents()
        {
            var zoneStopExceptionEvent = BuildExceptionEvent("aZoneStopEvent1", ZoneStopRule);
            var customExceptionEvent = BuildExceptionEvent("aCustomEvent1", CustomRule);

            var mappedExceptionEvents = await GetMappedExceptionEventsAsync(trackZoneStops: true, [zoneStopExceptionEvent, customExceptionEvent],
                TestContext.Current.CancellationToken);

            Assert.Equal(new[] { zoneStopExceptionEvent.Id, customExceptionEvent.Id }, mappedExceptionEvents.Select(exceptionEvent => exceptionEvent.Id));
        }

        /// <summary>
        /// A batch that the zone-stop filter empties has nothing to persist, but its events have been processed: the
        /// tracking update must save the feed version that the batch reached, or the saved version lags behind and those
        /// batches are fetched again after a rollback or restart.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WhenTheZoneStopFilterEmptiesTheBatch_SavesTheFeedVersionTheBatchReached()
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var mappedExceptionEvents = new List<ExceptionEvent>();
            var (processor, serviceTracker) = await BuildProcessorAsync(false, [BuildExceptionEvent("aZoneStopEvent1", ZoneStopRule)],
                stoppingTokenSource, mappedExceptionEvents);

            // With nothing mapped, the iteration runs to its end, and the wait that follows it stops the run.
            await RunExecuteAsync(processor, stoppingTokenSource.Token);

            Assert.Empty(mappedExceptionEvents);
            serviceTracker.Verify(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                AdapterService.ExceptionEventProcessor2, It.IsAny<DateTime?>(), FeedVersionReached), Times.Once);
        }

        /// <summary>
        /// The zone-stop filter applies to the events that the device filter kept, so an event of a device that isn't
        /// tracked stays out, whether or not zone stops are tracked.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecuteAsync_DoesNotMapExceptionEventsThatTheDeviceFilterLeavesOut(bool trackZoneStops)
        {
            var customExceptionEvent = BuildExceptionEvent("aCustomEvent1", CustomRule);
            var zoneStopExceptionEvent = BuildExceptionEvent("aZoneStopEvent1", ZoneStopRule);
            var untrackedDeviceExceptionEvent = BuildExceptionEvent("aCustomEvent2", CustomRule, deviceId: "bUntracked1");

            var mappedExceptionEvents = await GetMappedExceptionEventsAsync(trackZoneStops, [customExceptionEvent, zoneStopExceptionEvent, untrackedDeviceExceptionEvent],
                TestContext.Current.CancellationToken, new UntrackedDeviceFilterer(untrackedDeviceExceptionEvent.Device.Id));

            var expectedExceptionEventIds = trackZoneStops ? new[] { customExceptionEvent.Id, zoneStopExceptionEvent.Id } : new[] { customExceptionEvent.Id };
            Assert.Equal(expectedExceptionEventIds, mappedExceptionEvents.Select(exceptionEvent => exceptionEvent.Id));
        }

        /// <summary>
        /// After a restart, the zone-stop filter can wait up to 10 minutes for the Rule cache's first update. Stopping the
        /// service while the filter waits must end that wait, so the processor passes the filter its stopping token.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_WhenStoppedWhileTheZoneStopFilterWaitsForTheRuleCache_StopsWithoutWaiting()
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var mappedExceptionEvents = new List<ExceptionEvent>();
            var unpopulatedRuleCacher = new UnpopulatedRuleCacher(stoppingTokenSource);
            var (processor, _) = await BuildProcessorAsync(false, [BuildExceptionEvent("aCustomEvent1", CustomRule)], stoppingTokenSource,
                mappedExceptionEvents, ruleCacher: unpopulatedRuleCacher);

            // The Rule cache stops the run once the filter is waiting for it. If the filter didn't get the stopping token,
            // it would go on waiting for 10 minutes, and this test would time out.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunExecuteAsync(processor, stoppingTokenSource.Token));

            Assert.Equal(2, unpopulatedRuleCacher.LastUpdatedTimeReads);
            Assert.Empty(mappedExceptionEvents);
        }

        /// <summary>
        /// A MyGeotab connection failure after a batch is fetched and before it is written (here, from the device filter's
        /// first-time initialisation) leaves the batch uncommitted. The next iteration must roll the feed back to the saved
        /// version before it fetches, so that the batch is fetched again and its events are mapped for staging. Without the
        /// rollback, once connectivity was reported restored before that iteration began, the feed went on from the failed
        /// batch's version and the batch was lost. The first batch's only event has no device, so it stages nothing and its
        /// iteration commits the tracking update alone; the first mapping stops the run, before the staging write.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_AMyGeotabConnectionFailureBetweenTheFetchAndTheWrite_TheNextIterationRollsBackAndMapsTheBatch()
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var failure = new MyGeotabConnectionException("MyGeotab could not be reached.");
            var awaiter = new CountingAwaiter<ExceptionEventProcessor2>(stoppingTokenSource, 4);
            var feeder = new VersionedFeedFeeder<ExceptionEvent> { AdapterServiceType = AdapterService.ExceptionEventProcessor2 };
            var stateMachine = new RecordingStateMachine();
            var savedFeedVersions = new List<long?>();
            var mappedExceptionEvents = new List<ExceptionEvent>();
            var eventWithoutADevice = BuildExceptionEvent("aCustomEvent0", CustomRule);
            eventWithoutADevice.Device = null;
            var customExceptionEvent = BuildExceptionEvent("aCustomEvent1", CustomRule);
            feeder.Add(100, eventWithoutADevice);
            awaiter.OnWait = wait =>
            {
                if (wait == 1)
                {
                    feeder.Add(200, customExceptionEvent);
                }
            };

            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.ExceptionEventFeedIntervalSeconds).Returns(30);
            var serviceTracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            serviceTracker
                .Setup(tracker => tracker.GetExceptionEventService2InfoAsync())
                .ReturnsAsync(() => new DbOServiceTracking2 { LastProcessedFeedVersion = savedFeedVersions.LastOrDefault() });
            serviceTracker
                .Setup(tracker => tracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    AdapterService.ExceptionEventProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                .Returns((IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> _, AdapterService _, DateTime? _, long? lastProcessedFeedVersion) =>
                {
                    savedFeedVersions.Add(lastProcessedFeedVersion);
                    return Task.CompletedTask;
                });
            var geotabIdConverter = new Mock<IGeotabIdConverter>();
            geotabIdConverter.Setup(converter => converter.ToLong(It.IsAny<Id>())).Returns(1);
            var mapper = new Mock<IGeotabExceptionEventDbStgExceptionEvent2ObjectMapper>();
            mapper
                .Setup(objectMapper => objectMapper.CreateEntity(It.IsAny<ExceptionEvent>(), It.IsAny<long>(), It.IsAny<long?>()))
                .Callback((ExceptionEvent exceptionEvent, long deviceId, long? driverId) =>
                {
                    mappedExceptionEvents.Add(exceptionEvent);
                    stoppingTokenSource.Cancel();
                })
                .Returns(() => new DbStgExceptionEvent2());
            var adapterContext = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            adapterContext.Setup(context => context.TimeoutSecondsForDatabaseTasks).Returns(30);
            adapterContext
                .Setup(context => context.CreateUnitOfWork(Databases.AdapterDatabase))
                .Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));

            var processor = new ExceptionEventProcessor2(adapterConfiguration.Object, new Mock<IAdapterEnvironment<DbOServiceTracking2>>().Object,
                awaiter, new Mock<IExceptionHelper>().Object, new Mock<IGenericEntityPersister<DbStgExceptionEvent2>>().Object,
                feeder, new FailingOnceDeviceFilterer(2, failure), geotabIdConverter.Object, mapper.Object, new PassThroughZoneStopFilterer(),
                new Mock<IMyGeotabAPIHelper>().Object, serviceTracker.Object, stateMachine, adapterContext.Object,
                new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict),
                new Mock<IExceptionEventRuleIdResolver>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>());

            // The run ends at the cancellation check that follows the first mapping, or, with nothing mapped, at the fourth wait.
            try
            {
                await RunExecuteAsync(processor, stoppingTokenSource.Token);
            }
            catch (OperationCanceledException)
            {
            }

            Assert.Same(failure, Assert.Single(stateMachine.HandledExceptions));
            Assert.Equal(new[] { NLogLogLevelName.Error }, stateMachine.HandledLogLevels);
            Assert.Equal(new[] { "GetFeed", "GetFeed", "Rollback(100)", "GetFeed" }, feeder.Calls);
            Assert.Equal(new[] { customExceptionEvent.Id }, mappedExceptionEvents.Select(exceptionEvent => exceptionEvent.Id));
            Assert.Equal(new long?[] { 100 }, savedFeedVersions);
        }

        /// <summary>
        /// An awaiter that never waits, except for a delay. Reaching the wait between iterations stops the run, so that a run that maps nothing
        /// ends instead of polling again.
        /// </summary>
        class NoWaitAwaiter : IBackgroundServiceAwaiter<ExceptionEventProcessor2>
        {
            readonly CancellationTokenSource stoppingTokenSource;

            public NoWaitAwaiter(CancellationTokenSource stoppingTokenSource)
            {
                this.stoppingTokenSource = stoppingTokenSource;
            }

            public bool ServiceIsPausedForDatabaseMaintenance => false;

            public string ServiceName => nameof(ExceptionEventProcessor2);

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default) =>
                stoppingTokenSource.CancelAsync();

            public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);

            // A real delay: the callers rely on its length.
            public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
            public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();

            // Runs the call and nothing else: no pause, no hold.
            public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }

            public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();

            public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken) => Task.CompletedTask;

            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// A feeder, already initialized, whose first batch is the given <see cref="ExceptionEvent"/>s and every later batch empty.
        /// </summary>
        class SingleBatchExceptionEventFeeder : IGenericGeotabObjectFeeder<ExceptionEvent>
        {
            readonly List<ExceptionEvent> firstBatch;
            bool firstBatchReturned;

            public SingleBatchExceptionEventFeeder(List<ExceptionEvent> firstBatch)
            {
                this.firstBatch = firstBatch;
            }

            public AdapterService AdapterServiceType => AdapterService.ExceptionEventProcessor2;

            public FeedStartOption ConfiguredFeedStartOption => FeedStartOption.FeedVersion;

            public bool FeedCurrent => true;

            public int FeedPollingIntervalSeconds => 30;

            public ConcurrentDictionary<Id, ExceptionEvent> FeedResultData { get; } = new();

            public int FeedResultsLimit => 50000;

            public FeedStartOption FeedStartOption => FeedStartOption.FeedVersion;

            public DateTime FeedStartTimeUtc => DateTime.MinValue;

            public string Id => nameof(SingleBatchExceptionEventFeeder);

            public bool IsInitialized => true;

            public DateTime LastFeedRetrievalTimeUtc { get; set; }

            public long? LastFeedVersion { get; set; }

            public Task GetFeedDataBatchAsync(CancellationTokenSource cancellationTokenSource) => Task.CompletedTask;

            public List<ExceptionEvent> GetFeedResultDataValuesList()
            {
                if (firstBatchReturned)
                {
                    return [];
                }
                firstBatchReturned = true;
                return [.. firstBatch];
            }

            public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, int feedPollingIntervalSeconds, int feedResultsLimit, long? lastFeedVersion) => Task.CompletedTask;

            public void Rollback(long? lastProcessedFeedVersion) { }
        }

        /// <summary>
        /// A device filterer that keeps every entity.
        /// </summary>
        class PassThroughDeviceFilterer : IGeotabDeviceFilterer
        {
            public string Id => nameof(PassThroughDeviceFilterer);

            public Task<List<T>> ApplyDeviceFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity =>
                Task.FromResult(entitiesToBeFiltered);
        }

        /// <summary>
        /// A zone-stop filterer that keeps every event.
        /// </summary>
        class PassThroughZoneStopFilterer : IGeotabZoneStopFilterer
        {
            public string Id => nameof(PassThroughZoneStopFilterer);

            public Task<List<ExceptionEvent>> ApplyZoneStopFilterAsync(List<ExceptionEvent> exceptionEventsToBeFiltered, CancellationToken cancellationToken) =>
                Task.FromResult(exceptionEventsToBeFiltered);
        }

        /// <summary>
        /// A device filterer that leaves out the events of one device, as <c>DevicesToTrack</c> does for a device that isn't
        /// in it.
        /// </summary>
        class UntrackedDeviceFilterer : IGeotabDeviceFilterer
        {
            readonly Id untrackedDeviceId;

            public UntrackedDeviceFilterer(Id untrackedDeviceId)
            {
                this.untrackedDeviceId = untrackedDeviceId;
            }

            public string Id => nameof(UntrackedDeviceFilterer);

            public Task<List<T>> ApplyDeviceFilterAsync<T>(CancellationTokenSource cancellationTokenSource, List<T> entitiesToBeFiltered) where T : Entity =>
                Task.FromResult(entitiesToBeFiltered.Where(entity => entity is not ExceptionEvent exceptionEvent || untrackedDeviceId.Equals(exceptionEvent.Device?.Id) == false).ToList());
        }

        /// <summary>
        /// A Rule cache that never completes its first update. The zone-stop filter reads its last update time once to decide
        /// whether to wait, then once per pass of its wait loop: from the second read on, so while the filter waits, each
        /// read stops the run. Nothing else in it is used.
        /// </summary>
        class UnpopulatedRuleCacher : IGenericGeotabObjectCacher<Rule>
        {
            readonly CancellationTokenSource stoppingTokenSource;

            public UnpopulatedRuleCacher(CancellationTokenSource stoppingTokenSource)
            {
                this.stoppingTokenSource = stoppingTokenSource;
            }

            public int LastUpdatedTimeReads { get; private set; }

            public DateTime LastUpdatedTimeUTC
            {
                get
                {
                    LastUpdatedTimeReads++;
                    if (LastUpdatedTimeReads >= 2)
                    {
                        stoppingTokenSource.Cancel();
                    }
                    return default;
                }
            }

            public DateTime CacheIntervalDailyReferenceStartTimeUTC { get; set; }

            public int CacheRefreshIntervalMinutes { get; set; }

            public int CacheUpdateIntervalMinutes { get; set; }

            public int FeedResultsLimit { get; set; }

            public ConcurrentDictionary<Id, Rule> GeotabObjectCache { get; } = new();

            public IEnumerable<Rule> GeotabObjectsChangedInLastUpdate => [];

            public string Id => nameof(UnpopulatedRuleCacher);

            public bool IsInitialized => false;

            public bool IsUpdating => false;

            public CacheOperationType LastCacheOperationType { get; set; }

            public long? LastFeedVersion { get; set; }

            public DateTime LastPropagatedToDatabaseTimeUtc { get; set; }

            public DateTime LastRefreshedTimeUTC => default;

            public bool UseGetFeed { get; set; }

            public bool Any() => false;

            public CacheOperationType GetRequiredCacheOperationType() => CacheOperationType.None;

            public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, DateTime cacheIntervalDailyReferenceStartTimeUTC, int cacheUpdateIntervalMinutes,
                int cacheRefreshIntervalMinutes, int feedResultsLimit = IGenericGeotabObjectCacher<Rule>.DefaultFeedResultsLimit, bool useGetFeed = true) => Task.CompletedTask;

            public bool IsExcludedFromCache(Id id) => false;

            public Task UpdateGeotabObjectCacheAsync(CancellationTokenSource cancellationTokenSource, bool forceUpdate = false) => Task.CompletedTask;

            public Task WaitIfUpdatingAsync() => Task.CompletedTask;
        }

        /// <summary>
        /// A state machine that reports normal operation and ignores everything it is told.
        /// </summary>
        class InertStateMachine : IStateMachine2<DbMyGeotabVersionInfo2>
        {
            public State CurrentState => State.Normal;

            public string Id => nameof(InertStateMachine);

            public IReadOnlyCollection<StateReason> GetActiveStateReasons() => [];

            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;

            public string GetServicesNotYetRegistered() => string.Empty;

            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();

            public void HandleException(Exception exception, NLogLogLevelName logLevel) { }

            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);

            public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public bool IsStateReasonActive(StateReason stateReason) => false;

            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }

            public void SetStateReason(StateReason stateReason, bool isActive) { }

            public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
        }
    }
}
