using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering the feed-paging behaviour of <see cref="GenericGeotabObjectCacher{T}"/> - specifically the
    /// conditions under which cache population stops - and how it recovers when an update fails.
    /// </summary>
    public class GenericGeotabObjectCacherTests
    {
        const int TestFeedResultsLimit = 5;
        const int TestCacheUpdateIntervalMinutes = 60;
        const int TestCacheRefreshIntervalMinutes = 1440;

        static User BuildUser(string id) => new() { Id = Id.Create(id) };

        /// <summary>
        /// Builds a <see cref="FeedResult{T}"/> containing <paramref name="recordCount"/> distinct <see cref="User"/>s.
        /// </summary>
        static FeedResult<User> BuildFeedResult(long toVersion, int recordCount, int firstIdNumber)
        {
            var data = new List<User>();
            for (var i = 0; i < recordCount; i++)
            {
                data.Add(BuildUser($"b{firstIdNumber + i}"));
            }
            return new FeedResult<User> { Data = data, ToVersion = toVersion };
        }

        /// <summary>
        /// Creates a cacher whose GetFeed calls return <paramref name="feedResults"/> in order. Once exhausted, further
        /// calls return an empty batch so that a correctly-terminating loop always ends.
        /// </summary>
        static (GenericGeotabObjectCacher<User> Cacher, Mock<IMyGeotabAPIHelper> ApiHelper) CreateCacher(
            IEnumerable<FeedResult<User>> feedResults, IList<User> getResults = null)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);
            adapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(true);

            // Always report the minimum inter-call interval as elapsed so that tests do not incur real delays.
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(true);

            var remainingFeedResults = new Queue<FeedResult<User>>(feedResults);
            var apiHelper = new Mock<IMyGeotabAPIHelper>();
            apiHelper
                .Setup(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => remainingFeedResults.Count > 0
                    ? remainingFeedResults.Dequeue()
                    : BuildFeedResult(long.MaxValue, 0, 0));
            apiHelper
                .Setup(helper => helper.GetAsync<User>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => getResults ?? new List<User>());

            var cacher = new GenericGeotabObjectCacher<User>(adapterConfiguration.Object, dateTimeHelper.Object, apiHelper.Object, Mock.Of<IAdapterStopTokens>());
            return (cacher, apiHelper);
        }

        static Task InitializeAsync(GenericGeotabObjectCacher<User> cacher, CancellationTokenSource cancellationTokenSource, bool useGetFeed) =>
            cacher.InitializeAsync(cancellationTokenSource, DateTime.UtcNow.Date, TestCacheUpdateIntervalMinutes,
                TestCacheRefreshIntervalMinutes, TestFeedResultsLimit, useGetFeed);

        /// <summary>
        /// A batch containing fewer records than the results limit does not mean the feed has been exhausted, because
        /// MyGeotab may apply the results limit before filtering the records it returns. Population must continue until
        /// an empty batch is received, otherwise the cache is silently left incomplete.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_ShortBatchBeforeExhaustion_ContinuesUntilFeedIsEmpty()
        {
            var feedResults = new[]
            {
                BuildFeedResult(100, 3, 1),   // Short batch (3 < 5) that is NOT the end of the feed.
                BuildFeedResult(200, 2, 4),
                BuildFeedResult(300, 0, 0)
            };
            var (cacher, apiHelper) = CreateCacher(feedResults);
            using var cancellationTokenSource = new CancellationTokenSource();

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Equal(5, cacher.GeotabObjectCache.Count);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Exactly(3));
        }

        /// <summary>
        /// A batch exactly at the results limit must not be treated as the end of the feed either.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_BatchAtResultsLimit_ContinuesUntilFeedIsEmpty()
        {
            var feedResults = new[]
            {
                BuildFeedResult(100, TestFeedResultsLimit, 1),
                BuildFeedResult(200, 0, 0)
            };
            var (cacher, apiHelper) = CreateCacher(feedResults);
            using var cancellationTokenSource = new CancellationTokenSource();

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Equal(TestFeedResultsLimit, cacher.GeotabObjectCache.Count);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// The Get retrieval path returns every object in a single call and has no version cursor to advance, so it must
        /// stop after one call rather than repeating the same request.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_WhenNotUsingGetFeed_RetrievesOnceAndStops()
        {
            var getResults = new List<User> { BuildUser("b1"), BuildUser("b2") };
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>(), getResults);
            using var cancellationTokenSource = new CancellationTokenSource();

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: false);

            Assert.Equal(2, cacher.GeotabObjectCache.Count);
            apiHelper.Verify(helper => helper.GetAsync<User>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// If the feed returns records without advancing its version, continuing would repeat the same request
        /// indefinitely. Population must stop instead.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_WhenFeedVersionDoesNotAdvance_StopsInsteadOfLoopingIndefinitely()
        {
            var feedResults = new[]
            {
                BuildFeedResult(100, 2, 1),
                BuildFeedResult(100, 2, 3)    // Same version as the previous batch.
            };
            var (cacher, apiHelper) = CreateCacher(feedResults);
            using var cancellationTokenSource = new CancellationTokenSource();

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Equal(4, cacher.GeotabObjectCache.Count);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }

        /// <summary>
        /// An empty first batch means there is nothing to cache and only one call should be made.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_WhenFeedIsEmpty_CachesNothing()
        {
            var feedResults = new[] { BuildFeedResult(100, 0, 0) };
            var (cacher, apiHelper) = CreateCacher(feedResults);
            using var cancellationTokenSource = new CancellationTokenSource();

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Empty(cacher.GeotabObjectCache);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// After a failed update, the cacher must not report that an update is still in progress, and waiting for the
        /// update in progress to end must return.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsUpdatingAndWaitIfUpdatingAsync_AfterAFailedUpdate_ReportNoUpdateInProgress()
        {
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .Setup(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SimulatedFailureException("Simulated failure of a GetFeed call."));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true));

            Assert.False(cacher.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(cacher.WaitIfUpdatingAsync, TimeSpan.FromSeconds(5), "WaitIfUpdatingAsync after a failed update",
                TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// After a failed update, the next update runs and fills the cache.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_AfterAFailedUpdate_TheNextUpdateFillsTheCache()
        {
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new SimulatedFailureException("Simulated failure of a GetFeed call."))
                .ReturnsAsync(BuildFeedResult(100, 2, 1))
                .ReturnsAsync(BuildFeedResult(200, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true));
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.True(cacher.IsInitialized);
            Assert.Equal(2, cacher.GeotabObjectCache.Count);
        }

        /// <summary>
        /// Makes the next update of <paramref name="cacher"/> fall due, while the next refresh stays a day away. Only the
        /// reference time's time of day counts: set an update interval before the last update, plus 1 ms, it makes the
        /// next update fall due 1 ms after the last one.
        /// </summary>
        static async Task MakeNextUpdateDueAsync<T>(GenericGeotabObjectCacher<T> cacher) where T : Entity
        {
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-TestCacheUpdateIntervalMinutes).AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        /// <summary>
        /// A cache update whose first GetFeed call returns a changed object and whose second call fails has already moved
        /// the feed version past that object. The object must not be lost: the next update that completes must still hold
        /// it among its changed objects, for the processor to stage, as well as the objects that update returned itself.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_AfterAGetFeedCallFailsPartWayThroughAnUpdate_TheNextUpdateStillHoldsTheObjectsAlreadyFetched()
        {
            var userB1Changed = BuildUser("b1");
            var userB3 = BuildUser("b3");
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [userB1Changed], ToVersion = 300 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [userB3], ToVersion = 400 })
                .ReturnsAsync(BuildFeedResult(500, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            await MakeNextUpdateDueAsync(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB1Changed, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b1"));
            Assert.Same(userB1Changed, cacher.GeotabObjectCache[Id.Create("b1")]);
            Assert.Equal(500, cacher.LastFeedVersion);
        }

        /// <summary>
        /// When several updates in a row fail part-way, the next update that completes holds what each of them fetched, one
        /// entry per Id as its latest version, as well as what it returned itself.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_AfterTwoUpdatesFailPartWay_TheNextUpdateHoldsTheLatestVersionOfEachObjectTheyFetched()
        {
            var userB1Changed = BuildUser("b1");
            var userB1ChangedAgain = BuildUser("b1");
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [userB1Changed], ToVersion = 300 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [userB1ChangedAgain, BuildUser("b3")], ToVersion = 400 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b4")], ToVersion = 500 })
                .ReturnsAsync(BuildFeedResult(600, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            await MakeNextUpdateDueAsync(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(new[] { "b1", "b3", "b4" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB1ChangedAgain, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b1"));
        }

        /// <summary>
        /// Only a failed update's objects are carried into the next one. The objects of an update that completed were the
        /// processor's to stage after it: when the update after it fails, even on its first GetFeed call, the next update
        /// that completes holds only its own objects.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_WhenAnUpdateFailsAfterOneThatCompleted_TheNextUpdateDoesNotHoldTheCompletedUpdatesObjects()
        {
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1")], ToVersion = 300 })
                .ReturnsAsync(BuildFeedResult(400, 0, 0))
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b3")], ToVersion = 500 })
                .ReturnsAsync(BuildFeedResult(600, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);
            await MakeNextUpdateDueAsync(cacher);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);
            Assert.Equal(new[] { "b1" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()));

            await MakeNextUpdateDueAsync(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(new[] { "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()));
        }

        /// <summary>
        /// A refresh reads every object again, and the processor marks the rows missing from a refresh's changed objects
        /// deleted. So a refresh that follows a failed update must hold exactly what it read: an object the failed update
        /// fetched that the refresh no longer returns (deleted in MyGeotab meanwhile, say) must not be carried into it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_WhenARefreshFollowsAFailedUpdate_HoldsOnlyWhatTheRefreshRead()
        {
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b9")], ToVersion = 300 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 400 })
                .ReturnsAsync(BuildFeedResult(500, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);
            await MakeNextUpdateDueAsync(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));

            // Only the reference time's time of day counts: set just after the last refresh, it makes a refresh due again.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastRefreshedTimeUTC.AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b2" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Equal(new[] { "b1", "b2" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()).Order());
        }

        /// <summary>
        /// A call that finds no update due after a failed update must hand on nothing: what the failed update fetched is
        /// only part of an update, and the processors would stage it under the LastCacheOperationType of an earlier one (a
        /// refresh, whose merge marks every row missing from the batch deleted). The update that next completes hands it on.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_WhenNoUpdateIsDueAfterAFailedUpdate_HoldsNothingUntilAnUpdateCompletes()
        {
            var userB1Changed = BuildUser("b1");
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [userB1Changed], ToVersion = 300 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b3")], ToVersion = 400 })
                .ReturnsAsync(BuildFeedResult(500, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);
            await MakeNextUpdateDueAsync(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource));

            // Only the reference time's time of day counts: set half an update interval before the last update, it puts the
            // next update half an interval after it and the next refresh nearly a day away.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-TestCacheUpdateIntervalMinutes / 2);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.None, cacher.GetRequiredCacheOperationType());
            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Empty(cacher.GeotabObjectsChangedInLastUpdate);

            await MakeNextUpdateDueAsync(cacher);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB1Changed, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b1"));
        }

        /// <summary>
        /// Makes no update of <paramref name="cacher"/> due. Only the reference time's time of day counts: set half an update
        /// interval before the last update, it puts the next update half an interval after it and the next refresh nearly a
        /// day away.
        /// </summary>
        static void MakeNoUpdateDue<T>(GenericGeotabObjectCacher<T> cacher) where T : Entity
        {
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-TestCacheUpdateIntervalMinutes / 2);
        }

        /// <summary>
        /// A forced update asked for while no update is due must still call MyGeotab, and hand on what it returned as an
        /// update. DiagnosticProcessor2 forces one when the data processors report diagnostics that the database does not
        /// hold yet, so that the records referring to them stop being skipped.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateGeotabObjectCacheAsync_WhenForcedWithNoUpdateDue_CallsGetFeedAndHandsOnWhatItReturnedAsAnUpdate()
        {
            var userB3 = BuildUser("b3");
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [userB3], ToVersion = 300 })
                .ReturnsAsync(BuildFeedResult(400, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);
            MakeNoUpdateDue(cacher);
            Assert.Equal(CacheOperationType.None, cacher.GetRequiredCacheOperationType());

            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource, forceUpdate: true);

            apiHelper.Verify(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()));
            Assert.Equal(new[] { "b1", "b2", "b3" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()).Order());
            Assert.Equal(400, cacher.LastFeedVersion);
        }

        /// <summary>
        /// A forced update that fails part-way is only part of an update, like any other: a call that then finds no update
        /// due, and is not forced, must hand on nothing, and the update that next completes, forced or not, hands on what
        /// the failed one fetched with its own.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_AfterAForcedUpdateFailsPartWay_HoldsNothingUntilAnUpdateCompletes()
        {
            var userB1Changed = BuildUser("b1");
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [userB1Changed], ToVersion = 300 })
                .ThrowsAsync(new MyGeotabConnectionException("Simulated loss of connectivity during a GetFeed call."))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b3")], ToVersion = 400 })
                .ReturnsAsync(BuildFeedResult(500, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);
            MakeNoUpdateDue(cacher);
            await Assert.ThrowsAsync<MyGeotabConnectionException>(() => cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource, forceUpdate: true));

            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.None, cacher.GetRequiredCacheOperationType());
            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Empty(cacher.GeotabObjectsChangedInLastUpdate);

            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource, forceUpdate: true);

            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB1Changed, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b1"));
            Assert.Equal(500, cacher.LastFeedVersion);
        }

        /// <summary>
        /// Forcing an update never replaces a refresh that is due: the refresh still clears the cache and reads every object
        /// again, and reports itself as a refresh, so that the processors mark the rows it no longer returns deleted.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateGeotabObjectCacheAsync_WhenForcedWhileARefreshIsDue_Refreshes()
        {
            var (cacher, apiHelper) = CreateCacher(Array.Empty<FeedResult<User>>());
            apiHelper
                .SetupSequence(helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 })
                .ReturnsAsync(BuildFeedResult(200, 0, 0))
                .ReturnsAsync(new FeedResult<User> { Data = [BuildUser("b2"), BuildUser("b3")], ToVersion = 300 })
                .ReturnsAsync(BuildFeedResult(400, 0, 0));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            // Only the reference time's time of day counts: set just after the last refresh, it makes a refresh due again.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastRefreshedTimeUTC.AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.Equal(CacheOperationType.Refresh, cacher.GetRequiredCacheOperationType());

            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource, forceUpdate: true);

            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b2", "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Equal(new[] { "b2", "b3" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()).Order());
        }

        /// <summary>
        /// An object saved again in MyGeotab between two GetFeed calls of one cache update comes back in both calls. The
        /// objects changed in that update must hold it once, as the version the later call returned: the processors stage
        /// that list, and two versions of one record in one staged batch leave the merge to pick between them by a stamp
        /// that two rows mapped within the same microsecond can share.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_WhenARefreshReturnsAnObjectTwice_HoldsOnlyItsLatestVersion()
        {
            var userB2Saved = BuildUser("b2");
            var userB2SavedAgain = BuildUser("b2");
            var feedResults = new[]
            {
                new FeedResult<User> { Data = [BuildUser("b1"), userB2Saved, BuildUser("b3")], ToVersion = 100 },
                new FeedResult<User> { Data = [userB2SavedAgain], ToVersion = 200 },
                BuildFeedResult(300, 0, 0)
            };
            var (cacher, _) = CreateCacher(feedResults);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b2", "b3" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB2SavedAgain, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b2"));
            Assert.Same(userB2SavedAgain, cacher.GeotabObjectCache[Id.Create("b2")]);
        }

        /// <summary>
        /// The same holds for an incremental update: an object that the update's GetFeed calls return several times is in
        /// the update's changed objects once, as its latest version, and an object the update didn't return is not.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task GeotabObjectsChangedInLastUpdate_WhenAnUpdateReturnsAnObjectTwice_HoldsOnlyItsLatestVersion()
        {
            var userB2SavedAgain = BuildUser("b2");
            var userB2SavedAThirdTime = BuildUser("b2");
            var feedResults = new[]
            {
                new FeedResult<User> { Data = [BuildUser("b1"), BuildUser("b2")], ToVersion = 100 },
                BuildFeedResult(200, 0, 0),
                new FeedResult<User> { Data = [userB2SavedAgain, BuildUser("b4")], ToVersion = 300 },
                new FeedResult<User> { Data = [userB2SavedAThirdTime], ToVersion = 400 },
                BuildFeedResult(500, 0, 0)
            };
            var (cacher, _) = CreateCacher(feedResults);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            // Only the reference time's time of day counts: set an update interval before the last update, plus 1 ms, it
            // makes the next update fall due 1 ms after the last one, while the next refresh stays a day away.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-TestCacheUpdateIntervalMinutes).AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b2", "b4" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Same(userB2SavedAThirdTime, cacher.GeotabObjectsChangedInLastUpdate.Single(user => user.Id.ToString() == "b2"));
            Assert.Same(userB2SavedAThirdTime, cacher.GeotabObjectCache[Id.Create("b2")]);
            Assert.Equal(3, cacher.GeotabObjectCache.Count);
        }

        static Rule BuildRule(string id, ExceptionRuleBaseType baseType) => new() { Id = Id.Create(id), BaseType = baseType };

        /// <summary>
        /// Creates a <see cref="Rule"/> cacher whose GetFeed calls return the <paramref name="feedBatches"/> in order, each
        /// with a higher version, then empty batches.
        /// </summary>
        static GenericGeotabObjectCacher<Rule> CreateRuleCacher(bool trackZoneStops, Queue<List<Rule>> feedBatches)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.TimeoutSecondsForMyGeotabTasks).Returns(30);
            adapterConfiguration.Setup(configuration => configuration.TrackZoneStops).Returns(trackZoneStops);

            // Always report the minimum inter-call interval as elapsed so that tests do not incur real delays.
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(true);

            long feedVersion = 0;
            var apiHelper = new Mock<IMyGeotabAPIHelper>();
            apiHelper
                .Setup(helper => helper.GetFeedAsync<Rule>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new FeedResult<Rule> { Data = feedBatches.Count > 0 ? feedBatches.Dequeue() : new List<Rule>(), ToVersion = ++feedVersion });

            return new GenericGeotabObjectCacher<Rule>(adapterConfiguration.Object, dateTimeHelper.Object, apiHelper.Object, Mock.Of<IAdapterStopTokens>());
        }

        static Task InitializeRuleCacherAsync(GenericGeotabObjectCacher<Rule> cacher, CancellationTokenSource cancellationTokenSource) =>
            cacher.InitializeAsync(cancellationTokenSource, DateTime.UtcNow.Date, TestCacheUpdateIntervalMinutes,
                TestCacheRefreshIntervalMinutes, TestFeedResultsLimit, true);

        /// <summary>
        /// With zone stops not tracked, ZoneStop Rules are left out of the cache, and the cacher reports which Rules it left
        /// out, so that their exception events can be told apart. Other Rules are cached and not reported.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsExcludedFromCache_WhenZoneStopsAreNotTracked_ReportsTheZoneStopRulesLeftOut()
        {
            var cacher = CreateRuleCacher(trackZoneStops: false, new Queue<List<Rule>>([[BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom)]]));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await InitializeRuleCacherAsync(cacher, cancellationTokenSource);

            Assert.Equal(new[] { "aCustomRule1" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()));
            Assert.True(cacher.IsExcludedFromCache(Id.Create("aZoneStopRule1")));
            Assert.False(cacher.IsExcludedFromCache(Id.Create("aCustomRule1")));
            Assert.False(cacher.IsExcludedFromCache(Id.Create("aNeverSeenRule1")));
            Assert.False(cacher.IsExcludedFromCache(null));
        }

        /// <summary>
        /// With zone stops tracked, every Rule is cached and none is reported as left out.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsExcludedFromCache_WhenZoneStopsAreTracked_ReportsNothing()
        {
            var cacher = CreateRuleCacher(trackZoneStops: true, new Queue<List<Rule>>([[BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom)]]));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await InitializeRuleCacherAsync(cacher, cancellationTokenSource);

            Assert.Equal(2, cacher.GeotabObjectCache.Count);
            Assert.False(cacher.IsExcludedFromCache(Id.Create("aZoneStopRule1")));
            Assert.False(cacher.IsExcludedFromCache(Id.Create("aCustomRule1")));
        }

        /// <summary>
        /// The report follows the feed's latest word on each Rule: a Rule that a later update returns as another type is
        /// cached and no longer reported, and a cached Rule that a later update returns as a ZoneStop Rule leaves the cache
        /// and is reported.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsExcludedFromCache_WhenAnUpdateReturnsARuleAsAnotherType_FollowsTheUpdate()
        {
            var cacher = CreateRuleCacher(trackZoneStops: false, new Queue<List<Rule>>(
            [
                [BuildRule("aRuleA", ExceptionRuleBaseType.ZoneStop), BuildRule("aRuleB", ExceptionRuleBaseType.Custom)],
                [],
                [BuildRule("aRuleA", ExceptionRuleBaseType.Custom), BuildRule("aRuleB", ExceptionRuleBaseType.ZoneStop)]
            ]));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeRuleCacherAsync(cacher, cancellationTokenSource);

            // Only the reference time's time of day counts: set an update interval before the last update, plus 1 ms, it
            // makes the next update fall due 1 ms after the last one, while the next refresh stays a day away.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-TestCacheUpdateIntervalMinutes).AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "aRuleA" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()));
            Assert.False(cacher.IsExcludedFromCache(Id.Create("aRuleA")));
            Assert.True(cacher.IsExcludedFromCache(Id.Create("aRuleB")));
        }

        /// <summary>
        /// A refresh empties the cache and fills it again from the start of the feed, but doesn't forget the Rules it left
        /// out: a ZoneStop Rule that the refresh's feed no longer returns (a deleted one, say) is still reported, so that
        /// its exception events, if MyGeotab sends them again, are still told apart.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task IsExcludedFromCache_AfterARefreshThatNoLongerReturnsTheRule_StillReportsIt()
        {
            var cacher = CreateRuleCacher(trackZoneStops: false, new Queue<List<Rule>>(
            [
                [BuildRule("aZoneStopRule1", ExceptionRuleBaseType.ZoneStop), BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom)],
                [],
                [BuildRule("aCustomRule1", ExceptionRuleBaseType.Custom)]
            ]));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await InitializeRuleCacherAsync(cacher, cancellationTokenSource);

            // Only the reference time's time of day counts: set just after the last refresh, it makes a refresh due again.
            cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastRefreshedTimeUTC.AddMilliseconds(1);
            await Task.Delay(20, TestContext.Current.CancellationToken);
            await cacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource);

            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "aCustomRule1" }, cacher.GeotabObjectCache.Keys.Select(id => id.ToString()));
            Assert.True(cacher.IsExcludedFromCache(Id.Create("aZoneStopRule1")));
        }

        /// <summary>
        /// After a restart, a feed processor's device or diagnostic filterer can be the first to need the shared cache, and
        /// it runs the cache's initial refresh itself. The processor that owns the cache calls InitializeAsync in its first
        /// iteration, whether or not the cache is initialized by then. On a cache a filterer has initialized, that call must
        /// fetch nothing and leave the refresh's objects in place, as a refresh, for the processor to stage them and mark the
        /// rows the refresh did not return deleted; otherwise what changed in MyGeotab while the adapter was down waits for
        /// the next refresh.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_AfterAFiltererRanTheInitialRefresh_LeavesTheRefreshsObjectsForTheOwnerToStage()
        {
            var (cacher, apiHelper) = CreateCacher([BuildFeedResult(100, 2, 1)]);
            var filterer = new GenericGeotabObjectFiltererBase<User>(cacher);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await filterer.InitializeAsync(cancellationTokenSource, "*", DateTime.UtcNow.Date, TestCacheUpdateIntervalMinutes,
                TestCacheRefreshIntervalMinutes, TestFeedResultsLimit, true);
            Assert.True(cacher.IsInitialized);
            var lastUpdatedTimeUtc = cacher.LastUpdatedTimeUTC;

            await InitializeAsync(cacher, cancellationTokenSource, useGetFeed: true);

            Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
            Assert.Equal(new[] { "b1", "b2" }, cacher.GeotabObjectsChangedInLastUpdate.Select(user => user.Id.ToString()).Order());
            Assert.Equal(lastUpdatedTimeUtc, cacher.LastUpdatedTimeUTC);
            apiHelper.Verify(
                helper => helper.GetFeedAsync<User>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }
    }
}
