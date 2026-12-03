using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DataEnhancement;
using MyGeotabAPIAdapter.Geospatial;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="FaultDataLocationService2"/> and <see cref="StatusDataLocationService2"/> in <see cref="OperationMode.Scheduled"/>
    /// mode, outside their daily window, sleep until the next daily start: up to about a day, during which they write nothing
    /// to the adapter database. The sleep comes after the maintenance wait at the top of the loop, so a service asleep when
    /// maintenance starts must count as paused there, or the maintenance service waits for it until its time limit and skips
    /// Level 2 (or fails the periodic partition run). In either mode, a batch with fewer records than the throttle threshold
    /// is followed by a wait of the service's execution interval (configurable up to a week), also after the maintenance
    /// wait and with the batch's writes committed: the same applies. The tests start each service through its own
    /// <see cref="BackgroundService.StartAsync"/> with the real <see cref="StateMachine2{T}"/>, the real
    /// <see cref="BackgroundServiceAwaiter{T}"/> and the real
    /// <see cref="DatabaseMaintenanceService2.PauseOtherServicesForDatabaseMaintenanceAsync"/>.
    /// </summary>
    public class LocationServiceMaintenancePauseTests
    {
        // Far longer than any test: the service never wakes from its sleep while the test runs, so no iteration runs (an
        // iteration's failure would reach the real state machine, which ends the process at a fatal one).
        static readonly TimeSpan TimeToNextDailyStart = TimeSpan.FromHours(6);
        // Far longer than the pause's time limit, and than any test: the service never leaves its throttle wait while the
        // test runs.
        const int ExecutionIntervalSeconds = 600;
        static readonly TimeSpan SleepStartTimeout = TimeSpan.FromSeconds(10);
        static readonly TimeSpan PauseTimeout = TimeSpan.FromSeconds(8);
        static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

        public static TheoryData<string> LocationServiceNames => new()
        {
            nameof(FaultDataLocationService2),
            nameof(StatusDataLocationService2),
        };

        /// <summary>
        /// Repro: a location service in Scheduled mode, asleep until its next daily start, when maintenance asks the services
        /// to pause. The real pause must see every service paused, rather than time out.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(LocationServiceNames))]
        public async Task MaintenancePause_WithTheServiceAsleepUntilItsNextScheduledStart_Completes(string serviceName)
        {
            var stateMachine = CreateStateMachine(serviceName);
            var (service, sleepStarted) = CreateService(serviceName, stateMachine, OperationMode.Scheduled);

            await service.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                // The service logs its scheduled pause just before it starts to sleep.
                await sleepStarted.WaitAsync(SleepStartTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(200, TestContext.Current.CancellationToken);

                var maintenance = CreateMaintenanceService(stateMachine, PauseTimeout);
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                Assert.True(allPaused, $"The maintenance pause timed out after {PauseTimeout.TotalSeconds:0} seconds waiting for: {notYetPaused}, asleep until its next scheduled start.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                // The stop ends the sleep; the token bounds the stop, should it not.
                using var stopTokenSource = new CancellationTokenSource(StopLimit);
                await service.StopAsync(stopTokenSource.Token);
            }
        }

        /// <summary>
        /// Repro: a location service waiting out its execution interval after a batch with fewer records than its throttle
        /// threshold (here, none), when maintenance asks the services to pause. The real pause must see every service paused,
        /// rather than time out. The iteration runs, so the service gets the real state machine behind a wrapper that records
        /// the exceptions handed to it instead of ending the process at a fatal one.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(LocationServiceNames))]
        public async Task MaintenancePause_WithTheServiceInItsThrottleInterval_Completes(string serviceName)
        {
            var stateMachine = new ExceptionRecordingStateMachine(CreateStateMachine(serviceName));
            var (service, throttleStarted) = CreateService(serviceName, stateMachine, OperationMode.Continuous);

            await service.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                // The service updates its tracking, the iteration's last write, just before its throttle wait: the pause is
                // requested only once the service is in that wait, not while it is still on its way through the loop's own
                // maintenance wait.
                await throttleStarted.WaitAsync(SleepStartTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(200, TestContext.Current.CancellationToken);

                var maintenance = CreateMaintenanceService(stateMachine, PauseTimeout);
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                Assert.True(allPaused, $"The maintenance pause timed out after {PauseTimeout.TotalSeconds:0} seconds waiting for: {notYetPaused}, in its throttle interval.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                using var stopTokenSource = new CancellationTokenSource(StopLimit);
                await service.StopAsync(stopTokenSource.Token);
            }

            Assert.DoesNotContain(stateMachine.HandledExceptions, handled => handled.LogLevel == NLogLogLevelName.Fatal);
        }

        /// <summary>
        /// The real state machine past initialisation, with the service set to pause for maintenance, as Program.cs's options
        /// set every service it lists that uses the adapter database. The service's StartAsync registers it.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine(string serviceName)
        {
            var serviceOptions = new List<ServiceOptions> { new() { ServiceName = serviceName, PauseForDatabaseMaintenance = true } };
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), serviceOptions);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            return stateMachine;
        }

        /// <summary>
        /// The service, enabled, with the real awaiter over a prerequisite checker whose waits end at once, and the task that
        /// completes when the service starts the wait under test. In <see cref="OperationMode.Scheduled"/> mode it is outside
        /// its daily window, and the task completes when it logs its scheduled pause. In <see cref="OperationMode.Continuous"/>
        /// mode its batches are always due and always empty, and the task completes when its first iteration updates its
        /// tracking, just before its throttle wait.
        /// </summary>
        static (BackgroundService Service, Task WaitStarted) CreateService(string serviceName, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, OperationMode operationMode)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.EnableFaultDataLocationService).Returns(true);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.EnableStatusDataLocationService).Returns(true);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.FaultDataLocationServiceOperationMode).Returns(operationMode);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.StatusDataLocationServiceOperationMode).Returns(operationMode);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.FaultDataLocationServiceExecutionIntervalSeconds).Returns(ExecutionIntervalSeconds);
            configuration.SetupGet(adapterConfiguration => adapterConfiguration.StatusDataLocationServiceExecutionIntervalSeconds).Returns(ExecutionIntervalSeconds);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.SetupGet(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(5, 3, 0, 0));
            environment.SetupGet(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns("maintenance-pause-test");
            var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            tracker.Setup(serviceTracker => serviceTracker.GetDbOServiceTrackingListAsync()).ReturnsAsync(new List<DbOServiceTracking2>());
            // An iteration's tracking update, not the start's (which passes the adapter's version and machine name).
            tracker.Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    It.IsAny<AdapterService>(), It.IsAny<DateTime?>(), It.IsAny<long?>()))
                .Callback(() => waitStarted.TrySetResult())
                .Returns(Task.CompletedTask);
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper.Setup(helper => helper.GetTimeSpanToNextDailyStartTimeUTC(It.IsAny<DateTime>(), It.IsAny<int>())).Returns(TimeToNextDailyStart);
            // The batch is always due; StatusDataLocationService2's progress update, which runs on its own, never is.
            dateTimeHelper.Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), DateTimeIntervalType.Seconds, It.IsAny<int>())).Returns(true);
            dateTimeHelper.Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), DateTimeIntervalType.Minutes, It.IsAny<int>())).Returns(false);
            var messageLogger = new Mock<IMessageLogger>();
            messageLogger.Setup(logger => logger.LogScheduledServicePause(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<DateTime>()))
                .Callback(() => waitStarted.TrySetResult());
            var context = ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object;
            var checker = Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>();

            switch (serviceName)
            {
                case nameof(FaultDataLocationService2):
                    var faultDataLocationService = new FaultDataLocationService2(configuration.Object, Mock.Of<IAdapterDatabaseObjectNames>(), environment.Object,
                        new BackgroundServiceAwaiter<FaultDataLocationService2>(checker, stateMachine), dateTimeHelper.Object, new ExceptionHelper(),
                        Mock.Of<IGenericEntityPersister<DbFaultDataLocation2>>(), Mock.Of<IGeospatialHelper>(), Mock.Of<ILocationInterpolator>(), messageLogger.Object,
                        tracker.Object, stateMachine, context, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(),
                        Mock.Of<IAdapterStopTokens>());
                    var faultDataBatchRepository = new Mock<IBaseRepository<DbFaultData2WithLagLeadLongLat>>();
                    faultDataBatchRepository
                        .Setup(repository => repository.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                        .ReturnsAsync(new List<DbFaultData2WithLagLeadLongLat>());
                    ApiServiceStopTests.SetField(faultDataLocationService, "dbFaultData2WithLagLeadLongLatRepo", faultDataBatchRepository.Object);
                    return (faultDataLocationService, waitStarted.Task);
                case nameof(StatusDataLocationService2):
                    var statusDataLocationService = new StatusDataLocationService2(configuration.Object, Mock.Of<IAdapterDatabaseObjectNames>(), environment.Object,
                        new BackgroundServiceAwaiter<StatusDataLocationService2>(checker, stateMachine), dateTimeHelper.Object, new ExceptionHelper(),
                        Mock.Of<IGenericEntityPersister<DbStatusDataLocation2>>(), Mock.Of<IGeospatialHelper>(), Mock.Of<ILocationInterpolator>(), messageLogger.Object,
                        tracker.Object, stateMachine, context, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(),
                        Mock.Of<IAdapterStopTokens>());
                    var statusDataBatchRepository = new Mock<IBaseRepository<DbStatusData2WithLagLeadLongLat>>();
                    statusDataBatchRepository
                        .Setup(repository => repository.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                        .ReturnsAsync(new List<DbStatusData2WithLagLeadLongLat>());
                    ApiServiceStopTests.SetField(statusDataLocationService, "dbStatusData2WithLagLeadLongLatRepo", statusDataBatchRepository.Object);
                    return (statusDataLocationService, waitStarted.Task);
                default:
                    throw new ArgumentOutOfRangeException(nameof(serviceName), serviceName, "Not a location service these tests cover.");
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
    }
}
