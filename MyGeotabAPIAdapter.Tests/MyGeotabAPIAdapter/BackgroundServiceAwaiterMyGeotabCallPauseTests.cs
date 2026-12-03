using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each call and wait is the test's own, started and completed by it.
    /// <summary>
    /// A service in a call to MyGeotab, in <see cref="BackgroundServiceAwaiter{T}.WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/>,
    /// writes nothing to the adapter database, so it counts as paused while database maintenance is in progress, and once it
    /// has, it stays paused until maintenance ends even if the call returns first. The MyGeotab API helper retries a call
    /// that times out, or that MyGeotab answers with "service temporarily unavailable", for as long as that goes on, so the
    /// call can last longer than maintenance waits for every service to pause. A failed call is passed on at once, unless the
    /// caller asks to be held after a failure too, as a caller whose handling of the failure writes to the adapter database
    /// does; the failure is then passed on, as thrown, once maintenance ends. The tests use the real
    /// <see cref="StateMachine2{T}"/>. <see cref="ShipmentLogProcessor2"/> stands for any service on the state machine's
    /// list: no other test class uses it with a real awaiter, so the log lines captured here, by service name, are this
    /// class's own.
    /// </summary>
    public class BackgroundServiceAwaiterMyGeotabCallPauseTests
    {
        const string ServiceName = nameof(ShipmentLogProcessor2);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop ends the hold's 5-second delay at once.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        // Longer than the hold's 5-second check interval, with a margin for a busy machine.
        static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// A state machine past initialisation with the service on its list and registered as taking part in maintenance
        /// pauses, as a listed service's StartAsync registers it when enabled.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine()
        {
            var options = new List<ServiceOptions> { new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true } };
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        // So that a call the test ends soon after maintenance starts has already been counted as paused: with the default
        // first check at 1 second, a busy machine could leave the check too little time.
        static readonly TimeSpan ShortMaintenanceCheckInterval = TimeSpan.FromMilliseconds(200);

        static BackgroundServiceAwaiter<ShipmentLogProcessor2> CreateAwaiter(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, TimeSpan? maintenanceCheckInterval = null)
        {
            var awaiter = new BackgroundServiceAwaiter<ShipmentLogProcessor2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
            if (maintenanceCheckInterval.HasValue)
            {
                awaiter.PausableWaitMaintenanceCheckInterval = maintenanceCheckInterval.Value;
            }
            return awaiter;
        }

        static bool IsMarkedPaused(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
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
        /// A token source for a wait, linked to the test's own token so that a timed-out test ends its wait too.
        /// </summary>
        static CancellationTokenSource CreateWaitTokenSource() =>
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        /// <summary>
        /// A call to MyGeotab that the test answers, or fails, through the returned source.
        /// </summary>
        static TaskCompletionSource<int> CreateCall() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Throws from a frame of its own, so that a test can find the frame in the stack trace of the exception passed on.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task FailingCallFrameAsync(Task<int> trigger, Exception failure)
        {
            await trigger;
            throw failure;
        }

        /// <summary>
        /// Ends the wait, whatever its state, and observes its end.
        /// </summary>
        static async Task EndAsync(CancellationTokenSource waitTokenSource, TaskCompletionSource<int> call, Task wait)
        {
            await waitTokenSource.CancelAsync();
            call.TrySetResult(0);
            try
            {
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Without maintenance, the call's result is returned as soon as the call returns, with no delay, the service is never
        /// marked, and the non-generic overload returns <c>false</c>: the service did not count as paused.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithoutMaintenance_TheResultIsReturnedAtOnceAndTheServiceIsNeverMarked()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var callLength = TimeSpan.FromSeconds(2.5);
            var markedDuringTheCall = false;

            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForMyGeotabCallAsync(async () =>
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
            var countedAsPaused = await awaiter.WaitForMyGeotabCallAsync(() => Task.Delay(TimeSpan.FromMilliseconds(1500), TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

            Assert.Equal(42, result);
            // The call's end is seen here within about 50 ms; the rest is a margin for a busy machine.
            Assert.True(stopwatch.Elapsed < callLength + TimeSpan.FromSeconds(1), $"The result came {(stopwatch.Elapsed - callLength).TotalMilliseconds:0} ms after the call returned.");
            Assert.False(markedDuringTheCall, "The service was marked paused with no maintenance in progress.");
            Assert.False(countedAsPaused, "The non-generic overload said the service counted as paused with no maintenance in progress.");
        }

        /// <summary>
        /// Maintenance starts during the call: the service counts as paused while the call goes on, and once the call returns
        /// it is held, still marked, until maintenance ends; the non-generic overload then returns <c>true</c>.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceDuringTheCall_TheServiceCountsAsPausedAndIsHeldAfterTheCallUntilMaintenanceEnds()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            // The non-generic overload, which says whether the service counted as paused.
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout),
                    $"The service was not marked paused within {MarkTimeout.TotalSeconds} seconds of maintenance starting during its call to MyGeotab.");

                call.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service went back to work during maintenance, once MyGeotab answered.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var countedAsPaused = await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

                Assert.True(countedAsPaused, "The wait did not say that the service counted as paused.");
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// The generic overload, held after the call until maintenance ends, then returns the call's result.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TheGenericOverload_HeldUntilMaintenanceEnds_ReturnsTheCallsResult()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyGeotabCallAsync(() => call.Task, waitTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                call.SetResult(42);
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The result was returned during maintenance.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);

                Assert.Equal(42, await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }
        /// <summary>
        /// Maintenance starts and ends during the call: the mark is cleared when maintenance ends, the call goes on, and once
        /// it returns the service is not held; the wait says it did not count as paused.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceEndsDuringTheCall_TheMarkIsClearedAndTheServiceIsNotHeld()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine) && !awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait ended when maintenance ended, before the call returned.");

                var stopwatch = Stopwatch.StartNew();
                call.SetResult(0);
                var countedAsPaused = await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);
                stopwatch.Stop();

                Assert.False(countedAsPaused, "The wait said the service counted as paused, although maintenance ended during the call.");
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The wait ended {stopwatch.Elapsed.TotalMilliseconds:0} ms after the call returned: it was held.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Without the opt-in, a call that fails while the service counts as paused passes its exception on at once, during
        /// maintenance, and the mark is cleared: the callers' catch blocks write nothing, and a Fatal error is not delayed.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AFailureWithoutTheOptIn_IsPassedOnAtOnceAndClearsTheMark()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                var failure = new InvalidOperationException("Simulated MyGeotab failure.");
                call.SetException(failure);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));

                Assert.Same(failure, thrown);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the call failed.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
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
            var trigger = CreateCall();
            var failure = new InvalidOperationException("Simulated MyGeotab failure.");
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForMyGeotabCallAsync(() => FailingCallFrameAsync(trigger.Task, failure), waitTokenSource.Token, holdAfterFailure: true);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                trigger.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The failure was passed on during maintenance.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance, after the call failed.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));

                Assert.Same(failure, thrown);
                Assert.Contains(nameof(FailingCallFrameAsync), thrown.StackTrace, StringComparison.Ordinal);
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after maintenance ended.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, trigger, wait);
            }
        }

        /// <summary>
        /// With the opt-in, a call that fails before the service has counted as paused passes its exception on at once, even
        /// during maintenance: the service then pauses at its loop's maintenance wait, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AFailureWithTheOptIn_BeforeCountingAsPaused_IsPassedOnAtOnce()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var failure = new InvalidOperationException("Simulated MyGeotab failure.");
                var stopwatch = Stopwatch.StartNew();
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    awaiter.WaitForMyGeotabCallAsync(() => Task.FromException(failure), TestContext.Current.CancellationToken, holdAfterFailure: true).WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                stopwatch.Stop();

                Assert.Same(failure, thrown);
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The failure was passed on after {stopwatch.Elapsed.TotalMilliseconds:0} ms: it was held.");
                Assert.False(IsMarkedPaused(stateMachine), "A call that failed before the first check marked the service.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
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
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token, holdAfterFailure: true);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                if (theCallFails)
                {
                    call.SetException(new InvalidOperationException("Simulated MyGeotab failure."));
                }
                else
                {
                    call.SetResult(0);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The service was not held during maintenance.");

                await waitTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the hold was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Captures what the awaiter logs about this test's service. Every awaiter logs through the same class logger, so the
        /// lines are filtered by the service's name; no other test class uses this service's awaiter.
        /// </summary>
        static LogLineCapture CaptureAwaiterLog() => new(typeof(BackgroundServiceAwaiter<>));

        static int Count(LogLineCapture capture, string levelAndMessage) =>
            capture.Lines.Count(line => line == levelAndMessage);

        const string PausingLine = "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits for MyGeotab.";
        const string StillWaitingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance. It is still waiting for MyGeotab.";
        const string ResumingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance.";
        const string HeldFailureLine = "WARN|******** " + ServiceName + "'s wait for MyGeotab failed (InvalidOperationException: Simulated MyGeotab failure.). It stays paused for database maintenance until maintenance ends before it handles the failure.";

        /// <summary>
        /// The call returns during maintenance and the service is held until maintenance ends: one PAUSING line naming the wait
        /// for MyGeotab, and one RESUMING line.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_HeldUntilMaintenanceEnds_OnePausingAndOneResumingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                call.SetResult(0);
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, Count(capture, PausingLine));
                Assert.Equal(1, Count(capture, ResumingLine));
                Assert.Equal(0, Count(capture, StillWaitingLine) + Count(capture, HeldFailureLine));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// Maintenance starts and ends during the call: one PAUSING line and one line saying the service resumed but still
        /// waits for MyGeotab.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_MaintenanceStartsAndEndsDuringTheCall_OnePausingAndOneStillWaitingLine()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");
                call.SetResult(0);
                await wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

                Assert.Equal(1, Count(capture, PausingLine));
                Assert.Equal(1, Count(capture, StillWaitingLine));
                Assert.Equal(0, Count(capture, ResumingLine) + Count(capture, HeldFailureLine));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// With the opt-in, a call that fails while the service counts as paused: a warning when the hold starts, naming the
        /// failure, then one RESUMING line when maintenance ends.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_AFailureHeldWithTheOptIn_WarnsOnceAndResumesOnce()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            var call = CreateCall();
            using var waitTokenSource = CreateWaitTokenSource();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForMyGeotabCallAsync(() => (Task)call.Task, waitTokenSource.Token, holdAfterFailure: true);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                call.SetException(new InvalidOperationException("Simulated MyGeotab failure."));
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                Assert.Equal(1, Count(capture, HeldFailureLine));
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(EndTimeout, TestContext.Current.CancellationToken));

                Assert.Equal(1, Count(capture, PausingLine));
                Assert.Equal(1, Count(capture, HeldFailureLine));
                Assert.Equal(1, Count(capture, ResumingLine));
                Assert.Equal(0, Count(capture, StillWaitingLine));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await EndAsync(waitTokenSource, call, wait);
            }
        }

        /// <summary>
        /// A call with no maintenance logs nothing.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_WithoutMaintenance_NothingIsLogged()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);

            await awaiter.WaitForMyGeotabCallAsync(() => Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)
                .WaitAsync(EndTimeout, TestContext.Current.CancellationToken);

            Assert.DoesNotContain(capture.Lines, line => line.Contains(ServiceName, StringComparison.Ordinal));
        }
    }
#pragma warning restore VSTHRD003
}
