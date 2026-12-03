using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Database maintenance while <see cref="GeotabZoneStopFilterer"/>, on behalf of <see cref="ExceptionEventProcessor2"/>,
    /// waits for the <see cref="Rule"/> cache's first update. Maintenance pauses RuleProcessor2, which updates the cache, so
    /// the cache can't fill while it runs. ExceptionEventProcessor2 writes nothing during the wait, so it counts as paused
    /// while maintenance is in progress; once it has, the filter returns only when maintenance ends (the processor writes
    /// the batch as soon as the filter returns); and the time it counts as paused doesn't count towards the wait's limit.
    /// Before, maintenance waited out its own limit for the service and skipped its work. The same goes for the filter's
    /// look-up, via the MyGeotab API, of a Rule that the cache doesn't know, which can go on for a long time while the
    /// MyGeotab API helper retries it; if the service counted as paused during a look-up, the filter returns, whether the
    /// look-up failed or not, only once maintenance ends. The tests use the real
    /// <see cref="StateMachine2{T}"/>, <see cref="BackgroundServiceAwaiter{T}"/> and <see cref="GenericGeotabObjectCacher{T}"/>.
    /// Nothing captures what the awaiter logs about ExceptionEventProcessor2, so these tests can run alongside any other.
    /// </summary>
    public class GeotabZoneStopFiltererMaintenancePauseTests
    {
        const string ServiceName = nameof(ExceptionEventProcessor2);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // The hold after the wait checks for the end of maintenance every 5 seconds.
        static readonly TimeSpan HoldEndTimeout = TimeSpan.FromSeconds(10);
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

        static Rule BuildRule(string id, ExceptionRuleBaseType baseType) => new() { Id = Id.Create(id), BaseType = baseType };

        static ExceptionEvent BuildExceptionEvent(string id, string ruleId) => new()
        {
            Id = Id.Create(id),
            Device = new Go9 { Id = Id.Create("b1") },
            Rule = new Rule { Id = Id.Create(ruleId) }
        };

        /// <summary>
        /// The filter on an empty <see cref="Rule"/> cache, with zone stops not tracked, and ExceptionEventProcessor2's real
        /// awaiter on a real state machine that lists only that service, as taking part in maintenance pauses.
        /// </summary>
        sealed class Harness
        {
            readonly Queue<List<Rule>> ruleFeedResults = new();
            readonly Mock<IMyGeotabAPIHelper> myGeotabAPIHelper = new();
            TaskCompletionSource<IList<Rule>> heldLookUp;

            /// <summary>
            /// Completed when the filter starts its first look-up of a <see cref="Rule"/> via the MyGeotab API.
            /// </summary>
            public TaskCompletionSource LookUpStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public StateMachine2<DbMyGeotabVersionInfo2> StateMachine { get; }
            public BackgroundServiceAwaiter<ExceptionEventProcessor2> Awaiter { get; }
            public GenericGeotabObjectCacher<Rule> RuleCacher { get; }
            public GeotabZoneStopFilterer Filterer { get; }

            public Harness(TimeSpan ruleCacheWaitLimit, TimeSpan? maintenanceCheckInterval = null)
            {
                var options = new List<ServiceOptions> { new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true } };
                StateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
                StateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
                StateMachine.RegisterService(ServiceName, true);
                Awaiter = new BackgroundServiceAwaiter<ExceptionEventProcessor2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), StateMachine);
                if (maintenanceCheckInterval.HasValue)
                {
                    Awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
                }

                var adapterConfiguration = new Mock<IAdapterConfiguration>();
                adapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(false);
                adapterConfiguration.Setup(configuration => configuration.EnableRuleCache).Returns(true);
                adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);
                myGeotabAPIHelper
                    .Setup(helper => helper.GetFeedAsync<Rule>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new FeedResult<Rule> { Data = ruleFeedResults.Count > 0 ? ruleFeedResults.Dequeue() : [], ToVersion = 1 });
                // A look-up finds nothing, so an event whose Rule had to be looked up is kept; unless a test holds the look-up
                // (HoldLookUp), standing in for the MyGeotab API helper's retries, and answers it itself.
                myGeotabAPIHelper
                    .Setup(helper => helper.GetAsync<Rule>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        LookUpStarted.TrySetResult();
                        return heldLookUp != null ? heldLookUp.Task : Task.FromResult<IList<Rule>>(new List<Rule>());
                    });
                var dateTimeHelper = new Mock<IDateTimeHelper>();
                dateTimeHelper
                    .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                    .Returns(true);
                RuleCacher = new GenericGeotabObjectCacher<Rule>(adapterConfiguration.Object, dateTimeHelper.Object, myGeotabAPIHelper.Object, Mock.Of<IAdapterStopTokens>());
                Filterer = new GeotabZoneStopFilterer(adapterConfiguration.Object, Awaiter, RuleCacher, myGeotabAPIHelper.Object)
                {
                    RuleCacheWaitLimit = ruleCacheWaitLimit,
                    RuleCacheWaitPollInterval = TimeSpan.FromMilliseconds(10)
                };
            }

            public bool IsMarkedPaused => StateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;

            public void SetMaintenance(bool inProgress) => StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, inProgress);

            /// <summary>
            /// Fills the Rule cache with <paramref name="rules"/>, as RuleProcessor2's first cache update does.
            /// </summary>
            public async Task PopulateRuleCacheAsync(params Rule[] rules)
            {
                ruleFeedResults.Enqueue([.. rules]);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                await RuleCacher.InitializeAsync(cancellationTokenSource, DateTime.UtcNow.Date, 60, 1440, 5000, true);
            }

            /// <summary>
            /// Starts the filter on an event of a ZoneStop Rule and an event of a Custom Rule.
            /// </summary>
            public async Task<List<string>> FilterAsync(CancellationToken cancellationToken)
            {
                var kept = await Filterer.ApplyZoneStopFilterAsync([BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"), BuildExceptionEvent("aCustomEvent1", "aCustomRule1")], cancellationToken);
                return kept.Select(exceptionEvent => exceptionEvent.Id.ToString()).ToList();
            }

            /// <summary>
            /// Makes every look-up from now on wait until the test answers it through the returned source, as a look-up does
            /// while the MyGeotab API helper retries a call that MyGeotab keeps timing out or answering with a 503.
            /// </summary>
            public TaskCompletionSource<IList<Rule>> HoldLookUp()
            {
                heldLookUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return heldLookUp;
            }

            /// <summary>
            /// Starts the filter on an event of a Custom Rule that the Rule cache knows and an event of a Rule that it doesn't
            /// know, which the filter has to look up.
            /// </summary>
            public async Task<List<string>> FilterWithALookUpAsync(CancellationToken cancellationToken)
            {
                var kept = await Filterer.ApplyZoneStopFilterAsync([BuildExceptionEvent("aCustomEvent1", "aCustomRule1"), BuildExceptionEvent("aNewEvent1", "aNewRule1")], cancellationToken);
                return kept.Select(exceptionEvent => exceptionEvent.Id.ToString()).ToList();
            }

            public void VerifyNoLookUps() => VerifyLookUps(Times.Never());

            public void VerifyLookUps(Times times) =>
                myGeotabAPIHelper.Verify(helper => helper.GetAsync<Rule>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), times);
        }

        static readonly Rule[] Rules = [BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom)];

        static async Task<bool> BecomesTrueWithinAsync(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            return condition();
        }

        static CancellationTokenSource CreateFilterTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each filter run is the test's own, started by it.
        /// <summary>
        /// Ends maintenance, stops the filter and observes its end, whatever it is: for a test's clean-up.
        /// </summary>
        static async Task CleanUpAsync(Harness harness, CancellationTokenSource filterTokenSource, Task filterTask)
        {
            harness.SetMaintenance(false);
            await filterTokenSource.CancelAsync();
            try
            {
                await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        static DatabaseMaintenanceService2 CreateMaintenanceService(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, TimeSpan pauseTimeout)
        {
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns("TEST-HOST");
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(DataAccessProviderType.NullValue);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            return new DatabaseMaintenanceService2(Mock.Of<IAdapterConfiguration>(), environment.Object, Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), stateMachine, Mock.Of<IStringHelper>(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>())
            {
                WaitTimeoutForPausingOtherServices = pauseTimeout,
                PauseCheckInterval = TimeSpan.FromMilliseconds(50)
            };
        }

        /// <summary>
        /// The real maintenance pause sees ExceptionEventProcessor2 paused, rather than timing out, while its zone-stop filter
        /// waits for the Rule cache.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task MaintenancePause_WhileTheFilterWaitsForTheRuleCache_Completes()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter didn't wait for the Rule cache.");

                var maintenance = CreateMaintenanceService(harness.StateMachine, TimeSpan.FromSeconds(8));
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = harness.StateMachine.GetServicesNotYetPausedForDbMaintenance();

                Assert.True(allPaused, $"The maintenance pause timed out waiting for: {notYetPaused}, while the zone-stop filter waited for the Rule cache.");
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// Maintenance starts and ends while the filter waits: the service is marked paused only while maintenance is in
        /// progress, and the filter goes on waiting for the Rule cache, then uses it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceStartsAndEndsWhileWaiting_TheServiceCountsAsPausedOnlyDuringIt_AndTheFilterGoesOnWaiting()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The service was marked paused without maintenance.");

                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused && harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused.");
                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => !harness.IsMarkedPaused && !harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                Assert.False(filterTask.IsCompleted, "The filter stopped waiting for the Rule cache when maintenance ended.");

                await harness.PopulateRuleCacheAsync(Rules);
                var kept = await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { "aCustomEvent1" }, kept);
                harness.VerifyNoLookUps();
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// The Rule cache is populated while maintenance is still in progress, as when a RuleProcessor2 pass already under way
        /// as maintenance starts completes the cache's first update before RuleProcessor2 reaches its own maintenance wait: the
        /// filter returns only once maintenance ends, since the processor writes the batch as soon as it returns.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task RuleCachePopulatedDuringMaintenance_TheFilterReturnsOnlyOnceMaintenanceEnds()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused, MarkTimeout), "The service was not marked paused.");

                await harness.PopulateRuleCacheAsync(Rules);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter returned while maintenance was still in progress.");
                Assert.True(harness.IsMarkedPaused, "The service stopped counting as paused while maintenance was still in progress.");

                harness.SetMaintenance(false);
                var kept = await filterTask.WaitAsync(HoldEndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { "aCustomEvent1" }, kept);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The mark stayed after the filter returned.");
                harness.VerifyNoLookUps();
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// Maintenance outlasts the wait's limit: the time the service counts as paused doesn't count towards the limit, so
        /// the filter still uses the Rule cache once it is populated after maintenance, rather than looking up the Rules.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TimePausedForMaintenance_DoesNotCountTowardsTheWaitLimit()
        {
            var waitLimit = TimeSpan.FromSeconds(2);
            var harness = new Harness(waitLimit, maintenanceCheckInterval: TimeSpan.FromMilliseconds(100));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused.");
                await Task.Delay(waitLimit + TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter returned while maintenance was in progress.");

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => !harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                await harness.PopulateRuleCacheAsync(Rules);
                var kept = await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);

                // Had the limit passed during maintenance, the filter would have looked up both Rules, found neither, and kept both events.
                Assert.Equal(new[] { "aCustomEvent1" }, kept);
                harness.VerifyNoLookUps();
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// The limit still applies after maintenance: if the Rule cache isn't populated, the filter stops waiting once the time
        /// waited outside maintenance reaches the limit (not before), and looks up the Rules instead. Leaving the time paused
        /// out of the limit must not make the wait endless.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AfterMaintenance_TheRestOfTheWaitLimitRunsOut_AndTheFilterLooksUpTheRules()
        {
            var waitLimit = TimeSpan.FromSeconds(1.5);
            var harness = new Harness(waitLimit, maintenanceCheckInterval: TimeSpan.FromMilliseconds(100));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused.");
                await Task.Delay(waitLimit + TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter returned while maintenance was in progress.");

                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => !harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                // Well under the limit has been waited outside maintenance so far: a little before maintenance, and this.
                await Task.Delay(TimeSpan.FromSeconds(0.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter stopped waiting before the rest of the limit had passed after maintenance.");

                var kept = await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);

                // The look-ups find neither Rule, so both events are kept.
                Assert.Equal(new[] { "aZoneStopEvent1", "aCustomEvent1" }, kept);
                harness.VerifyLookUps(Times.Exactly(2));
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// A stop while the filter is held for maintenance ends it with a cancellation at once, and clears the mark.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWhileHeldForMaintenance_EndsTheFilterWithACancellation_AndClearsTheMark()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterAsync(filterTokenSource.Token);
            try
            {
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused, MarkTimeout), "The service was not marked paused.");
                await harness.PopulateRuleCacheAsync(Rules);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter wasn't held for maintenance.");

                await filterTokenSource.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filterTask.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The mark stayed after the stop.");
                harness.VerifyNoLookUps();
            }
            finally
            {
                await CleanUpAsync(harness, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// Answers a held look-up, if it is still unanswered, then cleans up as <see cref="CleanUpAsync"/> does: a look-up
        /// takes no token, so a stop alone doesn't end it.
        /// </summary>
        static async Task CleanUpLookUpAsync(Harness harness, TaskCompletionSource<IList<Rule>> lookUp, CancellationTokenSource filterTokenSource, Task filterTask)
        {
            lookUp.TrySetResult([]);
            await CleanUpAsync(harness, filterTokenSource, filterTask);
        }

        /// <summary>
        /// The real maintenance pause sees ExceptionEventProcessor2 paused, rather than timing out, while its zone-stop filter
        /// looks up a Rule that the Rule cache doesn't know and the look-up goes on (the MyGeotab API helper retrying a call
        /// that MyGeotab keeps timing out or answering with a 503). Before, maintenance waited out its own limit for the
        /// service: Level 2 was skipped, and the periodic partition run failed.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task MaintenancePause_WhileARuleLookUpGoesOn_Completes()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);

                var maintenance = CreateMaintenanceService(harness.StateMachine, TimeSpan.FromSeconds(8));
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = harness.StateMachine.GetServicesNotYetPausedForDbMaintenance();

                Assert.True(allPaused, $"The maintenance pause timed out waiting for: {notYetPaused}, while the zone-stop filter looked up a Rule.");
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// Maintenance starts and ends during a look-up: the service is marked paused only while maintenance is in progress,
        /// and the filter goes on waiting for the look-up, then uses its result.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceStartsAndEndsDuringALookUp_TheServiceCountsAsPausedOnlyDuringIt_AndTheFilterUsesTheResult()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The service was marked paused without maintenance.");

                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused && harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused during the look-up.");
                harness.SetMaintenance(false);
                Assert.True(await BecomesTrueWithinAsync(() => !harness.IsMarkedPaused && !harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                Assert.False(filterTask.IsCompleted, "The filter returned before the look-up was answered.");

                lookUp.SetResult([BuildRule("aNewRule1", ExceptionRuleBaseType.ZoneStop)]);
                var kept = await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { "aCustomEvent1" }, kept);
                harness.VerifyLookUps(Times.Once());
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// A look-up that MyGeotab answers while maintenance is still in progress: the filter returns only once maintenance
        /// ends, since the processor writes the batch as soon as it returns.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ALookUpAnsweredDuringMaintenance_TheFilterReturnsOnlyOnceMaintenanceEnds()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused, MarkTimeout), "The service was not marked paused during the look-up.");

                lookUp.SetResult([BuildRule("aNewRule1", ExceptionRuleBaseType.ZoneStop)]);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter returned while maintenance was still in progress.");
                Assert.True(harness.IsMarkedPaused, "The service stopped counting as paused while maintenance was still in progress.");

                harness.SetMaintenance(false);
                var kept = await filterTask.WaitAsync(HoldEndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { "aCustomEvent1" }, kept);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The mark stayed after the filter returned.");
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// A look-up that fails while maintenance is in progress: the filter keeps the events of the Rule it couldn't look up,
        /// as outside maintenance, but returns them only once maintenance ends, since the processor writes the batch as soon
        /// as the filter returns, failure or not.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ALookUpThatFailsDuringMaintenance_TheFilterKeepsItsEvents_AndReturnsOnlyOnceMaintenanceEnds()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused, MarkTimeout), "The service was not marked paused during the look-up.");

                lookUp.SetException(new TimeoutException("The look-up gave up."));
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter returned while maintenance was still in progress, after the look-up failed.");
                Assert.True(harness.IsMarkedPaused, "The service stopped counting as paused while maintenance was still in progress, after the look-up failed.");

                harness.SetMaintenance(false);
                var kept = await filterTask.WaitAsync(HoldEndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { "aCustomEvent1", "aNewEvent1" }, kept);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The mark stayed after the filter returned.");
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// A stop while the filter is held for maintenance after a failed look-up ends it with a cancellation at once (the
        /// filter's handling of a failed look-up lets a cancellation through), and clears the mark.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWhileHeldAfterAFailedLookUp_EndsTheFilterWithACancellation_AndClearsTheMark()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                harness.SetMaintenance(true);
                Assert.True(await BecomesTrueWithinAsync(() => harness.IsMarkedPaused, MarkTimeout), "The service was not marked paused during the look-up.");
                lookUp.SetException(new TimeoutException("The look-up gave up."));
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(filterTask.IsCompleted, "The filter wasn't held for maintenance after the look-up failed.");

                await filterTokenSource.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => filterTask.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The mark stayed after the stop.");
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }

        /// <summary>
        /// With no maintenance, a look-up that takes a while doesn't mark the service paused, and the filter returns as soon
        /// as the look-up is answered: the wrap adds no delay. The awaiter checks for maintenance only every 5 seconds here, and
        /// the look-up is answered well before the first check, so a wrap that noticed the answer only at its next check would
        /// return about 3.5 seconds late, far beyond the bound.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithoutMaintenance_ASlowLookUp_DoesNotMarkTheService_AndTheFilterReturnsAsSoonAsItIsAnswered()
        {
            var harness = new Harness(TimeSpan.FromMinutes(10), maintenanceCheckInterval: TimeSpan.FromSeconds(5));
            await harness.PopulateRuleCacheAsync(Rules);
            var lookUp = harness.HoldLookUp();
            using var filterTokenSource = CreateFilterTokenSource();
            var filterTask = harness.FilterWithALookUpAsync(filterTokenSource.Token);
            try
            {
                await harness.LookUpStarted.Task.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(harness.IsMarkedPaused || harness.Awaiter.ServiceIsPausedForDatabaseMaintenance, "The service was marked paused without maintenance.");

                var sinceAnswered = Stopwatch.StartNew();
                lookUp.SetResult([BuildRule("aNewRule1", ExceptionRuleBaseType.Custom)]);
                var kept = await filterTask.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
                sinceAnswered.Stop();

                Assert.Equal(new[] { "aCustomEvent1", "aNewEvent1" }, kept);
                Assert.True(sinceAnswered.Elapsed < TimeSpan.FromSeconds(2), $"The filter returned {sinceAnswered.Elapsed} after the look-up was answered; the next maintenance check was due about 3.5 seconds after it.");
            }
            finally
            {
                await CleanUpLookUpAsync(harness, lookUp, filterTokenSource, filterTask);
            }
        }
#pragma warning restore VSTHRD003
    }
}
