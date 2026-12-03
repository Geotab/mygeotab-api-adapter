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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A service waiting for a prerequisite service, in <see cref="BackgroundServiceAwaiter{T}.WaitForPrerequisiteServicesIfNeededAsync"/>
    /// at the top of its loop or in <see cref="BackgroundServiceAwaiter{T}.WaitForPrerequisiteServiceToProcessEntitiesAsync"/>
    /// after a foreign key violation, writes nothing to the adapter database, so it counts as paused while database
    /// maintenance is in progress. Before, it reached the maintenance wait only once its prerequisites were running, so a
    /// prerequisite switched off, never run, or itself paused for maintenance held Level 2 until it was skipped and the
    /// periodic partition run until it failed. A service whose prerequisite check ends within the awaiter's first check
    /// interval is not marked by the prerequisite wait: it pauses at the maintenance wait, as before. The tests use the real
    /// <see cref="StateMachine2{T}"/>, which the maintenance service asks which services it is still waiting for.
    /// <see cref="DVIRLogManipulator2"/> stands for any service on the state machine's list (in the adapter, Program.cs's):
    /// maintenance waits only for a listed service, or one that has paused once.
    /// </summary>
    public class BackgroundServiceAwaiterPrerequisiteWaitPauseTests
    {
        const string ServiceName = nameof(DVIRLogManipulator2);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop ends every wait at once, including the hold's 5-second delay.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        static readonly List<AdapterService> Prerequisites = new() { AdapterService.DatabaseMaintenanceService2, AdapterService.DVIRLogProcessor2 };

        /// <summary>
        /// A state machine past initialisation with the service on its list and registered as taking part in maintenance
        /// pauses, as a listed service's StartAsync registers it when enabled. A second listed service that never registers is
        /// not waited for, as in the adapter.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine()
        {
            var options = new List<ServiceOptions>
            {
                new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true },
                new() { ServiceName = nameof(DVIRLogProcessor2), PauseForDatabaseMaintenance = true },
            };
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        /// <summary>
        /// The real prerequisite checker over a service tracker that reports DVIRLogProcessor2 not running (the DVIRLog feed
        /// switched off) and never processing anything.
        /// </summary>
        static PrerequisiteServiceChecker<DbOServiceTracking2> CreateCheckerWithPrerequisiteNeverRunning()
        {
            var orchestratorTracker = new Mock<IOrchestratorServiceTracker>();
            orchestratorTracker.SetupGet(tracker => tracker.OrchestratorServiceInitialized).Returns(true);
            var serviceTracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            serviceTracker.Setup(tracker => tracker.CheckOperationOfPrerequisiteServicesAsync(It.IsAny<List<AdapterService>>(), It.IsAny<bool>()))
                .ReturnsAsync(() => new PrerequisiteServiceOperationCheckResult(false, null, new List<AdapterService> { AdapterService.DVIRLogProcessor2 }, null));
            serviceTracker.Setup(tracker => tracker.ServiceHasProcessedDataSinceAsync(It.IsAny<AdapterService>(), It.IsAny<DateTime>()))
                .ReturnsAsync(false);
            return new PrerequisiteServiceChecker<DbOServiceTracking2>(Mock.Of<IMessageLogger>(), orchestratorTracker.Object, serviceTracker.Object);
        }

        static bool IsMarkedPaused(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;

        static bool IsWaitedFor(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", ", StringSplitOptions.RemoveEmptyEntries).Contains(ServiceName);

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

        /// <summary>
        /// A token source for a wait, linked to the test's own token so that a timed-out test ends its wait too.
        /// </summary>
        static CancellationTokenSource CreateWaitTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each wait is the test's own, started by it.
        /// <summary>
        /// Stops the wait and observes its end, which is a cancellation from the real checker.
        /// </summary>
        static async Task StopAsync(CancellationTokenSource waitTokenSource, Task wait)
        {
            await waitTokenSource.CancelAsync();
            try
            {
                await wait;
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// Asserts that the wait ends, without an exception, within <see cref="MarkTimeout"/>.
        /// </summary>
        static Task AssertEndsAsync(Task wait, string description) =>
            AsyncAssert.CompletesWithinAsync(() => wait, MarkTimeout, description, TestContext.Current.CancellationToken);
#pragma warning restore VSTHRD003

        /// <summary>
        /// Repro, the start-up case: a service whose prerequisite is switched off stays at the top of its loop for ever. Once
        /// maintenance starts, it must count as paused, so that the maintenance service no longer waits for it.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhileWaitingForPrerequisiteServices_MaintenanceStarts_TheServiceCountsAsPaused()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(CreateCheckerWithPrerequisiteNeverRunning(), stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForPrerequisiteServicesIfNeededAsync(Prerequisites, waitTokenSource.Token);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var paused = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && !IsWaitedFor(stateMachine), MarkTimeout);

            Assert.False(wait.IsCompleted, "The prerequisite wait ended although the prerequisite never ran.");
            await StopAsync(waitTokenSource, wait);
            Assert.True(paused, $"Maintenance was still waiting for {ServiceName} after {MarkTimeout.TotalSeconds} seconds in its prerequisite wait.");
        }

        /// <summary>
        /// Repro, the mid-iteration case: a service whose batch hit a foreign key violation waits for the prerequisite to
        /// process entities, after rolling the batch back. When the prerequisite is itself paused for maintenance it never
        /// does, so the service must count as paused.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhileWaitingForAPrerequisiteToProcessEntities_MaintenanceStarts_TheServiceCountsAsPaused()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(CreateCheckerWithPrerequisiteNeverRunning(), stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService.DVIRLogProcessor2, waitTokenSource.Token);
            await Task.Delay(200, TestContext.Current.CancellationToken);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var paused = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && !IsWaitedFor(stateMachine), MarkTimeout);

            Assert.False(wait.IsCompleted, "The wait ended although the prerequisite processed nothing.");
            await StopAsync(waitTokenSource, wait);
            Assert.True(paused, $"Maintenance was still waiting for {ServiceName} after {MarkTimeout.TotalSeconds} seconds in its foreign key wait.");
        }

        /// <summary>
        /// Repro, end to end: the real <see cref="DatabaseMaintenanceService2.PauseOtherServicesForDatabaseMaintenanceAsync"/>
        /// must see every service paused, rather than time out and skip Level 2, while a listed service sits in its
        /// prerequisite wait (as StatusDataProcessor2 does with EnableDiagnosticCache false), or in its foreign key wait while
        /// the prerequisite processes nothing.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(BothWaits))]
        public async Task Level2Pause_WithAServiceStuckInItsPrerequisiteWait_Completes(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(CreateCheckerWithPrerequisiteNeverRunning(), stateMachine);
            using var loopTokenSource = CreateWaitTokenSource();
            // A service's loop: its top (as DVIRLogManipulator2's PrepareForExecutionAsync), or its foreign key wait then its top.
            var loop = Task.Run(async () =>
            {
                while (!loopTokenSource.Token.IsCancellationRequested)
                {
                    if (atLoopTop == false)
                    {
                        await awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService.DVIRLogProcessor2, loopTokenSource.Token);
                    }
                    await awaiter.WaitForPrerequisiteServicesIfNeededAsync(Prerequisites, loopTokenSource.Token);
                    await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(loopTokenSource.Token);
                    await Task.Delay(50, loopTokenSource.Token);
                }
            }, TestContext.Current.CancellationToken);
            await Task.Delay(200, TestContext.Current.CancellationToken);

            var maintenance = CreateMaintenanceService(stateMachine, TimeSpan.FromSeconds(8));
            using var methodTokenSource = new CancellationTokenSource();
            var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
            var notYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await StopAsync(loopTokenSource, loop);
            Assert.True(allPaused, $"Level 2's pause timed out waiting for: {notYetPaused}.");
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
        /// A prerequisite checker whose waits end when the test says so: <see cref="Release"/> ends them as the prerequisite
        /// coming up would, <see cref="Fail"/> with the exception the checker would throw (e.g. the adapter database down),
        /// and the caller's token with a cancellation, as the real checker's delays do.
        /// </summary>
        sealed class ControlledPrerequisiteChecker : IPrerequisiteServiceChecker<DbOServiceTracking2>
        {
            readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Release() => completion.TrySetResult();

            public void Fail(Exception exception) => completion.TrySetException(exception);

            /// <summary>
            /// When set, the waits ignore the caller's token, as the real checker does while a database read it awaits is still
            /// running (the read keeps its own token).
            /// </summary>
            public bool IgnoresCancellation { get; init; }

            Task WaitAsync(CancellationToken cancellationToken) => IgnoresCancellation ? completion.Task : completion.Task.WaitAsync(cancellationToken);

            public Task WaitForPrerequisiteServicesIfNeededAsync(string dependentServiceClassName, List<AdapterService> prerequisiteServices, CancellationToken cancellationToken, bool includeCheckForWhetherServicesHaveProcessedAnyData = false) =>
                WaitAsync(cancellationToken);

            public Task WaitForPrerequisiteServiceToProcessEntitiesAsync(string dependentServiceClassName, AdapterService prerequisiteService, CancellationToken cancellationToken) =>
                WaitAsync(cancellationToken);
        }

        /// <summary>
        /// Both prerequisite waits, so that each behaviour below holds for each of them.
        /// </summary>
        public static TheoryData<bool> BothWaits => new() { true, false };

        static Task StartWaitAsync(BackgroundServiceAwaiter<DVIRLogManipulator2> awaiter, bool atLoopTop, CancellationToken token) =>
            atLoopTop
                ? awaiter.WaitForPrerequisiteServicesIfNeededAsync(Prerequisites, token)
                : awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService.DVIRLogProcessor2, token);

        /// <summary>
        /// No maintenance, no mark: a service that waits for its prerequisites while no maintenance is in progress is never
        /// marked paused, and its wait ends when the prerequisite comes up.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task WithoutMaintenance_TheServiceIsNeverMarkedPaused(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            var markedWhileWaiting = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), TimeSpan.FromSeconds(2.5));
            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait");

            Assert.False(markedWhileWaiting, "The service was marked paused with no maintenance in progress.");
            Assert.False(IsMarkedPaused(stateMachine));
            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
        }

        /// <summary>
        /// When maintenance ends while the service is still waiting, the mark is cleared and the wait goes on; the wait ends
        /// when the prerequisite comes up.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task MaintenanceEndsWhileWaiting_TheMarkIsClearedAndTheWaitGoesOn(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused.");

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine) && !awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
            Assert.False(wait.IsCompleted, "The wait ended when maintenance ended, before the prerequisite came up.");

            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait");
            Assert.False(IsMarkedPaused(stateMachine));
        }

        /// <summary>
        /// Once maintenance has counted the service as paused, the service must not go back to work before maintenance ends:
        /// when the prerequisite comes up mid-maintenance, the wait holds the service, still marked paused, until maintenance
        /// ends. (Every caller reaches the maintenance wait before its next write anyway; the hold doesn't rely on it.)
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task PrerequisiteComesUpDuringMaintenance_TheServiceStaysPausedUntilMaintenanceEnds(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

            checker.Release();
            await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");
            Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await AssertEndsAsync(wait, "The prerequisite wait after maintenance");
            Assert.False(IsMarkedPaused(stateMachine));
            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
        }

        /// <summary>
        /// A new maintenance request resets every service's mark (StateMachine2.SetStateReason). A service still in its
        /// prerequisite wait must count as paused again, rather than hold the new run.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task AMarkResetWhileWaiting_IsRestored(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var wait = StartWaitAsync(awaiter, atLoopTop, waitTokenSource.Token);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

            // As SetStateReason does for every service when a new maintenance run asks the services to pause.
            stateMachine.UpdateServicePauseStatus(ServiceName, false);
            var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await StopAsync(waitTokenSource, wait);
            Assert.True(restored, "The service's mark was not restored after a reset.");
        }

        /// <summary>
        /// A stop while the service is paused in its prerequisite wait ends the wait with a cancellation, as before, and
        /// clears the mark.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task AStopWhilePaused_EndsTheWaitAndClearsTheMark(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();

            var wait = StartWaitAsync(awaiter, atLoopTop, waitTokenSource.Token);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

            await waitTokenSource.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
            Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
        }

        /// <summary>
        /// A stop while the service is held paused after its prerequisite came up mid-maintenance ends the wait with a
        /// cancellation and clears the mark.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task AStopWhileHeldAfterThePrerequisiteCameUp_EndsTheWaitAndClearsTheMark(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();

            var wait = StartWaitAsync(awaiter, atLoopTop, waitTokenSource.Token);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            checker.Release();
            await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");

            await waitTokenSource.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
            Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
        }

        /// <summary>
        /// An exception from the prerequisite check reaches the caller unchanged, as before, and the mark is cleared.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task ACheckFailureWhilePaused_ReachesTheCallerAndClearsTheMark(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

            var failure = new SimulatedFailureException("The prerequisite check failed.");
            checker.Fail(failure);
            var thrown = await Assert.ThrowsAsync<SimulatedFailureException>(() => wait.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken));
            Assert.Same(failure, thrown);
            Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait failed.");
            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
        }

        /// <summary>
        /// The checks for maintenance add no delay: with no maintenance in progress, the wait returns as soon as the
        /// prerequisite check does, not at the next check. The check interval is long, and the prerequisite comes up early in
        /// it, so returning at the next check would take seconds.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task TheWaitReturnsAsSoonAsThePrerequisiteCheckDoes(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine) { PausableWaitMaintenanceCheckInterval = TimeSpan.FromSeconds(5) };

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait");
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait returned {stopwatch.Elapsed.TotalMilliseconds:0} ms after the prerequisite check did.");
        }

        /// <summary>
        /// A new maintenance request while the service is held paused after its prerequisite came up (back-to-back runs)
        /// resets its mark; the service, still held, must count as paused again.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task AMarkResetWhileHeld_IsRestored(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            checker.Release();
            await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");

            // As SetStateReason does for every service when a new maintenance run asks the services to pause.
            stateMachine.UpdateServicePauseStatus(ServiceName, false);
            var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await AssertEndsAsync(wait, "The prerequisite wait after maintenance");
            Assert.True(restored, "The service's mark was not restored after a reset while it was held.");
        }

        /// <summary>
        /// A service that registers without being on the state machine's list (Program.cs's list in the adapter) has no pause
        /// status until it first pauses. Waiting for its prerequisites through two maintenance runs, it counts as paused in
        /// each, and between them it doesn't.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AServiceNotOnTheList_CountsAsPausedInEachRunWhileItWaits()
        {
            var options = new List<ServiceOptions> { new() { ServiceName = nameof(DVIRLogProcessor2), PauseForDatabaseMaintenance = true } };
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(CreateCheckerWithPrerequisiteNeverRunning(), stateMachine);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var wait = awaiter.WaitForPrerequisiteServicesIfNeededAsync(Prerequisites, waitTokenSource.Token);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var pausedInFirstRun = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            var clearedBetweenRuns = await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var pausedInSecondRun = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && !IsWaitedFor(stateMachine), MarkTimeout);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await StopAsync(waitTokenSource, wait);
            Assert.True(pausedInFirstRun, "The service was not marked paused in the first run.");
            Assert.True(clearedBetweenRuns, "The service stayed marked paused after the first run ended.");
            Assert.True(pausedInSecondRun, "The service was not counted as paused in the second run.");
        }

        /// <summary>
        /// A service whose prerequisites are running, and whose prerequisite check reads the adapter database (it goes
        /// asynchronous for a moment) while maintenance is in progress, is not marked by the prerequisite wait and isn't held
        /// there: it returns as soon as the check does, to pause at the maintenance wait as usual and log the usual line.
        /// A service at the top of its loop takes this path whenever its prerequisite check reads the database.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task DuringMaintenance_AQuickPrerequisiteCheck_IsNeitherMarkedNorHeld(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var orchestratorTracker = new Mock<IOrchestratorServiceTracker>();
            orchestratorTracker.SetupGet(tracker => tracker.OrchestratorServiceInitialized).Returns(true);
            var serviceTracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            serviceTracker.Setup(tracker => tracker.CheckOperationOfPrerequisiteServicesAsync(It.IsAny<List<AdapterService>>(), It.IsAny<bool>()))
                .Returns(async () => { await Task.Delay(100); return new PrerequisiteServiceOperationCheckResult(true, null, null, null); });
            serviceTracker.Setup(tracker => tracker.ServiceHasProcessedDataSinceAsync(It.IsAny<AdapterService>(), It.IsAny<DateTime>()))
                .Returns(async () => { await Task.Delay(100); return true; });
            var checker = new PrerequisiteServiceChecker<DbOServiceTracking2>(Mock.Of<IMessageLogger>(), orchestratorTracker.Object, serviceTracker.Object);
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            var markedAtAnyPoint = false;
            using var watchTokenSource = CreateWaitTokenSource();
            var watch = Task.Run(async () =>
            {
                while (!watchTokenSource.Token.IsCancellationRequested)
                {
                    markedAtAnyPoint |= IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                    await Task.Delay(10);
                }
            }, TestContext.Current.CancellationToken);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            await AssertEndsAsync(wait, "The prerequisite wait during maintenance");
            stopwatch.Stop();
            await StopAsync(watchTokenSource, watch);

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            Assert.False(markedAtAnyPoint, "A service whose prerequisites are running was marked paused by its prerequisite wait.");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait took {stopwatch.Elapsed.TotalMilliseconds:0} ms during maintenance: it held the service.");
        }

        /// <summary>
        /// A wait that has already ended when maintenance is in progress returns at once, unmarked: the service is held only
        /// once it has counted as paused.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task DuringMaintenance_AWaitThatHasAlreadyEnded_ReturnsAtOnceUnmarked(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var checker = new ControlledPrerequisiteChecker();
            checker.Release();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            await AssertEndsAsync(StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken), "The prerequisite wait during maintenance");
            stopwatch.Stop();

            Assert.False(IsMarkedPaused(stateMachine), "The service was left marked paused.");
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait took {stopwatch.Elapsed.TotalMilliseconds:0} ms: it held a service that never counted as paused.");
        }

        /// <summary>
        /// Only maintenance marks the service: with the adapter database unavailable (another reason for the state machine's
        /// Waiting state), a service in its prerequisite wait is never marked paused, and returns as soon as the wait ends.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task WhileTheDatabaseIsUnavailable_TheServiceIsNotMarkedPaused(bool atLoopTop)
        {
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseNotAvailable, true);

            var wait = StartWaitAsync(awaiter, atLoopTop, TestContext.Current.CancellationToken);
            var marked = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance, TimeSpan.FromSeconds(2.5));
            checker.Release();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await AssertEndsAsync(wait, "The prerequisite wait");
            stopwatch.Stop();

            stateMachine.SetStateReason(StateReason.AdapterDatabaseNotAvailable, false);
            Assert.False(marked, "The service was marked paused for maintenance while the database was unavailable.");
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait took {stopwatch.Elapsed.TotalMilliseconds:0} ms after the prerequisite came up.");
        }

        /// <summary>
        /// A stop while the prerequisite check is still in a database read that keeps its own token: the awaiter waits for the
        /// check to end without spinning (it checks for maintenance only a few times), and the wait then ends.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(BothWaits))]
        public async Task AStopWhileTheCheckIgnoresIt_DoesNotSpin(bool atLoopTop)
        {
            var stateMachine = new CountingStateMachine(CreateStateMachine());
            var checker = new ControlledPrerequisiteChecker { IgnoresCancellation = true };
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var wait = StartWaitAsync(awaiter, atLoopTop, waitTokenSource.Token);
            await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
            // Not awaited: an awaiter that spins does so inside the cancellation callback, which would never return.
            var readsAtStop = stateMachine.CurrentStateReads;
            _ = Task.Run(waitTokenSource.Cancel, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            var readsWhileTheCheckRan = stateMachine.CurrentStateReads - readsAtStop;
            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait after the check ended");

            Assert.True(readsWhileTheCheckRan <= 5, $"The awaiter checked the state {readsWhileTheCheckRan} times in the second after the stop: it spun.");
        }

        /// <summary>
        /// The real state machine, counting how often its state is read.
        /// </summary>
        sealed class CountingStateMachine(IStateMachine2<DbMyGeotabVersionInfo2> inner) : IStateMachine2<DbMyGeotabVersionInfo2>
        {
            int currentStateReads;

            public int CurrentStateReads => Volatile.Read(ref currentStateReads);

            public State CurrentState
            {
                get
                {
                    Interlocked.Increment(ref currentStateReads);
                    return inner.CurrentState;
                }
            }

            public string Id => inner.Id;
            public IReadOnlyCollection<StateReason> GetActiveStateReasons() => inner.GetActiveStateReasons();
            public string GetServicesNotYetPausedForDbMaintenance() => inner.GetServicesNotYetPausedForDbMaintenance();
            public string GetServicesNotYetRegistered() => inner.GetServicesNotYetRegistered();
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => inner.GetServicePauseStatuses();
            public void HandleException(Exception exception, NLogLogLevelName logLevel) => inner.HandleException(exception, logLevel);
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => inner.IsAdapterDatabaseAccessibleAsync(context);
            public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => inner.IsMyGeotabAccessibleAsync(cancellationToken);
            public bool IsStateReasonActive(StateReason stateReason) => inner.IsStateReasonActive(stateReason);
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) => inner.RegisterService(serviceName, participateInDatabaseMaintenancePauses);
            public void SetStateReason(StateReason stateReason, bool isActive) => inner.SetStateReason(stateReason, isActive);
            public void UpdateServicePauseStatus(string serviceName, bool isPaused) => inner.UpdateServicePauseStatus(serviceName, isPaused);
        }

        /// <summary>
        /// Captures what the awaiter logs about this test's service. Every awaiter logs through the same class logger, so the
        /// lines are filtered by the service's name; the tests in this class run one at a time.
        /// </summary>
        static LogLineCapture CaptureAwaiterLog() => new(typeof(BackgroundServiceAwaiter<>));

        static int Count(LogLineCapture capture, string levelAndMessage) =>
            capture.Lines.Count(line => line == levelAndMessage);

        const string PausingLine = "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits for prerequisite services.";
        const string StillWaitingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance. It is still waiting for prerequisite services.";
        const string ResumingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance.";
        const string CancellationLine = "WARN|******** CANCELLATION REQUESTED while " + ServiceName + " is paused for database maintenance after or during its wait for prerequisite services.";
        const string FailureLine = "WARN|******** " + ServiceName + " no longer counts as paused for database maintenance: its wait for prerequisite services failed.";

        /// <summary>
        /// Maintenance starts and ends while the service waits, then its prerequisite comes up: one PAUSING line, one line
        /// saying it resumed but still waits, and nothing more, however long the wait goes on after maintenance.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_MaintenanceStartsAndEndsWhileWaiting_OnePausingAndOneStillWaitingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, true, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");
            await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait");

            Assert.Equal(1, Count(capture, PausingLine));
            Assert.Equal(1, Count(capture, StillWaitingLine));
            Assert.Equal(0, Count(capture, ResumingLine));
            Assert.Equal(0, Count(capture, CancellationLine) + Count(capture, FailureLine));
        }

        /// <summary>
        /// The prerequisite comes up during maintenance and the service is held until maintenance ends: one PAUSING line and
        /// one RESUMING line.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_HeldUntilMaintenanceEnds_OnePausingAndOneResumingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, true, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            checker.Release();
            await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            await AssertEndsAsync(wait, "The prerequisite wait after maintenance");

            Assert.Equal(1, Count(capture, PausingLine));
            Assert.Equal(1, Count(capture, ResumingLine));
            Assert.Equal(0, Count(capture, StillWaitingLine));
            Assert.Equal(0, Count(capture, CancellationLine) + Count(capture, FailureLine));
        }

        /// <summary>
        /// A stop while the service is held: a cancellation warning, and no RESUMING line, since maintenance is still running.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_AStopWhileHeld_LogsTheCancellationWarningNotResuming()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();

            var wait = StartWaitAsync(awaiter, true, waitTokenSource.Token);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            checker.Release();
            await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
            await waitTokenSource.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

            Assert.Equal(1, Count(capture, PausingLine));
            Assert.Equal(1, Count(capture, CancellationLine));
            Assert.Equal(0, Count(capture, ResumingLine) + Count(capture, StillWaitingLine) + Count(capture, FailureLine));
        }

        /// <summary>
        /// A failure of the prerequisite check while the service counts as paused: a warning that it no longer counts as
        /// paused, and no RESUMING line.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_ACheckFailureWhilePaused_LogsTheFailureWarningNotResuming()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, true, TestContext.Current.CancellationToken);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
            checker.Fail(new SimulatedFailureException("The prerequisite check failed."));
            await Assert.ThrowsAsync<SimulatedFailureException>(() => wait.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken));
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

            Assert.Equal(1, Count(capture, PausingLine));
            Assert.Equal(1, Count(capture, FailureLine));
            Assert.Equal(0, Count(capture, ResumingLine) + Count(capture, StillWaitingLine) + Count(capture, CancellationLine));
        }

        /// <summary>
        /// A wait with no maintenance logs nothing.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_WithoutMaintenance_NothingIsLogged()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var checker = new ControlledPrerequisiteChecker();
            var awaiter = new BackgroundServiceAwaiter<DVIRLogManipulator2>(checker, stateMachine);

            var wait = StartWaitAsync(awaiter, true, TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
            checker.Release();
            await AssertEndsAsync(wait, "The prerequisite wait");

            Assert.DoesNotContain(capture.Lines, line => line.Contains(ServiceName, StringComparison.Ordinal));
        }
    }
}
