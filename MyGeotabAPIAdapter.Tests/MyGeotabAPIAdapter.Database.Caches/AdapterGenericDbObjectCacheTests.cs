using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how <see cref="AdapterGenericDbObjectCache{T}"/> recovers when a refresh from the database fails:
    /// the next refresh must run, while a refresh requested during another one is still skipped. Also how a refresh that
    /// retries during a database outage ends when the adapter stops.
    /// </summary>
    public class AdapterGenericDbObjectCacheTests
    {
        // How long a refresh that should not wait may take. Unblocked, each refresh here takes milliseconds.
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(5);

        static DbDevice2 BuildDevice(long id, string geotabId) => new()
        {
            id = id,
            GeotabId = geotabId,
            RecordLastChangedUtc = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc).AddMinutes(id)
        };

        static Task<IEnumerable<DbDevice2>> ReturnDevicesAsync(params DbDevice2[] devices) => Task.FromResult<IEnumerable<DbDevice2>>(devices);

        // Not one of the failures that the transaction retry policy retries, so that each refresh fails at once.
        static Task<IEnumerable<DbDevice2>> FailQueryAsync() =>
            Task.FromException<IEnumerable<DbDevice2>>(new SimulatedFailureException("Simulated failure of a cache refresh query."));

        /// <summary>
        /// Creates a cache whose database queries return <paramref name="responses"/> in order, each of which returns
        /// rows, fails or waits. Its update interval never elapses, so that only InitializeAsync and forced updates query
        /// the database.
        /// </summary>
        static (AdapterGenericDbObjectCache<DbDevice2> Cache, Mock<IBaseRepository<DbDevice2>> Repository) CreateCache(
            params Func<Task<IEnumerable<DbDevice2>>>[] responses)
        {
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(false);

            var remainingResponses = new Queue<Func<Task<IEnumerable<DbDevice2>>>>(responses);
            var repository = new Mock<IBaseRepository<DbDevice2>>();
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                    It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() => remainingResponses.Dequeue()());

            var context = Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            var cache = new AdapterGenericDbObjectCache<DbDevice2>(dateTimeHelper.Object, context, repository.Object);
            return (cache, repository);
        }

        static void VerifyQueryCount(Mock<IBaseRepository<DbDevice2>> repository, int expectedCount) =>
            repository.Verify(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()), Times.Exactly(expectedCount));

        /// <summary>
        /// One failed refresh must not stop the next one. It used to leave a flag set that made every later refresh
        /// return without querying, so the cache stopped refreshing for the life of the process.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_AfterAFailedRefresh_TheNextRefreshRuns()
        {
            var (cache, repository) = CreateCache(() => ReturnDevicesAsync(BuildDevice(1, "b1")), FailQueryAsync,
                () => ReturnDevicesAsync(BuildDevice(2, "b2")));
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.UpdateAsync(true));
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "The refresh after a failed one",
                TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 3);
            Assert.Equal(2, await cache.GetObjectIdAsync("b2"));
            Assert.Equal(2, cache.Count);
        }

        /// <summary>
        /// If the first load fails, a later initialization must load the cache. The flag left set by the failure used to
        /// make every later initialization return without loading anything, so the cache stayed empty.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_AfterAFailedFirstLoad_ALaterInitializationLoadsTheCache()
        {
            var (cache, repository) = CreateCache(FailQueryAsync, () => ReturnDevicesAsync(BuildDevice(1, "b1"), BuildDevice(2, "b2")));

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.InitializeAsync(Databases.AdapterDatabase));
            Assert.False(cache.IsInitialized);
            await AsyncAssert.CompletesWithinAsync(() => cache.InitializeAsync(Databases.AdapterDatabase), CompletionTimeout,
                "The initialization after a failed first load", TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 2);
            Assert.True(cache.IsInitialized);
            Assert.Equal(2, cache.Count);
        }

        /// <summary>
        /// After a failed refresh, the cache must not report that a refresh is still in progress.
        /// </summary>
        [Fact]
        public async Task IsUpdating_AfterAFailedRefresh_IsFalse()
        {
            var (cache, repository) = CreateCache(() => ReturnDevicesAsync(BuildDevice(1, "b1")), FailQueryAsync);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.UpdateAsync(true));

            VerifyQueryCount(repository, 2);
            Assert.False(cache.IsUpdating);
        }

        /// <summary>
        /// A refresh can also fail after its query, while it applies the rows to the cache: here, because two rows have
        /// the same GeotabId, which the cache rejects. The next refresh must still run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_AfterARefreshFailsWhileApplyingItsRows_TheNextRefreshRuns()
        {
            var (cache, repository) = CreateCache(() => ReturnDevicesAsync(BuildDevice(1, "b1")),
                () => ReturnDevicesAsync(BuildDevice(2, "b2"), BuildDevice(3, "b2")), () => ReturnDevicesAsync(BuildDevice(4, "b4")));
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<ArgumentException>(() => cache.UpdateAsync(true));
            Assert.False(cache.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout,
                "The refresh after one that failed while applying its rows", TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 3);
            Assert.Equal(4, await cache.GetObjectIdAsync("b4"));
        }

        /// <summary>
        /// A refresh requested while another is in progress returns at once without querying the database, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_WhileARefreshIsInProgress_SkipsInsteadOfWaiting()
        {
            var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (cache, repository) = CreateCache(() => ReturnDevicesAsync(BuildDevice(1, "b1")), async () =>
            {
                refreshStarted.SetResult();
                await refreshMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
                return new[] { BuildDevice(2, "b2") };
            });
            await cache.InitializeAsync(Databases.AdapterDatabase);

            var refreshInProgress = cache.UpdateAsync(true);
            await refreshStarted.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.True(cache.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "A refresh requested while another is in progress",
                TestContext.Current.CancellationToken);
            VerifyQueryCount(repository, 2);

            refreshMayEnd.SetResult();
            await refreshInProgress.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
            Assert.False(cache.IsUpdating);
            Assert.Equal(2, await cache.GetObjectIdAsync("b2"));
        }

        // A failure that the transaction retry policy retries, as it does every failure to open a connection during a
        // database outage. Its first wait between attempts is at least 2 seconds.
        const string OpenConnectionFailureMessage = "An exception occurred while attempting to get an open database connection.";

        // How long an update or read may take to end once the adapter stops. The stop ends the retry policy's wait at once;
        // the margin is for a busy machine, and is still shorter than that first wait.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Creates a cache given <paramref name="adapterStopTokens"/>, whose database queries return <paramref name="devices"/>,
        /// or fail as during a database outage while <paramref name="outage"/> says so, completing
        /// <paramref name="outageQueryFailed"/> on each failure. Its update interval has elapsed while
        /// <paramref name="intervalElapsed"/> says so, so that a read updates it.
        /// </summary>
        static (AdapterGenericDbObjectCache<DbDevice2> Cache, Mock<IBaseRepository<DbDevice2>> Repository) CreateStoppableCache(
            IAdapterStopTokens adapterStopTokens, Func<bool> intervalElapsed, Func<bool> outage, TaskCompletionSource outageQueryFailed,
            Func<DbDevice2[]> devices)
        {
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(() => intervalElapsed());

            var repository = new Mock<IBaseRepository<DbDevice2>>();
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                    It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (outage())
                    {
                        outageQueryFailed.TrySetResult();
                        return Task.FromException<IEnumerable<DbDevice2>>(new Exception(OpenConnectionFailureMessage));
                    }
                    return ReturnDevicesAsync(devices());
                });

            var context = Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            var cache = new AdapterGenericDbObjectCache<DbDevice2>(dateTimeHelper.Object, context, repository.Object, adapterStopTokens);
            return (cache, repository);
        }

        /// <summary>
        /// A read that updates the cache during a database outage waits in the transaction retry policy. When the adapter
        /// stops, the read must end at once with an <see cref="OperationCanceledException"/>, leaving no update in
        /// progress and the cache's last update time as it was; and once the stop token is live again, as in a later run,
        /// an update must succeed. Without the stop token, the update retried for as long as the outage lasted, and held
        /// the adapter's stop until the host gave up.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task GetObjectIdAsync_WhenTheAdapterStopsDuringARetryWait_EndsWithOperationCanceledException_AndALaterUpdateSucceeds()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var intervalElapsed = false;
            var outage = false;
            var outageQueryFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var devices = new[] { BuildDevice(1, "b1") };
            var (cache, _) = CreateStoppableCache(adapterStopTokens, () => intervalElapsed, () => outage, outageQueryFailed, () => devices);
            await cache.InitializeAsync(Databases.AdapterDatabase);
            var lastUpdated = cache.LastUpdated;

            intervalElapsed = true;
            outage = true;
            try
            {
                var read = cache.GetObjectIdAsync("b1");
                await outageQueryFailed.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
                // In the retry policy's first wait, which lasts at least 2 seconds.
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
                Assert.True(cache.IsUpdating);

                adapterStopTokens.SignalStop();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
                Assert.False(cache.IsUpdating);
                Assert.Equal(lastUpdated, cache.LastUpdated);
            }
            finally
            {
                // Ends any update still retrying, should the stop not have ended it.
                outage = false;
            }

            adapterStopTokens.SwapInLiveStoppingToken();
            devices = new[] { BuildDevice(1, "b1"), BuildDevice(2, "b2") };
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "An update after the stop token is live again",
                TestContext.Current.CancellationToken);
            Assert.Equal(2, await cache.GetObjectIdAsync("b2"));
            Assert.False(cache.IsUpdating);
        }

        /// <summary>
        /// The same holds for an update called directly. Once the adapter has stopped, a further update ends at once with
        /// an <see cref="OperationCanceledException"/>, without querying the database.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task UpdateAsync_WhenTheAdapterStopsDuringARetryWait_EndsWithOperationCanceledException_AndALaterUpdateSucceeds()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var outage = false;
            var outageQueryFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var devices = new[] { BuildDevice(1, "b1") };
            var (cache, repository) = CreateStoppableCache(adapterStopTokens, () => false, () => outage, outageQueryFailed, () => devices);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            outage = true;
            try
            {
                var update = cache.UpdateAsync(true);
                await outageQueryFailed.Task.WaitAsync(CompletionTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                adapterStopTokens.SignalStop();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
                Assert.False(cache.IsUpdating);
                VerifyQueryCount(repository, 2);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.UpdateAsync(true).WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
                VerifyQueryCount(repository, 2);
            }
            finally
            {
                outage = false;
            }

            adapterStopTokens.SwapInLiveStoppingToken();
            devices = new[] { BuildDevice(1, "b1"), BuildDevice(2, "b2") };
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "An update after the stop token is live again",
                TestContext.Current.CancellationToken);
            Assert.Equal(2, cache.Count);
        }
    }
}
