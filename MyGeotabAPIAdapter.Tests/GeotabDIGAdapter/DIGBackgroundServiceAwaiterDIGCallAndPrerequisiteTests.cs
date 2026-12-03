using GeotabDIGAdapter;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DIGPrerequisiteServiceChecker = GeotabDIGAdapter.IPrerequisiteServiceChecker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each call and wait is the test's own, started and completed by it.
    /// <summary>
    /// The Geotab DIG Adapter's other waits that count as paused for database maintenance, on the same core as a call to
    /// MyAdmin (see <see cref="DIGBackgroundServiceAwaiterMyAdminCallTests"/>): a call to the DIG API, in
    /// <see cref="global::GeotabDIGAdapter.BackgroundServiceAwaiter{T}.WaitForDIGCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/>,
    /// whose first check for maintenance comes later, so that a healthy call is never held; and the two waits for
    /// prerequisite services. Neither may write through the MyAdmin call's write gate. The tests use the real DIG
    /// <see cref="global::GeotabDIGAdapter.StateMachine{T}"/>, and no database. The awaiter is for a service of the test's own,
    /// so that the log lines captured here, by service name, are this class's own.
    /// </summary>
    public class DIGBackgroundServiceAwaiterDIGCallAndPrerequisiteTests
    {
        /// <summary>A service of the test's own, for the awaiter to wait on behalf of.</summary>
        sealed class PausableWaitTestService : BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
        }

        const string ServiceName = nameof(PausableWaitTestService);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop, or a failure passed on at once, ends the wait within this.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        // Longer than the hold's 5-second check interval, with a margin for a busy machine.
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);
        // So that a wait the test ends soon after maintenance starts has already been counted as paused.
        static readonly TimeSpan ShortCheckInterval = TimeSpan.FromMilliseconds(200);

        const string DIGPausingLine = "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits for the DIG API.";
        const string DIGStillWaitingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance. It is still waiting for the DIG API.";
        const string PrerequisitePausingLine = "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits for prerequisite services.";
        const string ResumingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance.";

        /// <summary>
        /// A state machine past initialisation with the service on its list and registered as taking part in maintenance
        /// pauses, as a service's StartAsync registers it when enabled.
        /// </summary>
        static DIGStateMachine CreateStateMachine()
        {
            var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), [new ServiceOptions { ServiceName = ServiceName, PauseForDatabaseMaintenance = true }]);
            stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        static global::GeotabDIGAdapter.BackgroundServiceAwaiter<PausableWaitTestService> CreateAwaiter(DIGStateMachine stateMachine, DIGPrerequisiteServiceChecker prerequisiteServiceChecker = null, TimeSpan? checkInterval = null, TimeSpan? digCallFirstCheckDelay = null)
        {
            var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<PausableWaitTestService>(prerequisiteServiceChecker ?? Mock.Of<DIGPrerequisiteServiceChecker>(), stateMachine);
            if (checkInterval.HasValue)
            {
                awaiter.PausableWaitMaintenanceCheckInterval = checkInterval.Value;
            }
            if (digCallFirstCheckDelay.HasValue)
            {
                awaiter.DIGCallFirstMaintenanceCheckDelay = digCallFirstCheckDelay.Value;
            }
            return awaiter;
        }

        static bool IsMarkedPaused(DIGStateMachine stateMachine) =>
            stateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;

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

        static CancellationTokenSource CreateStopTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        static TaskCompletionSource<int> CreateTrigger() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        static LogLineCapture CaptureAwaiterLog() => new(typeof(global::GeotabDIGAdapter.BackgroundServiceAwaiter<>));

        static int Count(LogLineCapture capture, string levelAndMessage) =>
            capture.Lines.Count(line => line == levelAndMessage);

        /// <summary>
        /// Ends the wait, whatever its state, and observes its end.
        /// </summary>
        static async Task EndAsync(CancellationTokenSource stopTokenSource, TaskCompletionSource<int> trigger, Task wait)
        {
            await stopTokenSource.CancelAsync();
            trigger.TrySetResult(0);
            try
            {
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// A prerequisite checker whose waits last until the test ends them, recording what they were asked.
        /// </summary>
        sealed class BlockingPrerequisites : DIGPrerequisiteServiceChecker
        {
            public TaskCompletionSource<int> End { get; } = CreateTrigger();
            public string DependentServiceName { get; private set; }
            public List<DIGAdapterService> PrerequisiteServices { get; private set; }
            public DIGAdapterService? PrerequisiteService { get; private set; }

            public async Task WaitForPrerequisiteServicesIfNeededAsync(string dependentServiceClassName, List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken, bool includeCheckForWhetherServicesHaveProcessedAnyData = false)
            {
                DependentServiceName = dependentServiceClassName;
                PrerequisiteServices = prerequisiteServices;
                await End.Task.WaitAsync(cancellationToken);
            }

            public async Task WaitForPrerequisiteServiceToProcessEntitiesAsync(string dependentServiceClassName, DIGAdapterService prerequisiteService, CancellationToken cancellationToken)
            {
                DependentServiceName = dependentServiceClassName;
                PrerequisiteService = prerequisiteService;
                await End.Task.WaitAsync(cancellationToken);
            }
        }

        /// <summary>
        /// A call to the DIG API that ends before its first check, which comes later than a call to MyAdmin's, is not counted
        /// as paused or held, even during maintenance: a healthy post's answer is recorded at once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADIGCallShorterThanItsFirstCheckDelay_DuringMaintenance_IsNotCountedAsPausedOrHeld()
        {
            var stateMachine = CreateStateMachine();
            // The default first-check delay; the later checks come quickly, so that a first check at the interval would be seen.
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval);
            var callLength = TimeSpan.FromSeconds(2);
            var markedDuringTheCall = false;
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForDIGCallAsync(async () =>
            {
                await Task.Delay(callLength, stopTokenSource.Token);
                return 11;
            }, stopTokenSource.Token);
            try
            {
                while (!wait.IsCompleted && stopwatch.Elapsed < EndTimeout)
                {
                    markedDuringTheCall |= IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                    await Task.Delay(50, TestContext.Current.CancellationToken);
                }
                var result = await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                stopwatch.Stop();

                Assert.Equal(11, result);
                Assert.True(stopwatch.Elapsed < callLength + TimeSpan.FromSeconds(1), $"The result came {(stopwatch.Elapsed - callLength).TotalMilliseconds:0} ms after the call returned: it was held.");
                Assert.False(markedDuringTheCall, "A call to the DIG API that ended before its first check marked the service.");
            }
            finally
            {
                // Ended and observed even after a failure, so that a wait still held can't log into the next test's capture.
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, CreateTrigger(), wait);
            }
        }

        /// <summary>
        /// A call to MyAdmin keeps its first check at the check interval: the longer first-check delay of a call to the DIG API
        /// doesn't apply to it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMyAdminCall_IsFirstCheckedAtTheInterval_NotAfterTheDIGCallDelay()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval, digCallFirstCheckDelay: TimeSpan.FromSeconds(20));
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, TimeSpan.FromSeconds(5)),
                    "The service was not marked paused during its call to MyAdmin within 5 seconds: its first check did not come at the check interval.");
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The service was marked paused after {stopwatch.Elapsed.TotalMilliseconds:0} ms.");
                Assert.False(wait.IsCompleted, "The call to MyAdmin ended before it was released.");
                await Task.Delay(ShortCheckInterval, TestContext.Current.CancellationToken);
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during its call to MyAdmin.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// The first check of a call to the DIG API comes after its own first-check delay, not after the check interval; later
        /// checks come at the interval.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADIGCall_IsFirstCheckedAfterItsOwnDelay_ThenAtTheInterval()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval, digCallFirstCheckDelay: TimeSpan.FromSeconds(2));
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForDIGCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The call to the DIG API was checked before its first-check delay.");

                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused during its call to the DIG API.");
                Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(1.9), $"The service was marked paused after {stopwatch.Elapsed.TotalMilliseconds:0} ms, before the first-check delay.");

                // A reset is restored at the next check, which comes at the interval.
                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), TimeSpan.FromSeconds(1)), "The service's mark was not restored at the next check, at the interval.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Maintenance starts during a long call to the DIG API: the service counts as paused, logged as waiting for the DIG
        /// API; once DIG answers, the service is held until maintenance ends, and then the answer is returned.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceDuringADIGCall_TheServiceCountsAsPausedAndIsHeldAfterTheCallUntilMaintenanceEnds()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval, digCallFirstCheckDelay: ShortCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForDIGCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service was not marked paused during its call to the DIG API.");
                Assert.DoesNotContain(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", "));

                call.SetResult(42);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service went back to work during maintenance, once DIG answered.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                Assert.Equal(42, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
                Assert.Equal(1, Count(capture, DIGPausingLine));
                Assert.Equal(1, Count(capture, ResumingLine));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Maintenance starts and ends during a call to the DIG API: one line saying the service resumed but still waits for
        /// the DIG API, and no hold after the call.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceEndsDuringADIGCall_TheMarkIsClearedAndLoggedAsStillWaitingForTheDIGAPI()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval, digCallFirstCheckDelay: ShortCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForDIGCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");

                var stopwatch = Stopwatch.StartNew();
                call.SetResult(0);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                stopwatch.Stop();

                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait ended {stopwatch.Elapsed.TotalMilliseconds:0} ms after the call returned: it was held.");
                Assert.Equal(1, Count(capture, DIGPausingLine));
                Assert.Equal(1, Count(capture, DIGStillWaitingLine));
                Assert.Equal(0, Count(capture, ResumingLine));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// A call to the DIG API that fails while the service counts as paused passes its exception on at once, during
        /// maintenance, and the mark is cleared, logged as such.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADIGCallFailure_IsPassedOnAtOnceAndClearsTheMark()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, checkInterval: ShortCheckInterval, digCallFirstCheckDelay: ShortCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForDIGCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                var failure = new InvalidOperationException("Simulated DIG API failure.");
                call.SetException(failure);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));

                Assert.Same(failure, thrown);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the call failed.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
                Assert.Contains("WARN|******** " + ServiceName + " no longer counts as paused for database maintenance: its wait for the DIG API failed.", capture.Lines);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// The MyAdmin call's write gate is not open to a call to the DIG API: it throws, and writes nothing. The call goes on,
        /// and the gate stays closed after it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGate_DuringADIGCall_Throws()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var written = false;

            var thrown = await Record.ExceptionAsync(() => awaiter.WaitForDIGCallAsync(async () =>
            {
                await awaiter.WriteDuringMyAdminCallAsync(() =>
                {
                    written = true;
                    return Task.CompletedTask;
                }, TestContext.Current.CancellationToken);
                return 0;
            }, TestContext.Current.CancellationToken).WaitAsync(EndTimeout, TestContext.Current.CancellationToken));

            Assert.IsType<InvalidOperationException>(thrown);
            Assert.False(written, "The gate ran a write inside a call to the DIG API.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WriteDuringMyAdminCallAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// A call to the DIG API started while a call to MyAdmin runs for the same service throws, and leaves the MyAdmin
        /// call's gate open: a service runs one wait that counts as paused at a time.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ADIGCallDuringAMyAdminCall_Throws_AndLeavesTheMyAdminCallAlone()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateTrigger();
            var written = false;
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                var result = await call.Task;
                await awaiter.WriteDuringMyAdminCallAsync(() =>
                {
                    written = true;
                    return Task.CompletedTask;
                }, stopTokenSource.Token);
                return result;
            }, stopTokenSource.Token);
            try
            {
                var started = false;
                await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WaitForDIGCallAsync(() =>
                {
                    started = true;
                    return Task.FromResult(0);
                }, TestContext.Current.CancellationToken));
                Assert.False(started, "The call to the DIG API was started.");

                call.SetResult(4);
                Assert.Equal(4, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
                Assert.True(written, "The MyAdmin call's gate was closed by the refused call to the DIG API.");
            }
            finally
            {
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Each prerequisite wait is passed to the prerequisite checker with the service's name and what it waits for, and,
        /// while it goes on during maintenance, the service counts as paused, logged as waiting for prerequisite services; once
        /// the wait ends, the service is held until maintenance ends.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APrerequisiteWaitDuringMaintenance_CountsAsPaused_AndIsHeldUntilMaintenanceEnds(bool waitForEntities)
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var prerequisites = new BlockingPrerequisites();
            var awaiter = CreateAwaiter(stateMachine, prerequisites, checkInterval: ShortCheckInterval);
            var prerequisiteServices = new List<DIGAdapterService> { DIGAdapterService.DeviceProvisioningService };
            using var stopTokenSource = CreateStopTokenSource();
            var wait = waitForEntities
                ? awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(DIGAdapterService.DeviceProvisioningService, stopTokenSource.Token)
                : awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stopTokenSource.Token);
            try
            {
                await Task.Delay(ShortCheckInterval * 3, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");
                Assert.Equal(ServiceName, prerequisites.DependentServiceName);
                if (waitForEntities)
                {
                    Assert.Equal(DIGAdapterService.DeviceProvisioningService, prerequisites.PrerequisiteService);
                }
                else
                {
                    Assert.Same(prerequisiteServices, prerequisites.PrerequisiteServices);
                }

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout),
                    "The service was not marked paused while it waited for its prerequisite services during maintenance.");
                Assert.DoesNotContain(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", "));

                prerequisites.End.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service went back to work during maintenance, once its prerequisite services were running.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.Equal(1, Count(capture, PrerequisitePausingLine));
                Assert.Equal(1, Count(capture, ResumingLine));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, prerequisites.End, wait);
            }
        }

        /// <summary>
        /// The MyAdmin call's write gate is not open to a wait for prerequisite services.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGate_DuringAPrerequisiteWait_Throws()
        {
            var stateMachine = CreateStateMachine();
            var prerequisites = new BlockingPrerequisites();
            var awaiter = CreateAwaiter(stateMachine, prerequisites);
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForPrerequisiteServicesIfNeededAsync([], stopTokenSource.Token);
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WriteDuringMyAdminCallAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken));
                prerequisites.End.SetResult(0);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
            }
            finally
            {
                await EndAsync(stopTokenSource, prerequisites.End, wait);
            }
        }
    }
#pragma warning restore VSTHRD003
}
