using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs two iterations of <see cref="DiagnosticProcessor2"/> on stand-ins: how its wait between iterations ends early
    /// when data processors report unknown diagnostic IDs, and whether the first cache update forces the Diagnostic cache
    /// update. Two, because the service may initialize its cache again in its first iteration after a start rather than
    /// update it, and the tests must hold either way.
    /// </summary>
    public class DiagnosticProcessor2Tests
    {
        /// <summary>
        /// Builds a <see cref="DiagnosticProcessor2"/> with an initialized Diagnostic cache that changes nothing, over the
        /// given <paramref name="unknownDiagnosticIdTracker"/>. Its awaiter records each wait between iterations and stops the
        /// run at the second, so the run ends after two iterations; its state machine records any exception an iteration
        /// caught.
        /// </summary>
        static (DiagnosticProcessor2 Processor, CapturingAwaiter Awaiter, RecordingDiagnosticCacher Cacher, RecordingStateMachine StateMachine) BuildProcessor(
            UnknownDiagnosticIdTracker unknownDiagnosticIdTracker, CancellationTokenSource stoppingTokenSource)
        {
            var adapterConfiguration = new Mock<IAdapterConfiguration>();
            adapterConfiguration.Setup(configuration => configuration.EnableDiagnosticCache).Returns(true);
            adapterConfiguration.Setup(configuration => configuration.DiagnosticCacheUpdateIntervalMinutes).Returns(10);
            adapterConfiguration.Setup(configuration => configuration.DiagnosticCacheRefreshIntervalMinutes).Returns(1440);

            var dbDiagnosticId2ObjectCache = new Mock<IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext>>();
            dbDiagnosticId2ObjectCache.Setup(cache => cache.IsInitialized).Returns(true);
            var dbDiagnostic2ObjectCache = new Mock<IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnostic2, AdapterDatabaseUnitOfWorkContext>>();
            dbDiagnostic2ObjectCache.Setup(cache => cache.IsInitialized).Returns(true);

            // An iteration with nothing to persist goes on to commit its tracking update.
            var adapterContext = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            adapterContext.Setup(context => context.TimeoutSecondsForDatabaseTasks).Returns(30);
            adapterContext
                .Setup(context => context.CreateUnitOfWork(Databases.AdapterDatabase))
                .Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));

            var awaiter = new CapturingAwaiter(stoppingTokenSource);
            var cacher = new RecordingDiagnosticCacher();
            var stateMachine = new RecordingStateMachine();
            var processor = new DiagnosticProcessor2(adapterConfiguration.Object, new Mock<IAdapterEnvironment<DbOServiceTracking2>>().Object, awaiter,
                new Mock<IExceptionHelper>().Object, dbDiagnosticId2ObjectCache.Object, dbDiagnostic2ObjectCache.Object,
                new Mock<IGenericEntityPersister<DbStgDiagnostic2>>().Object, new Mock<IGeotabDiagnosticDbStgDiagnostic2ObjectMapper>().Object,
                new Mock<IMyGeotabAPIHelper>().Object, new Mock<IServiceTracker<DbOServiceTracking2>>().Object, stateMachine,
                unknownDiagnosticIdTracker, cacher, adapterContext.Object, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object,
                Mock.Of<IGcapWriterStatusReporter>(MockBehavior.Strict), Mock.Of<IAdapterStopTokens>());
            return (processor, awaiter, cacher, stateMachine);
        }

        /// <summary>
        /// Runs the processor's loop directly, so that the test controls its stopping token. The loop is
        /// <see cref="Microsoft.Extensions.Hosting.BackgroundService"/>'s protected ExecuteAsync method.
        /// </summary>
        static Task RunExecuteAsync(DiagnosticProcessor2 processor, CancellationToken stoppingToken) =>
            (Task)typeof(DiagnosticProcessor2)
                .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(processor, [stoppingToken])!;

        /// <summary>
        /// Records skipped for a diagnostic the adapter doesn't hold yet are not fetched again, so the wait between
        /// iterations must end early once data processors report unknown diagnostic IDs, letting the next iteration fetch
        /// the new diagnostics; but no sooner than a minute after the iteration, so that an ID that never resolves can't
        /// run iterations back to back. While no IDs are reported, the wait must run its full interval.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ExecuteAsync_PassesTheAwaiterAConditionThatEndsItsWaitOnceUnknownDiagnosticIdsAreReported_AfterAMinute()
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var unknownDiagnosticIdTracker = new UnknownDiagnosticIdTracker();
            var (processor, awaiter, _, stateMachine) = BuildProcessor(unknownDiagnosticIdTracker, stoppingTokenSource);

            await RunExecuteAsync(processor, stoppingTokenSource.Token);

            Assert.Empty(stateMachine.HandledExceptions);
            Assert.True(awaiter.WaitCalled, "The iteration did not reach the wait between iterations.");
            Assert.Equal(TimeSpan.FromMinutes(10), awaiter.DelayTimeSpan);
            Assert.Equal(TimeSpan.FromMinutes(1), awaiter.MinimumDelayBeforeEndingEarly);
            Assert.NotNull(awaiter.EndEarlyCondition);
            Assert.False(awaiter.EndEarlyCondition(), "The wait would end early with no unknown diagnostic IDs reported.");

            unknownDiagnosticIdTracker.RegisterUnknownDiagnosticIdStrings(["aUnknownDiagnostic1"]);

            Assert.True(awaiter.EndEarlyCondition(), "The wait would not end early once unknown diagnostic IDs are reported.");
        }

        /// <summary>
        /// With unknown diagnostic IDs reported, the service's first Diagnostic cache update must be forced, so that it fetches
        /// the new diagnostics even when no scheduled update is due, and the IDs must be consumed, or the wait after it would
        /// end early again a minute later, and every minute after; with none reported, it must not be forced.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ExecuteAsync_ForcesTheDiagnosticCacheUpdateOnlyWhenUnknownDiagnosticIdsWereReported(bool unknownDiagnosticIdsReported)
        {
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var unknownDiagnosticIdTracker = new UnknownDiagnosticIdTracker();
            if (unknownDiagnosticIdsReported)
            {
                unknownDiagnosticIdTracker.RegisterUnknownDiagnosticIdStrings(["aUnknownDiagnostic1"]);
            }
            var (processor, _, cacher, stateMachine) = BuildProcessor(unknownDiagnosticIdTracker, stoppingTokenSource);

            await RunExecuteAsync(processor, stoppingTokenSource.Token);

            Assert.Empty(stateMachine.HandledExceptions);
            Assert.NotEmpty(cacher.ForceUpdateArguments);
            Assert.Equal(unknownDiagnosticIdsReported, cacher.ForceUpdateArguments[0]);
            Assert.False(unknownDiagnosticIdTracker.HasUnknownDiagnosticIdStrings, "The iteration left the reported unknown diagnostic IDs unconsumed.");
        }

        /// <summary>
        /// An awaiter that never waits. It records the arguments of the latest wait between iterations, and reaching the
        /// second such wait stops the run.
        /// </summary>
        sealed class CapturingAwaiter : IBackgroundServiceAwaiter<DiagnosticProcessor2>
        {
            readonly CancellationTokenSource stoppingTokenSource;

            public CapturingAwaiter(CancellationTokenSource stoppingTokenSource)
            {
                this.stoppingTokenSource = stoppingTokenSource;
            }

            int waits;

            public bool WaitCalled { get; private set; }
            public TimeSpan DelayTimeSpan { get; private set; }
            public Func<bool> EndEarlyCondition { get; private set; }
            public TimeSpan MinimumDelayBeforeEndingEarly { get; private set; }
            public bool ServiceIsPausedForDatabaseMaintenance => false;
            public string ServiceName => nameof(DiagnosticProcessor2);

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default)
            {
                WaitCalled = true;
                DelayTimeSpan = delayTimeSpan;
                EndEarlyCondition = endEarlyCondition;
                MinimumDelayBeforeEndingEarly = minimumDelayBeforeEndingEarly;
                return ++waits >= 2 ? stoppingTokenSource.CancelAsync() : Task.CompletedTask;
            }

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
        /// An initialized Diagnostic cache whose updates change nothing. It records the forceUpdate argument of each update;
        /// initializing it again does nothing, as on the real cache.
        /// </summary>
        sealed class RecordingDiagnosticCacher : IGenericGeotabObjectCacher<Diagnostic>
        {
            readonly List<bool> forceUpdateArguments = [];

            public IReadOnlyList<bool> ForceUpdateArguments => forceUpdateArguments;
            public DateTime CacheIntervalDailyReferenceStartTimeUTC { get; set; }
            public int CacheRefreshIntervalMinutes { get; set; }
            public int CacheUpdateIntervalMinutes { get; set; }
            public int FeedResultsLimit { get; set; }
            public ConcurrentDictionary<Id, Diagnostic> GeotabObjectCache { get; } = new();
            public IEnumerable<Diagnostic> GeotabObjectsChangedInLastUpdate => [];
            public string Id => nameof(RecordingDiagnosticCacher);
            public bool IsInitialized => true;
            public bool IsUpdating => false;
            public CacheOperationType LastCacheOperationType { get; set; } = CacheOperationType.Update;
            public long? LastFeedVersion { get; set; }
            public DateTime LastPropagatedToDatabaseTimeUtc { get; set; }
            public DateTime LastRefreshedTimeUTC => default;
            public DateTime LastUpdatedTimeUTC => default;
            public bool UseGetFeed { get; set; } = true;
            public bool Any() => false;
            public CacheOperationType GetRequiredCacheOperationType() => CacheOperationType.None;

            public Task InitializeAsync(CancellationTokenSource cancellationTokenSource, DateTime cacheIntervalDailyReferenceStartTimeUTC, int cacheUpdateIntervalMinutes,
                int cacheRefreshIntervalMinutes, int feedResultsLimit = IGenericGeotabObjectCacher<Diagnostic>.DefaultFeedResultsLimit, bool useGetFeed = true) =>
                Task.CompletedTask;

            public bool IsExcludedFromCache(Id id) => false;

            public Task UpdateGeotabObjectCacheAsync(CancellationTokenSource cancellationTokenSource, bool forceUpdate = false)
            {
                forceUpdateArguments.Add(forceUpdate);
                return Task.CompletedTask;
            }

            public Task WaitIfUpdatingAsync() => Task.CompletedTask;
        }
    }
}
