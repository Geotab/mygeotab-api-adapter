using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering which <see cref="ExceptionEvent"/>s <see cref="GeotabZoneStopFilterer"/> filters-out, on a real
    /// <see cref="Rule"/> cache, and when it looks up a <see cref="Rule"/> via the MyGeotab API.
    /// </summary>
    public class GeotabZoneStopFiltererTests
    {
        // The Rules as MyGeotab returns them in full, from the Rule feed or a look-up.
        static Rule BuildRule(string id, ExceptionRuleBaseType baseType) => new() { Id = Id.Create(id), BaseType = baseType };

        /// <summary>
        /// Builds an <see cref="ExceptionEvent"/> as the ExceptionEvent feed returns it: its <see cref="Rule"/> carries only
        /// the Rule's Id, and no <see cref="Rule.BaseType"/>.
        /// </summary>
        static ExceptionEvent BuildExceptionEvent(string id, string ruleId) => new()
        {
            Id = Id.Create(id),
            Device = new Go9 { Id = Id.Create("b1") },
            Rule = new Rule { Id = Id.Create(ruleId) }
        };

        static List<string> Ids(IEnumerable<ExceptionEvent> exceptionEvents) => exceptionEvents.Select(exceptionEvent => exceptionEvent.Id.ToString()).ToList();

        /// <summary>
        /// A <see cref="GeotabZoneStopFilterer"/> on a real <see cref="Rule"/> cache, with one <see cref="IMyGeotabAPIHelper"/>
        /// mock serving the cache's feed (each call returns the next of <see cref="RuleFeedResults"/>, then an empty batch)
        /// and the filterer's look-ups. Everything it runs observes the test's <see cref="CancellationToken"/>.
        /// </summary>
        sealed class Harness
        {
            const int RuleCacheUpdateIntervalMinutes = 60;
            const int RuleCacheRefreshIntervalMinutes = 1440;

            readonly CancellationToken cancellationToken;
            public Mock<IAdapterConfiguration> AdapterConfiguration { get; } = new();
            public Mock<IMyGeotabAPIHelper> MyGeotabAPIHelper { get; } = new();
            public Queue<List<Rule>> RuleFeedResults { get; } = new();
            public GenericGeotabObjectCacher<Rule> RuleCacher { get; }
            public GeotabZoneStopFilterer Filterer { get; }
            long ruleFeedVersion = 0;

            public Harness(CancellationToken cancellationToken, bool trackZoneStops, bool enableRuleCache = true, IAdapterConfiguration ruleCacherAdapterConfiguration = null)
            {
                this.cancellationToken = cancellationToken;
                AdapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(trackZoneStops);
                AdapterConfiguration.Setup(configuration => configuration.EnableRuleCache).Returns(enableRuleCache);
                AdapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);

                MyGeotabAPIHelper
                    .Setup(helper => helper.GetFeedAsync<Rule>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new FeedResult<Rule>
                    {
                        Data = RuleFeedResults.Count > 0 ? RuleFeedResults.Dequeue() : new List<Rule>(),
                        ToVersion = ++ruleFeedVersion
                    });
                // By default, a look-up finds nothing.
                MyGeotabAPIHelper
                    .Setup(helper => helper.GetAsync<Rule>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new List<Rule>());

                var dateTimeHelper = new Mock<IDateTimeHelper>();
                dateTimeHelper
                    .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                    .Returns(true);
                RuleCacher = new GenericGeotabObjectCacher<Rule>(ruleCacherAdapterConfiguration ?? AdapterConfiguration.Object, dateTimeHelper.Object, MyGeotabAPIHelper.Object, Mock.Of<IAdapterStopTokens>());
                Filterer = new GeotabZoneStopFilterer(AdapterConfiguration.Object, new NoWaitAwaiter<ExceptionEventProcessor2>(), RuleCacher, MyGeotabAPIHelper.Object)
                {
                    RuleCacheWaitPollInterval = TimeSpan.FromMilliseconds(10)
                };
            }

            /// <summary>
            /// Fills the Rule cache with <paramref name="rules"/>, as RuleProcessor2's first cache update does.
            /// </summary>
            public async Task InitializeRuleCacheAsync(params Rule[] rules)
            {
                RuleFeedResults.Enqueue([.. rules]);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await RuleCacher.InitializeAsync(cancellationTokenSource, DateTime.UtcNow.Date, RuleCacheUpdateIntervalMinutes, RuleCacheRefreshIntervalMinutes, 5000, true);
            }

            /// <summary>
            /// Updates the Rule cache with <paramref name="rules"/>, as one of RuleProcessor2's later cache updates does. The
            /// update is made due by moving the cache's reference time (only its time of day counts) to an update interval
            /// before the last update, plus 1 ms, so that the next update falls due 1 ms after the last one.
            /// </summary>
            public async Task UpdateRuleCacheAsync(params Rule[] rules)
            {
                RuleFeedResults.Enqueue([.. rules]);
                RuleCacher.CacheIntervalDailyReferenceStartTimeUTC = RuleCacher.LastUpdatedTimeUTC.AddMinutes(-RuleCacheUpdateIntervalMinutes).AddMilliseconds(1);
                await Task.Delay(20, cancellationToken);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await RuleCacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);
                Assert.Equal(CacheOperationType.Update, RuleCacher.LastCacheOperationType);
            }

            /// <summary>
            /// Makes the look-up of the Rule with the <paramref name="ruleId"/> return <paramref name="rules"/>.
            /// </summary>
            public void SetUpLookUp(string ruleId, params Rule[] rules) =>
                MyGeotabAPIHelper
                    .Setup(helper => helper.GetAsync<Rule>(It.Is<Search>(search => IsSearchForRule(search, ruleId)), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => new List<Rule>(rules));

            /// <summary>
            /// Makes the look-up of the Rule with the <paramref name="ruleId"/> throw <paramref name="exception"/>.
            /// </summary>
            public void SetUpFailingLookUp(string ruleId, Exception exception) =>
                MyGeotabAPIHelper
                    .Setup(helper => helper.GetAsync<Rule>(It.Is<Search>(search => IsSearchForRule(search, ruleId)), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(exception);

            /// <summary>
            /// Verifies the look-ups of the Rule with the <paramref name="ruleId"/>, each given the token the filter was given, so that a stop
            /// ends its retries.
            /// </summary>
            public void VerifyLookUps(string ruleId, Times times) =>
                MyGeotabAPIHelper.Verify(helper => helper.GetAsync<Rule>(It.Is<Search>(search => IsSearchForRule(search, ruleId)), It.IsAny<int>(), It.Is<CancellationToken>(token => token == cancellationToken)), times);

            public void VerifyNoLookUps() =>
                MyGeotabAPIHelper.Verify(helper => helper.GetAsync<Rule>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

            static bool IsSearchForRule(Search search, string ruleId) =>
                search is RuleSearch ruleSearch && ruleSearch.Id != null && ruleSearch.Id.ToString() == ruleId;

            public async Task<List<string>> FilterAsync(params ExceptionEvent[] exceptionEvents) =>
                Ids(await Filterer.ApplyZoneStopFilterAsync([.. exceptionEvents], cancellationToken));
        }

        /// <summary>
        /// With zone stops tracked, the filter keeps every event and neither consults the Rule cache nor looks anything
        /// up, even when the Rule cache (configured separately here) has left a ZoneStop Rule out.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenZoneStopsAreTracked_KeepsEveryEventWithoutLookingUpRules()
        {
            var ruleCacherAdapterConfiguration = new Mock<IAdapterConfiguration>();
            ruleCacherAdapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(false);
            ruleCacherAdapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: true, ruleCacherAdapterConfiguration: ruleCacherAdapterConfiguration.Object);
            await harness.InitializeRuleCacheAsync(BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop));
            Assert.True(harness.RuleCacher.IsExcludedFromCache(Id.Create("aZoneStopRule1")));

            var keptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"), BuildExceptionEvent("aUnknownEvent1", "aUnknownRule1"));

            Assert.Equal(new[] { "aZoneStopEvent1", "aUnknownEvent1" }, keptIds);
            harness.VerifyNoLookUps();
        }

        /// <summary>
        /// The events of a Rule that the Rule cache left out as a ZoneStop Rule are filtered-out without a look-up; the
        /// events of a cached Rule are kept.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithRulesTheCacheKnows_DropsZoneStopEventsWithoutLookingUpRules()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));

            var keptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"), BuildExceptionEvent("aCustomEvent1", "aCustomRule1"));

            Assert.Equal(new[] { "aCustomEvent1" }, keptIds);
            harness.VerifyNoLookUps();
        }

        /// <summary>
        /// A Rule that the Rule cache doesn't know (e.g. created since its last update) is looked up. The events of one
        /// that the look-up returns as a ZoneStop Rule are filtered-out, and the result is remembered: the next batch
        /// doesn't look it up again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithAnUnknownRuleThatIsAZoneStopRule_DropsItsEventsAndLooksItUpOnce()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aNewZoneStopRule1", BuildRule("aNewZoneStopRule1", ExceptionRuleBaseType.ZoneStop));

            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aNewZoneStopRule1"), BuildExceptionEvent("aCustomEvent1", "aCustomRule1"));
            var secondKeptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent2", "aNewZoneStopRule1"));

            Assert.Equal(new[] { "aCustomEvent1" }, firstKeptIds);
            Assert.Empty(secondKeptIds);
            harness.VerifyLookUps("aNewZoneStopRule1", Times.Once());
        }

        /// <summary>
        /// The events of an unknown Rule that the look-up returns as another type of Rule are kept, and that result is
        /// remembered too. (A filter that took any Rule found by the look-up for a ZoneStop Rule would drop them.)
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithAnUnknownRuleOfAnotherType_KeepsItsEventsAndLooksItUpOnce()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aNewCustomRule1", BuildRule("aNewCustomRule1", ExceptionRuleBaseType.Custom));

            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aNewCustomEvent1", "aNewCustomRule1"));
            var secondKeptIds = await harness.FilterAsync(BuildExceptionEvent("aNewCustomEvent2", "aNewCustomRule1"));

            Assert.Equal(new[] { "aNewCustomEvent1" }, firstKeptIds);
            Assert.Equal(new[] { "aNewCustomEvent2" }, secondKeptIds);
            harness.VerifyLookUps("aNewCustomRule1", Times.Once());
        }

        /// <summary>
        /// The events of an unknown Rule that the look-up doesn't find (e.g. a deleted Rule) are kept, since the Rule
        /// can't be classified. Nor does a look-up that returns some other Rule count as finding it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithAnUnknownRuleTheLookUpDoesNotFind_KeepsItsEvents()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aOtherIdReturned1", BuildRule("aSomeZoneStopRule1", ExceptionRuleBaseType.ZoneStop));

            var keptIds = await harness.FilterAsync(BuildExceptionEvent("aDeletedRuleEvent1", "aDeletedRule1"), BuildExceptionEvent("aOtherEvent1", "aOtherIdReturned1"));

            Assert.Equal(new[] { "aDeletedRuleEvent1", "aOtherEvent1" }, keptIds);
            harness.VerifyLookUps("aDeletedRule1", Times.Once());
            harness.VerifyLookUps("aOtherIdReturned1", Times.Once());
        }

        /// <summary>
        /// Events without a Rule that could be a ZoneStop Rule (no Rule, <see cref="NoRule"/> or a Rule without an Id) are
        /// kept without a look-up.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithEventsWithoutAClassifiableRule_KeepsThemWithoutLookingUpRules()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            var noRuleEvent = BuildExceptionEvent("aNoRuleEvent1", "aIgnored1");
            noRuleEvent.Rule = NoRule.Value;
            var nullRuleEvent = BuildExceptionEvent("aNullRuleEvent1", "aIgnored1");
            nullRuleEvent.Rule = null;
            var nullRuleIdEvent = BuildExceptionEvent("aNullRuleIdEvent1", "aIgnored1");
            nullRuleIdEvent.Rule = new Rule();

            var keptIds = await harness.FilterAsync(noRuleEvent, nullRuleEvent, nullRuleIdEvent);

            Assert.Equal(new[] { "aNoRuleEvent1", "aNullRuleEvent1", "aNullRuleIdEvent1" }, keptIds);
            harness.VerifyNoLookUps();
        }

        /// <summary>
        /// Several events of the same unknown Rule in one batch cost one look-up.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WithSeveralEventsOfAnUnknownRule_LooksItUpOnce()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aNewZoneStopRule1", BuildRule("aNewZoneStopRule1", ExceptionRuleBaseType.ZoneStop));

            var keptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aNewZoneStopRule1"), BuildExceptionEvent("aZoneStopEvent2", "aNewZoneStopRule1"));

            Assert.Empty(keptIds);
            harness.VerifyLookUps("aNewZoneStopRule1", Times.Once());
        }

        /// <summary>
        /// What the Rule cache learns about a Rule prevails over an earlier look-up: a Rule looked up as another type that
        /// the cache later leaves out as a ZoneStop Rule has its events filtered-out, without another look-up.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenTheCacheLaterLeavesOutARuleLookedUpAsAnotherType_DropsItsEvents()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aChangedRule1", BuildRule("aChangedRule1", ExceptionRuleBaseType.Custom));
            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent1", "aChangedRule1"));

            await harness.UpdateRuleCacheAsync(BuildRule("aChangedRule1", ExceptionRuleBaseType.ZoneStop));
            var secondKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent2", "aChangedRule1"));

            Assert.Equal(new[] { "aEvent1" }, firstKeptIds);
            Assert.Empty(secondKeptIds);
            harness.VerifyLookUps("aChangedRule1", Times.Once());
        }

        /// <summary>
        /// The same the other way round: a Rule looked up as a ZoneStop Rule that the cache later holds as another type of
        /// Rule has its events kept, without another look-up.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenTheCacheLaterHoldsARuleLookedUpAsAZoneStopRule_KeepsItsEvents()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aChangedRule1", BuildRule("aChangedRule1", ExceptionRuleBaseType.ZoneStop));
            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent1", "aChangedRule1"));

            await harness.UpdateRuleCacheAsync(BuildRule("aChangedRule1", ExceptionRuleBaseType.Custom));
            var secondKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent2", "aChangedRule1"));

            Assert.Empty(firstKeptIds);
            Assert.Equal(new[] { "aEvent2" }, secondKeptIds);
            harness.VerifyLookUps("aChangedRule1", Times.Once());
        }

        /// <summary>
        /// A failed look-up neither stops the feed nor pauses the adapter. The look-ups of that batch stop there: the result
        /// obtained before the failure is applied and remembered, and the events of the failing Rule and of the Rules not
        /// yet looked up are kept. The failing Rule is then left alone for a while, so that the next batch looks up the
        /// others instead of failing on it again; once that time has passed, it is looked up again.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ApplyZoneStopFilterAsync_WhenALookUpFails_KeepsTheEventsAndBacksOffThatRuleOnly(bool failureIsAConnectivityLoss)
        {
            Exception lookUpFailure = failureIsAConnectivityLoss
                ? new MyGeotabConnectionException("Simulated loss of connectivity during a Get call.")
                : new SimulatedFailureException("Simulated failure of a Get call.");
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            await harness.InitializeRuleCacheAsync(BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            harness.SetUpLookUp("aNewZoneStopRule0", BuildRule("aNewZoneStopRule0", ExceptionRuleBaseType.ZoneStop));
            harness.SetUpFailingLookUp("aFailingRule1", lookUpFailure);
            harness.SetUpLookUp("aNewZoneStopRule2", BuildRule("aNewZoneStopRule2", ExceptionRuleBaseType.ZoneStop));

            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent0", "aNewZoneStopRule0"), BuildExceptionEvent("aEvent1", "aFailingRule1"),
                BuildExceptionEvent("aEvent2", "aNewZoneStopRule2"));
            var secondKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent3", "aFailingRule1"), BuildExceptionEvent("aEvent4", "aNewZoneStopRule2"),
                BuildExceptionEvent("aEvent5", "aNewZoneStopRule0"));
            harness.Filterer.LookUpRetryInterval = TimeSpan.Zero;
            harness.SetUpLookUp("aFailingRule1", BuildRule("aFailingRule1", ExceptionRuleBaseType.ZoneStop));
            var thirdKeptIds = await harness.FilterAsync(BuildExceptionEvent("aEvent6", "aFailingRule1"));

            Assert.Equal(new[] { "aEvent1", "aEvent2" }, firstKeptIds);
            Assert.Equal(new[] { "aEvent3" }, secondKeptIds);
            Assert.Empty(thirdKeptIds);
            harness.VerifyLookUps("aNewZoneStopRule0", Times.Once());
            harness.VerifyLookUps("aFailingRule1", Times.Exactly(2));
            harness.VerifyLookUps("aNewZoneStopRule2", Times.Once());
        }

        /// <summary>
        /// With zone stops tracked, the filter doesn't wait for the Rule cache either.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenZoneStopsAreTracked_DoesNotWaitForTheRuleCache()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: true);
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromMinutes(10);

            var filterTask = harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"));

            Assert.True(filterTask.IsCompleted, "The filter waited for the Rule cache with zone stops tracked.");
            Assert.Equal(new[] { "aZoneStopEvent1" }, await filterTask);
            harness.VerifyNoLookUps();
        }

        /// <summary>
        /// The ExceptionEvent feed can start before the Rule cache's first update (the services start in turn), when the
        /// cache knows no Rule. The filter waits for that update rather than looking up every Rule, then uses the cache.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_BeforeTheRuleCacheIsPopulated_WaitsForItAndUsesIt()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromSeconds(20);

            // The filter starts waiting before it first yields; the cache is then populated.
            var filterTask = harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"), BuildExceptionEvent("aCustomEvent1", "aCustomRule1"));
            Assert.False(filterTask.IsCompleted);
            await harness.InitializeRuleCacheAsync(BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom));
            var keptIds = await filterTask;

            Assert.Equal(new[] { "aCustomEvent1" }, keptIds);
            harness.VerifyNoLookUps();
        }

        /// <summary>
        /// If the Rule cache isn't populated within the wait's limit, the filter looks up the Rules instead; and it doesn't
        /// wait again with later batches.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenTheRuleCacheIsNotPopulatedWithinTheLimit_LooksUpTheRulesAndDoesNotWaitAgain()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromMilliseconds(50);
            harness.SetUpLookUp("aZoneStopRule1", BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop));

            var firstKeptIds = await harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"));
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromMinutes(10);
            var secondFilterTask = harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent2", "aZoneStopRule1"));

            Assert.Empty(firstKeptIds);
            Assert.True(secondFilterTask.IsCompleted, "The second batch waited for the Rule cache again.");
            Assert.Empty(await secondFilterTask);
            harness.VerifyLookUps("aZoneStopRule1", Times.Once());
        }

        /// <summary>
        /// With the Rule cache disabled, the cache never fills, so the filter doesn't wait for it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenTheRuleCacheIsDisabled_LooksUpTheRulesWithoutWaiting()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false, enableRuleCache: false);
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromMinutes(10);
            harness.SetUpLookUp("aZoneStopRule1", BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop));

            var filterTask = harness.FilterAsync(BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1"), BuildExceptionEvent("aCustomEvent1", "aCustomRule1"));

            Assert.True(filterTask.IsCompleted, "The filter waited for a disabled Rule cache.");
            Assert.Equal(new[] { "aCustomEvent1" }, await filterTask);
        }

        /// <summary>
        /// Stopping the service ends the wait for the Rule cache.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ApplyZoneStopFilterAsync_WhenCancelledWhileWaitingForTheRuleCache_Throws()
        {
            var harness = new Harness(TestContext.Current.CancellationToken, trackZoneStops: false);
            harness.Filterer.RuleCacheWaitLimit = TimeSpan.FromMinutes(10);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            // The filter is started inside the assertion, and waits; the cancellation then ends its wait.
            var assertionTask = Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness.Filterer.ApplyZoneStopFilterAsync([BuildExceptionEvent("aZoneStopEvent1", "aZoneStopRule1")], cancellationTokenSource.Token));
            Assert.False(assertionTask.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            await assertionTask;
            harness.VerifyNoLookUps();
        }
    }
}
