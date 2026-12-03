using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Microsoft.Extensions.Hosting;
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
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="GroupProcessor2"/> and <see cref="RuleProcessor2"/> in the database maintenance pause. Each writes to the
    /// adapter database every iteration (its service tracking row, and a merge of its staging table into Groups2 or Rules2
    /// when its cache changed), so the maintenance service must wait for it to pause before Level 2 or the periodic
    /// partition run starts: a Level 2 index rebuild, offline on both engines, otherwise runs while a merge holds locks on
    /// the same tables. Both used to register as services that don't take part in the pause, which was true only while
    /// GroupProcessor2 kept its cache in memory, so the maintenance service didn't wait for them. The tests start each
    /// service through its own <see cref="BackgroundService.StartAsync"/> with the real <see cref="StateMachine2{T}"/>,
    /// which the maintenance service asks which services it is still waiting for, and hold the service's loop at its top.
    /// Each case runs with the other service's cache switch on and off, so that a service reading the wrong switch fails.
    /// </summary>
    public class CacheProcessorMaintenancePauseTests
    {
        static readonly TimeSpan ArrivalTimeout = TimeSpan.FromSeconds(10);

        public static TheoryData<string, bool> CacheProcessorNames => new()
        {
            { nameof(GroupProcessor2), false },
            { nameof(GroupProcessor2), true },
            { nameof(RuleProcessor2), false },
            { nameof(RuleProcessor2), true },
        };

        /// <summary>
        /// While the service runs and has not paused, the maintenance service is waiting for it; once it pauses, no longer;
        /// and once it stops, the maintenance service doesn't wait for it again.
        /// </summary>
        [Theory]
        [MemberData(nameof(CacheProcessorNames))]
        public async Task WhenEnabledAndRunning_TheMaintenanceServiceWaitsForItToPause(string serviceName, bool otherCacheEnabled)
        {
            var stateMachine = CreateStateMachine(serviceName);
            var (service, awaiter) = CreateService(serviceName, cacheEnabled: true, otherCacheEnabled, stateMachine);

            await service.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                // The service's loop is running: it reached the top of its first iteration.
                await awaiter.WaitForArrivalAsync(TestContext.Current.CancellationToken).WaitAsync(ArrivalTimeout, TestContext.Current.CancellationToken);

                Assert.DoesNotContain(serviceName, Names(stateMachine.GetServicesNotYetRegistered()));
                Assert.Contains(serviceName, Names(stateMachine.GetServicesNotYetPausedForDbMaintenance()));

                // As the service's awaiter does when the service reaches the maintenance wait at the top of its loop.
                stateMachine.UpdateServicePauseStatus(serviceName, true);
                Assert.DoesNotContain(serviceName, Names(stateMachine.GetServicesNotYetPausedForDbMaintenance()));
                stateMachine.UpdateServicePauseStatus(serviceName, false);
            }
            finally
            {
                await service.StopAsync(TestContext.Current.CancellationToken);
            }

            Assert.DoesNotContain(serviceName, Names(stateMachine.GetServicesNotYetPausedForDbMaintenance()));
        }

        /// <summary>
        /// A service whose cache is switched off registers and never runs: the maintenance service must not wait for it,
        /// or it would wait until its time limit every run.
        /// </summary>
        [Theory]
        [MemberData(nameof(CacheProcessorNames))]
        public async Task WhenDisabled_TheMaintenanceServiceDoesNotWaitForIt(string serviceName, bool otherCacheEnabled)
        {
            var stateMachine = CreateStateMachine(serviceName);
            var (service, _) = CreateService(serviceName, cacheEnabled: false, otherCacheEnabled, stateMachine);

            await service.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                // Checked before the stop, which always registers the service as not taking part and would hide what its
                // start registered.
                Assert.DoesNotContain(serviceName, Names(stateMachine.GetServicesNotYetRegistered()));
                Assert.DoesNotContain(serviceName, Names(stateMachine.GetServicesNotYetPausedForDbMaintenance()));
            }
            finally
            {
                await service.StopAsync(TestContext.Current.CancellationToken);
            }
        }

        static IEnumerable<string> Names(string serviceList) => serviceList.Split(", ", StringSplitOptions.RemoveEmptyEntries);

        /// <summary>
        /// The real state machine, with the service set to pause for maintenance, as Program.cs's options set every service
        /// it lists that uses the adapter database.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine(string serviceName)
        {
            var serviceOptions = new List<ServiceOptions> { new() { ServiceName = serviceName, PauseForDatabaseMaintenance = true } };
            return new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), serviceOptions);
        }

        static (BackgroundService Service, IHeldAwaiter Awaiter) CreateService(string serviceName, bool cacheEnabled, bool otherCacheEnabled, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.EnableGroupCache).Returns(serviceName == nameof(GroupProcessor2) ? cacheEnabled : otherCacheEnabled);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.EnableRuleCache).Returns(serviceName == nameof(RuleProcessor2) ? cacheEnabled : otherCacheEnabled);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.SetupGet(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(5, 3, 0, 0));
            environment.SetupGet(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns("maintenance-pause-test");
            var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            tracker.Setup(serviceTracker => serviceTracker.GetDbOServiceTrackingListAsync()).ReturnsAsync(new List<DbOServiceTracking2>());
            var context = ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object;
            var stopTokens = Mock.Of<IAdapterStopTokens>();

            switch (serviceName)
            {
                case nameof(GroupProcessor2):
                    var groupAwaiter = new HeldAwaiter<GroupProcessor2>();
                    var groupProcessor = new GroupProcessor2(configuration.Object, environment.Object, groupAwaiter, new ExceptionHelper(),
                        Mock.Of<IGenericGenericDbObjectCache<DbGroup2, AdapterGenericDbObjectCache<DbGroup2>>>(), Mock.Of<IGenericEntityPersister<DbStgGroup2>>(),
                        Mock.Of<IGeotabGroupDbStgGroup2ObjectMapper>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, stateMachine, new StagedObjectCacher<Group>(), context,
                        new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(), stopTokens);
                    return (groupProcessor, groupAwaiter);
                case nameof(RuleProcessor2):
                    var ruleAwaiter = new HeldAwaiter<RuleProcessor2>();
                    var ruleProcessor = new RuleProcessor2(configuration.Object, environment.Object, ruleAwaiter, new ExceptionHelper(),
                        Mock.Of<IGenericGenericDbObjectCache<DbRule2, AdapterGenericDbObjectCache<DbRule2>>>(), Mock.Of<IGenericEntityPersister<DbStgRule2>>(),
                        Mock.Of<IGeotabRuleDbStgRule2ObjectMapper>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, stateMachine, new StagedObjectCacher<Rule>(), context,
                        new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(), stopTokens);
                    return (ruleProcessor, ruleAwaiter);
                default:
                    throw new ArgumentOutOfRangeException(nameof(serviceName), serviceName, "Not a cache processor these tests cover.");
            }
        }

        interface IHeldAwaiter
        {
            Task WaitForArrivalAsync(CancellationToken cancellationToken);
        }

        /// <summary>
        /// An awaiter that holds the service at the top of its loop until the service stops, so that no iteration runs (an
        /// iteration's failure would reach the real state machine, which ends the process at a fatal one), and signals when
        /// the loop gets there.
        /// </summary>
        sealed class HeldAwaiter<T> : IBackgroundServiceAwaiter<T>, IHeldAwaiter where T : BackgroundService
        {
            readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool ServiceIsPausedForDatabaseMaintenance => false;
            public string ServiceName => typeof(T).Name;

            public Task WaitForArrivalAsync(CancellationToken cancellationToken) => arrived.Task.WaitAsync(cancellationToken);

            public async Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken)
            {
                arrived.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            public Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default) => Task.CompletedTask;
            public Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken) => Task.FromResult(false);
            // A real delay: the callers rely on its length.
            public Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
            public Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken) => startWait();
            // Runs the call and nothing else: no pause, no hold.
            public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false) { await call(); return false; }
            public Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false) => call();
            public Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
