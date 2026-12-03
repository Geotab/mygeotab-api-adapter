using GeotabDIGAdapter.Services;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DIGPrerequisiteServiceChecker = GeotabDIGAdapter.IPrerequisiteServiceChecker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each call, write and wait is the test's own, started and completed by it.
    /// <summary>
    /// A Geotab DIG Adapter service in a call to MyAdmin, in <see cref="global::GeotabDIGAdapter.BackgroundServiceAwaiter{T}.WaitForMyAdminCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/>,
    /// counts as paused while database maintenance is in progress, and once it has, it stays paused until maintenance ends
    /// even if the call returns first. A failed call is passed on at once, unless the caller asks to be held after a failure
    /// too. A write the call has to make goes through the write gate,
    /// <see cref="global::GeotabDIGAdapter.BackgroundServiceAwaiter{T}.WriteDuringMyAdminCallAsync(Func{Task}, CancellationToken, bool)"/>,
    /// which waits while maintenance is in progress, and the service doesn't count as paused while the write runs. The tests
    /// use the real DIG <see cref="global::GeotabDIGAdapter.StateMachine{T}"/>, and no database. <see cref="DeviceSubscriptionService"/>
    /// stands for any service on the state machine's list: no other test class uses it with a real awaiter, so the log lines
    /// captured here, by service name, are this class's own.
    /// </summary>
    public class DIGBackgroundServiceAwaiterMyAdminCallTests
    {
        const string ServiceName = nameof(DeviceSubscriptionService);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop ends the hold's 5-second delay, and the gate's check interval, at once.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        // Longer than the hold's 5-second check interval, with a margin for a busy machine.
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);
        // So that a call the test ends soon after maintenance starts has already been counted as paused.
        static readonly TimeSpan ShortMaintenanceCheckInterval = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// A state machine past initialisation with the service on its list and registered as taking part in maintenance
        /// pauses, as the service's StartAsync registers it when enabled.
        /// </summary>
        static DIGStateMachine CreateStateMachine()
        {
            var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), [new ServiceOptions { ServiceName = ServiceName, PauseForDatabaseMaintenance = true }]);
            stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        static global::GeotabDIGAdapter.BackgroundServiceAwaiter<DeviceSubscriptionService> CreateAwaiter(DIGStateMachine stateMachine, TimeSpan? maintenanceCheckInterval = null)
        {
            var awaiter = new global::GeotabDIGAdapter.BackgroundServiceAwaiter<DeviceSubscriptionService>(Mock.Of<DIGPrerequisiteServiceChecker>(), stateMachine);
            if (maintenanceCheckInterval.HasValue)
            {
                awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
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

        /// <summary>
        /// A token source for a call, linked to the test's own token so that a timed-out test ends its call too.
        /// </summary>
        static CancellationTokenSource CreateStopTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        /// <summary>
        /// Something the test completes, or fails, through the returned source: a call's answer, or a write's end.
        /// </summary>
        static TaskCompletionSource<int> CreateTrigger() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Throws from a frame of its own, so that a test can find the frame in the stack trace of the exception passed on.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<int> FailingCallFrameAsync(Task<int> trigger, Exception failure)
        {
            await trigger;
            throw failure;
        }

        /// <summary>
        /// Ends the call, whatever its state, and observes its end.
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
        /// Without maintenance, the call's result is returned as soon as the call returns, with no delay, and the service is
        /// never marked.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithoutMaintenance_TheResultIsReturnedAtOnceAndTheServiceIsNeverMarked()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var callLength = TimeSpan.FromSeconds(2.5);
            var markedDuringTheCall = false;

            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                await Task.Delay(callLength, TestContext.Current.CancellationToken);
                return 42;
            }, TestContext.Current.CancellationToken);
            while (!wait.IsCompleted && stopwatch.Elapsed < EndTimeout)
            {
                markedDuringTheCall |= IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            var result = await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
            stopwatch.Stop();

            Assert.Equal(42, result);
            // The call's end is seen here within about 50 ms; the rest is a margin for a busy machine.
            Assert.True(stopwatch.Elapsed < callLength + TimeSpan.FromSeconds(1), $"The result came {(stopwatch.Elapsed - callLength).TotalMilliseconds:0} ms after the call returned.");
            Assert.False(markedDuringTheCall, "The service was marked paused with no maintenance in progress.");
        }

        /// <summary>
        /// A call that ends before the first check is not counted as paused, even during maintenance, and is not held: the
        /// service then pauses at its loop's maintenance wait, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AShortCallDuringMaintenance_IsNotCountedAsPausedOrHeld()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var result = await awaiter.WaitForMyAdminCallAsync(async () =>
                {
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                    return 7;
                }, TestContext.Current.CancellationToken).WaitAsync(StopTimeout, TestContext.Current.CancellationToken);
                stopwatch.Stop();

                Assert.Equal(7, result);
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The result came after {stopwatch.Elapsed.TotalMilliseconds:0} ms: it was held.");
                Assert.False(IsMarkedPaused(stateMachine), "A call that ended before the first check marked the service.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// Maintenance starts during the call: the service counts as paused while the call goes on, and once the call returns
        /// it is held, still marked, until maintenance ends; then the call's result is returned.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceDuringTheCall_TheServiceCountsAsPausedAndIsHeldAfterTheCallUntilMaintenanceEnds()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout),
                    $"The service was not marked paused within {MarkTimeout.TotalSeconds} seconds of maintenance starting during its call to MyAdmin.");
                Assert.DoesNotContain(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance().Split(", "));

                call.SetResult(42);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service went back to work during maintenance, once MyAdmin answered.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                Assert.Equal(42, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Maintenance starts and ends during the call: the mark is cleared when maintenance ends, the call goes on, and once
        /// it returns the service is not held.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceEndsDuringTheCall_TheMarkIsClearedAndTheServiceIsNotHeld()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine) && !awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait ended when maintenance ended, before the call returned.");

                var stopwatch = Stopwatch.StartNew();
                call.SetResult(0);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                stopwatch.Stop();

                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait ended {stopwatch.Elapsed.TotalMilliseconds:0} ms after the call returned: it was held.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Without the opt-in, a call that fails while the service counts as paused passes its exception on at once, during
        /// maintenance, and the mark is cleared.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AFailureWithoutTheOptIn_IsPassedOnAtOnceAndClearsTheMark()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                var failure = new InvalidOperationException("Simulated MyAdmin failure.");
                call.SetException(failure);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));

                Assert.Same(failure, thrown);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the call failed.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// With the opt-in, a call that fails while the service counts as paused holds the service, still marked, until
        /// maintenance ends, and only then passes on the same exception object, with the stack frames it was thrown from.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AFailureWithTheOptIn_WhileCountedAsPaused_IsHeldUntilMaintenanceEndsAndPassedOnAsThrown()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var trigger = CreateTrigger();
            var failure = new InvalidOperationException("Simulated MyAdmin failure.");
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => FailingCallFrameAsync(trigger.Task, failure), stopTokenSource.Token, holdAfterFailure: true);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                trigger.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The failure was passed on during maintenance.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance, after the call failed.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));

                Assert.Same(failure, thrown);
                Assert.Contains(nameof(FailingCallFrameAsync), thrown.StackTrace, StringComparison.Ordinal);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, trigger, wait);
            }
        }

        /// <summary>
        /// With the opt-in, a call that fails before the service has counted as paused passes its exception on at once, even
        /// during maintenance.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AFailureWithTheOptIn_BeforeCountingAsPaused_IsPassedOnAtOnce()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var failure = new InvalidOperationException("Simulated MyAdmin failure.");
                var stopwatch = Stopwatch.StartNew();
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    awaiter.WaitForMyAdminCallAsync(() => Task.FromException<int>(failure), TestContext.Current.CancellationToken, holdAfterFailure: true).WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                stopwatch.Stop();

                Assert.Same(failure, thrown);
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The failure was passed on after {stopwatch.Elapsed.TotalMilliseconds:0} ms: it was held.");
                Assert.False(IsMarkedPaused(stateMachine), "A call that failed before the first check marked the service.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// A stop while the service is held after its call ends the hold at once with an <see cref="OperationCanceledException"/>
        /// and clears the mark; so does a stop while it is held after a failure, with the opt-in, instead of the failure.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStopWhileHeld_EndsTheHoldWithACancellationAndClearsTheMark(bool theCallFails)
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token, holdAfterFailure: true);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                if (theCallFails)
                {
                    call.SetException(new InvalidOperationException("Simulated MyAdmin failure."));
                }
                else
                {
                    call.SetResult(0);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service was not held during maintenance.");

                await stopTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the hold was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// A new maintenance request while the service is in its call resets its mark, as the state machine does for every
        /// service when a new maintenance run asks the services to pause; the service must count as paused again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetDuringTheCall_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service's mark was not restored after a reset during its call.");
                await Task.Delay(ShortMaintenanceCheckInterval * 3, TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait ended before the call returned.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// A new maintenance request while the service is held after its call resets its mark; the service, still held, must
        /// count as paused again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetWhileHeld_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                call.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service was not held during maintenance.");

                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                Assert.True(restored, "The service's mark was not restored after a reset while it was held.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// The write gate during maintenance: the write waits until maintenance ends, the service counts as paused meanwhile
        /// (and is marked again after a reset), and once the write starts the service no longer counts as paused.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGate_DuringMaintenance_WaitsAndTheServiceCountsAsPausedMeanwhile_ThenWritesUnmarked()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var reachTheGate = CreateTrigger();
            var writeStarted = CreateTrigger();
            bool? markedWhenTheWriteStarted = null;
            bool? maintenanceWhenTheWriteStarted = null;
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                await reachTheGate.Task;
                await awaiter.WriteDuringMyAdminCallAsync(() =>
                {
                    markedWhenTheWriteStarted = IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                    maintenanceWhenTheWriteStarted = stateMachine.IsStateReasonActive(DIGStateReason.AdapterDatabaseMaintenance);
                    writeStarted.TrySetResult(0);
                    return Task.CompletedTask;
                }, stopTokenSource.Token);
                return 5;
            }, stopTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                reachTheGate.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(writeStarted.Task.IsCompleted, "The write started during maintenance.");
                Assert.True(IsMarkedPaused(stateMachine), "The service did not count as paused while the gate waited.");

                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service's mark was not restored after a reset while the gate waited.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await writeStarted.Task.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                Assert.Equal(5, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));

                Assert.False(maintenanceWhenTheWriteStarted, "The write started during maintenance.");
                Assert.False(markedWhenTheWriteStarted, "The service still counted as paused when the write started.");
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the call.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, reachTheGate, wait);
            }
        }

        /// <summary>
        /// While a write through the gate runs, the call's checks don't count the service as paused, even once maintenance has
        /// started; they do once the write ends.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGate_WhileTheWriteRuns_TheServiceDoesNotCountAsPaused_UntilTheWriteEnds()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var writeStarted = CreateTrigger();
            var writeEnd = CreateTrigger();
            var callEnd = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                await awaiter.WriteDuringMyAdminCallAsync(async () =>
                {
                    writeStarted.TrySetResult(0);
                    await writeEnd.Task;
                }, stopTokenSource.Token);
                return await callEnd.Task;
            }, stopTokenSource.Token);
            try
            {
                await writeStarted.Task.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance, "The service counted as paused while its write ran.");

                writeEnd.SetResult(0);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The service did not count as paused once its write ended.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                callEnd.SetResult(3);
                Assert.Equal(3, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                writeEnd.TrySetResult(0);
                await EndAsync(stopTokenSource, callEnd, wait);
            }
        }

        /// <summary>
        /// The gate with no call to MyAdmin running for the service throws, and writes nothing: nothing would count the
        /// service as paused.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGate_OutsideACall_Throws()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var written = false;

            await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WriteDuringMyAdminCallAsync(() =>
            {
                written = true;
                return Task.CompletedTask;
            }, TestContext.Current.CancellationToken));

            Assert.False(written, "The gate ran the write outside a call.");
        }

        /// <summary>
        /// A stop during the gate's wait throws an <see cref="OperationCanceledException"/>, and nothing is written; with
        /// <c>writeIfStopped</c>, the stop ends the wait and the write runs, during maintenance, with the service no longer
        /// counting as paused.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheGate_AStopDuringItsWait(bool writeIfStopped)
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var reachTheGate = CreateTrigger();
            var gateReached = CreateTrigger();
            var written = false;
            bool? markedWhenTheWriteStarted = null;
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                await reachTheGate.Task;
                gateReached.TrySetResult(0);
                await awaiter.WriteDuringMyAdminCallAsync(() =>
                {
                    written = true;
                    markedWhenTheWriteStarted = IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                    return Task.CompletedTask;
                }, stopTokenSource.Token, writeIfStopped);
                return 1;
            }, stopTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                reachTheGate.SetResult(0);
                await gateReached.Task.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(written, "The write started during maintenance.");

                await stopTokenSource.CancelAsync();
                var exception = await Record.ExceptionAsync(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));

                if (writeIfStopped)
                {
                    Assert.Null(exception);
                    Assert.True(written, "The write did not run at the stop.");
                    Assert.False(markedWhenTheWriteStarted, "The service still counted as paused when the write started at the stop.");
                }
                else
                {
                    Assert.IsAssignableFrom<OperationCanceledException>(exception);
                    Assert.False(written, "The write ran after a stop.");
                }
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the stop.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, reachTheGate, wait);
            }
        }

        /// <summary>
        /// A second call started while one is running throws, and leaves the first call's state alone: the first still counts
        /// as paused during maintenance, and the gate still works inside it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ASecondConcurrentCall_Throws_AndLeavesTheFirstAlone()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(async () =>
            {
                var result = await call.Task;
                await awaiter.WriteDuringMyAdminCallAsync(() => Task.CompletedTask, stopTokenSource.Token);
                return result;
            }, stopTokenSource.Token);
            try
            {
                var secondCallStarted = false;
                await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WaitForMyAdminCallAsync(() =>
                {
                    secondCallStarted = true;
                    return Task.FromResult(0);
                }, TestContext.Current.CancellationToken));
                Assert.False(secondCallStarted, "The second call was started.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The first call no longer counted the service as paused.");
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                call.SetResult(9);
                Assert.Equal(9, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// A call that throws as it starts leaves no call running behind it: the next call runs, and the gate is closed
        /// outside it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ACallThatThrowsAsItStarts_LeavesNoCallRunning()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);

            await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WaitForMyAdminCallAsync<int>(() => throw new InvalidOperationException("Simulated failure to start the call."), TestContext.Current.CancellationToken));

            Assert.Equal(2, await awaiter.WaitForMyAdminCallAsync(() => Task.FromResult(2), TestContext.Current.CancellationToken).WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => awaiter.WriteDuringMyAdminCallAsync(() => Task.CompletedTask, TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// Captures what the awaiter logs about this test's service. Every awaiter logs through the same class logger, so the
        /// lines are filtered by the service's name; no other test class uses this service's awaiter.
        /// </summary>
        static LogLineCapture CaptureAwaiterLog() => new(typeof(global::GeotabDIGAdapter.BackgroundServiceAwaiter<>));

        static int Count(LogLineCapture capture, string levelAndMessage) =>
            capture.Lines.Count(line => line == levelAndMessage);

        const string PausingLine = "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits for MyAdmin.";
        const string StillWaitingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance. It is still waiting for MyAdmin.";
        const string ResumingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance.";

        /// <summary>
        /// The call returns during maintenance and the service is held until maintenance ends: one PAUSING line naming the wait
        /// for MyAdmin, and one RESUMING line.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_HeldUntilMaintenanceEnds_OnePausingAndOneResumingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                call.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, Count(capture, PausingLine));
                Assert.Equal(1, Count(capture, ResumingLine));
                Assert.Equal(0, Count(capture, StillWaitingLine));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Maintenance starts and ends during the call: one PAUSING line and one line saying the service resumed but still
        /// waits for MyAdmin.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_MaintenanceStartsAndEndsDuringTheCall_OnePausingAndOneStillWaitingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateTrigger();
            using var stopTokenSource = CreateStopTokenSource();
            var wait = awaiter.WaitForMyAdminCallAsync(() => call.Task, stopTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");
                call.SetResult(0);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, Count(capture, PausingLine));
                Assert.Equal(1, Count(capture, StillWaitingLine));
                Assert.Equal(0, Count(capture, ResumingLine));
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(stopTokenSource, call, wait);
            }
        }
    }
#pragma warning restore VSTHRD003
}
