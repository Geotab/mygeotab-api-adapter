using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how <see cref="GenericGeotabGUIDCacheableDbObjectCache2{T1, T2}"/> recovers when a refresh from the
    /// database fails: the next refresh must run, and a failed first load must leave the cache uninitialized, so that it
    /// is loaded again, while a refresh requested during another one is still skipped. Also how a refresh that retries
    /// during a database outage ends when the adapter stops.
    /// </summary>
    public class GenericGeotabGUIDCacheableDbObjectCache2Tests
    {
        // How long a refresh that should not wait may take. Unblocked, each refresh here takes milliseconds.
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(5);

        static DbDiagnosticId2 BuildDiagnosticId(long id, string geotabGUIDString) => new()
        {
            id = id,
            GeotabGUIDString = geotabGUIDString,
            GeotabId = $"a{id}",
            RecordLastChangedUtc = new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc).AddMinutes(id)
        };

        static Task<IEnumerable<DbDiagnosticId2>> ReturnDiagnosticIdsAsync(params DbDiagnosticId2[] diagnosticIds) =>
            Task.FromResult<IEnumerable<DbDiagnosticId2>>(diagnosticIds);

        // Not one of the failures that the transaction retry policy retries, so that each refresh fails at once.
        static Task<IEnumerable<DbDiagnosticId2>> FailQueryAsync() =>
            Task.FromException<IEnumerable<DbDiagnosticId2>>(new SimulatedFailureException("Simulated failure of a cache refresh query."));

        /// <summary>
        /// Creates a cache whose database queries return <paramref name="responses"/> in order, each of which returns
        /// rows, fails or waits. Its update interval never elapses, so that only InitializeAsync and forced updates query
        /// the database.
        /// </summary>
        static (GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext> Cache, Mock<IBaseRepository<DbDiagnosticId2>> Repository) CreateCache(
            params Func<Task<IEnumerable<DbDiagnosticId2>>>[] responses) => CreateCache(Mock.Of<IGeotabIdConverter>(), responses);

        /// <summary>
        /// Creates a cache as the overload without a converter does, which converts GeotabIds with
        /// <paramref name="geotabIdConverter"/>.
        /// </summary>
        static (GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext> Cache, Mock<IBaseRepository<DbDiagnosticId2>> Repository) CreateCache(
            IGeotabIdConverter geotabIdConverter, params Func<Task<IEnumerable<DbDiagnosticId2>>>[] responses)
        {
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(false);

            var remainingResponses = new Queue<Func<Task<IEnumerable<DbDiagnosticId2>>>>(responses);
            var repository = new Mock<IBaseRepository<DbDiagnosticId2>>();
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                    It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() => remainingResponses.Dequeue()());

            var cache = new GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext>(dateTimeHelper.Object,
                geotabIdConverter, Mock.Of<IDatabaseUnitOfWorkContext>(), repository.Object);
            return (cache, repository);
        }

        static void VerifyQueryCount(Mock<IBaseRepository<DbDiagnosticId2>> repository, int expectedCount) =>
            repository.Verify(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()), Times.Exactly(expectedCount));

        /// <summary>
        /// One failed refresh must not stop the next one. It used to leave a flag set that made every later refresh
        /// return without querying, so the cache stopped refreshing for the life of the process.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_AfterAFailedRefresh_TheNextRefreshRuns()
        {
            var (cache, repository) = CreateCache(() => ReturnDiagnosticIdsAsync(BuildDiagnosticId(1, "guid-1")), FailQueryAsync,
                () => ReturnDiagnosticIdsAsync(BuildDiagnosticId(2, "guid-2")));
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.UpdateAsync(true));
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "The refresh after a failed one",
                TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 3);
            Assert.Equal(2, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-2"));
        }

        /// <summary>
        /// If the first load fails, the cache must report that it is not initialized, so that its users initialize it
        /// again, and it must then load. The flag left set by the failure used to keep the cache reporting itself as
        /// initialized while every refresh returned without querying, so the cache stayed empty.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task InitializeAsync_AfterAFailedFirstLoad_TheCacheIsUninitializedAndThenLoads()
        {
            var (cache, repository) = CreateCache(FailQueryAsync,
                () => ReturnDiagnosticIdsAsync(BuildDiagnosticId(1, "guid-1"), BuildDiagnosticId(2, "guid-2")));

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.InitializeAsync(Databases.AdapterDatabase));
            Assert.False(cache.IsInitialized);
            await AsyncAssert.CompletesWithinAsync(() => cache.InitializeAsync(Databases.AdapterDatabase), CompletionTimeout,
                "The initialization after a failed first load", TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 2);
            Assert.True(cache.IsInitialized);
            Assert.Equal(1, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-1"));
            Assert.Equal(2, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-2"));
        }

        /// <summary>
        /// After a failed refresh, the cache must not report that a refresh is still in progress.
        /// </summary>
        [Fact]
        public async Task IsUpdating_AfterAFailedRefresh_IsFalse()
        {
            var (cache, repository) = CreateCache(() => ReturnDiagnosticIdsAsync(BuildDiagnosticId(1, "guid-1")), FailQueryAsync);
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.UpdateAsync(true));

            VerifyQueryCount(repository, 2);
            Assert.False(cache.IsUpdating);
        }

        /// <summary>
        /// A refresh can also fail after its query, while it applies the rows to the cache: here, because converting a
        /// row's GeotabId fails. The next refresh must still run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_AfterARefreshFailsWhileApplyingItsRows_TheNextRefreshRuns()
        {
            var geotabIdConverter = new Mock<IGeotabIdConverter>();
            geotabIdConverter
                .Setup(converter => converter.TryToGuid("a2"))
                .Throws(new SimulatedFailureException("Simulated failure of a GeotabId conversion."));
            var (cache, repository) = CreateCache(geotabIdConverter.Object, () => ReturnDiagnosticIdsAsync(BuildDiagnosticId(1, "guid-1")),
                () => ReturnDiagnosticIdsAsync(BuildDiagnosticId(2, "guid-2")), () => ReturnDiagnosticIdsAsync(BuildDiagnosticId(3, "guid-3")));
            await cache.InitializeAsync(Databases.AdapterDatabase);

            await Assert.ThrowsAsync<SimulatedFailureException>(() => cache.UpdateAsync(true));
            Assert.False(cache.IsUpdating);
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout,
                "The refresh after one that failed while applying its rows", TestContext.Current.CancellationToken);

            VerifyQueryCount(repository, 3);
            Assert.Equal(3, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-3"));
        }

        /// <summary>
        /// A refresh requested while another is in progress returns at once without querying the database, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task UpdateAsync_WhileARefreshIsInProgress_SkipsInsteadOfWaiting()
        {
            var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (cache, repository) = CreateCache(() => ReturnDiagnosticIdsAsync(BuildDiagnosticId(1, "guid-1")), async () =>
            {
                refreshStarted.SetResult();
                await refreshMayEnd.Task.WaitAsync(TestContext.Current.CancellationToken);
                return new[] { BuildDiagnosticId(2, "guid-2") };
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
            Assert.Equal(2, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-2"));
        }

        // A failure that the transaction retry policy retries, as it does every failure to open a connection during a
        // database outage. Its first wait between attempts is at least 2 seconds.
        const string OpenConnectionFailureMessage = "An exception occurred while attempting to get an open database connection.";

        // How long an update or read may take to end once the adapter stops. The stop ends the retry policy's wait at once;
        // the margin is for a busy machine, and is still shorter than that first wait.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Creates a cache given <paramref name="adapterStopTokens"/>, whose database queries return
        /// <paramref name="diagnosticIds"/>, or fail as during a database outage while <paramref name="outage"/> says so,
        /// completing <paramref name="outageQueryFailed"/> on each failure. Its update interval has elapsed while
        /// <paramref name="intervalElapsed"/> says so, so that a read updates it.
        /// </summary>
        static (GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext> Cache, Mock<IBaseRepository<DbDiagnosticId2>> Repository) CreateStoppableCache(
            IAdapterStopTokens adapterStopTokens, Func<bool> intervalElapsed, Func<bool> outage, TaskCompletionSource outageQueryFailed,
            Func<DbDiagnosticId2[]> diagnosticIds)
        {
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns(() => intervalElapsed());

            var repository = new Mock<IBaseRepository<DbDiagnosticId2>>();
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                    It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (outage())
                    {
                        outageQueryFailed.TrySetResult();
                        return Task.FromException<IEnumerable<DbDiagnosticId2>>(new Exception(OpenConnectionFailureMessage));
                    }
                    return ReturnDiagnosticIdsAsync(diagnosticIds());
                });

            var cache = new GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, IDatabaseUnitOfWorkContext>(dateTimeHelper.Object,
                Mock.Of<IGeotabIdConverter>(), Mock.Of<IDatabaseUnitOfWorkContext>(), repository.Object, adapterStopTokens);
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
        public async Task GetObjectIdByGeotabGUIDStringAsync_WhenTheAdapterStopsDuringARetryWait_EndsWithOperationCanceledException_AndALaterUpdateSucceeds()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var intervalElapsed = false;
            var outage = false;
            var outageQueryFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var diagnosticIds = new[] { BuildDiagnosticId(1, "guid-1") };
            var (cache, _) = CreateStoppableCache(adapterStopTokens, () => intervalElapsed, () => outage, outageQueryFailed, () => diagnosticIds);
            await cache.InitializeAsync(Databases.AdapterDatabase);
            var lastUpdated = cache.LastUpdated;

            intervalElapsed = true;
            outage = true;
            try
            {
                var read = cache.GetObjectIdByGeotabGUIDStringAsync("guid-1");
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
            diagnosticIds = new[] { BuildDiagnosticId(1, "guid-1"), BuildDiagnosticId(2, "guid-2") };
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "An update after the stop token is live again",
                TestContext.Current.CancellationToken);
            Assert.Equal(2, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-2"));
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
            var diagnosticIds = new[] { BuildDiagnosticId(1, "guid-1") };
            var (cache, repository) = CreateStoppableCache(adapterStopTokens, () => false, () => outage, outageQueryFailed, () => diagnosticIds);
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
            diagnosticIds = new[] { BuildDiagnosticId(1, "guid-1"), BuildDiagnosticId(2, "guid-2") };
            await AsyncAssert.CompletesWithinAsync(() => cache.UpdateAsync(true), CompletionTimeout, "An update after the stop token is live again",
                TestContext.Current.CancellationToken);
            Assert.Equal(2, await cache.GetObjectIdByGeotabGUIDStringAsync("guid-2"));
        }
    }
}
