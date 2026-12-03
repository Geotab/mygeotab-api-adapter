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
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A service waiting out a delay in <see cref="BackgroundServiceAwaiter{T}.WaitForDelayAsync"/>, as the location services
    /// do until their next scheduled start and for their throttle interval, writes nothing to the adapter database, so it
    /// counts as paused while database maintenance is in progress, and once it has, it stays paused until maintenance ends
    /// even if the delay ends first. A stop ends the delay, and the hold, with an <see cref="OperationCanceledException"/>,
    /// as the bare delay's stop did. The tests use the real <see cref="StateMachine2{T}"/>, which the maintenance service
    /// asks which services it is still waiting for. <see cref="TripProcessor2"/> stands for any service on the state
    /// machine's list: the location services' own names are left to the tests that start them, since what the awaiter logs
    /// is captured across test classes running at the same time, by service name.
    /// </summary>
    public class BackgroundServiceAwaiterDelayPauseTests
    {
        const string ServiceName = nameof(TripProcessor2);
        const string ScheduledStartDescription = "until its next scheduled start";
        const string ThrottleDescription = "for its throttle interval to pass";
        // Longer than any test: the delay never ends by itself while the test runs.
        static readonly TimeSpan LongDelay = TimeSpan.FromHours(1);
        static readonly TimeSpan MarkTimeout = TimeSpan.FromSeconds(10);
        // A stop ends the delay and the hold's 5-second delay at once.
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

        public static TheoryData<string> Descriptions => new() { ScheduledStartDescription, ThrottleDescription };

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

        // For the tests whose short delay must still be counted as paused before it ends: with the default first check at 1
        // second, a 1.5- or 2-second delay would leave a busy machine only half a second or a second to run that check.
        static readonly TimeSpan ShortMaintenanceCheckInterval = TimeSpan.FromMilliseconds(200);

        /// <summary>
        /// The real awaiter over a prerequisite checker whose waits end at once; with <paramref name="maintenanceCheckInterval"/>,
        /// its first check for maintenance, and each after it, come at that interval instead of the default second.
        /// </summary>
        static BackgroundServiceAwaiter<TripProcessor2> CreateAwaiter(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, TimeSpan? maintenanceCheckInterval = null)
        {
            var awaiter = new BackgroundServiceAwaiter<TripProcessor2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);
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

#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: each wait is the test's own, started by it.
        /// <summary>
        /// Stops the wait and observes its end, which is a cancellation.
        /// </summary>
        static async Task StopAsync(CancellationTokenSource waitTokenSource, Task wait)
        {
            await waitTokenSource.CancelAsync();
            try
            {
                await wait.WaitAsync(MarkTimeout, TestContext.Current.CancellationToken);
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
        /// Maintenance starts while the service waits out a long delay: the service counts as paused, and the delay goes on.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WhileDelaying_MaintenanceStarts_TheServiceCountsAsPaused()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, ScheduledStartDescription, waitTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(IsMarkedPaused(stateMachine), "The service was marked paused before maintenance started.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                var paused = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine) && awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout);

                Assert.True(paused, $"The service was not marked paused within {MarkTimeout.TotalSeconds} seconds of maintenance starting during its delay.");
                Assert.False(wait.IsCompleted, "The delay ended early.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// The real <see cref="DatabaseMaintenanceService2.PauseOtherServicesForDatabaseMaintenanceAsync"/> sees every service
        /// paused, rather than timing out, while a listed service waits out a long delay.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task MaintenancePause_WithAServiceInALongDelay_Completes()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, ThrottleDescription, waitTokenSource.Token);
            try
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);

                var maintenance = CreateMaintenanceService(stateMachine, TimeSpan.FromSeconds(8));
                using var methodTokenSource = new CancellationTokenSource();
                var allPaused = await maintenance.PauseOtherServicesForDatabaseMaintenanceAsync(methodTokenSource, TestContext.Current.CancellationToken, false, null);
                var notYetPaused = stateMachine.GetServicesNotYetPausedForDbMaintenance();

                Assert.True(allPaused, $"The maintenance pause timed out waiting for: {notYetPaused}, in its delay.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Maintenance ends while the delay goes on: the mark is cleared, and the delay is not cut short.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task MaintenanceEndsWhileDelaying_TheMarkIsClearedAndTheDelayGoesOn()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, ScheduledStartDescription, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine) && !awaiter.ServiceIsPausedForDatabaseMaintenance, MarkTimeout), "The mark stayed after maintenance ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The delay ended when maintenance ended.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Once maintenance has counted the service as paused, the service must not go back to work before maintenance ends:
        /// when the delay ends mid-maintenance, the wait holds the service, still marked paused, until maintenance ends.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task DelayEndsDuringMaintenance_TheServiceStaysPausedUntilMaintenanceEnds()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForDelayAsync(TimeSpan.FromSeconds(2), ThrottleDescription, TestContext.Current.CancellationToken);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                await Task.Delay(TimeSpan.FromSeconds(3.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");
                Assert.True(IsMarkedPaused(stateMachine), "The service stopped counting as paused during maintenance.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await AssertEndsAsync(wait, "The delay after maintenance");
                Assert.False(IsMarkedPaused(stateMachine));
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// A new maintenance request resets every service's mark (StateMachine2.SetStateReason). A service still in its delay
        /// must count as paused again, rather than hold the new run.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetWhileDelaying_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var wait = awaiter.WaitForDelayAsync(LongDelay, ScheduledStartDescription, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                // As SetStateReason does for every service when a new maintenance run asks the services to pause.
                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

                Assert.True(restored, "The service's mark was not restored after a reset.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A new maintenance request while the service is held after its delay ended (back-to-back runs) resets its mark; the
        /// service, still held, must count as paused again.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AMarkResetWhileHeld_IsRestored()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForDelayAsync(TimeSpan.FromSeconds(1.5), ThrottleDescription, TestContext.Current.CancellationToken);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");

                // As SetStateReason does for every service when a new maintenance run asks the services to pause.
                stateMachine.UpdateServicePauseStatus(ServiceName, false);
                var restored = await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout);

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await AssertEndsAsync(wait, "The delay after maintenance");
                Assert.True(restored, "The service's mark was not restored after a reset while it was held.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// A stop while the service is paused in its delay ends the wait at once with an <see cref="OperationCanceledException"/>,
        /// as the bare delay's stop did, and clears the mark.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWhilePaused_EndsTheWaitWithACancellationAndClearsTheMark()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, ScheduledStartDescription, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");

                await waitTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A stop while the service is held after its delay ended mid-maintenance ends the wait at once with an
        /// <see cref="OperationCanceledException"/> and clears the mark.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWhileHeld_EndsTheWaitWithACancellationAndClearsTheMark()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            using var waitTokenSource = CreateWaitTokenSource();
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForDelayAsync(TimeSpan.FromSeconds(1.5), ThrottleDescription, waitTokenSource.Token);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The wait let the service go back to work during maintenance.");

                await waitTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine), "The mark stayed after the wait was stopped.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Without maintenance, a stop ends the delay at once with an <see cref="OperationCanceledException"/>, as the bare
        /// delay's stop did, and the service is never marked.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task AStopWithoutMaintenance_EndsTheWaitWithACancellationAtOnce()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, ThrottleDescription, waitTokenSource.Token);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);
                Assert.False(wait.IsCompleted, "The delay ended early.");

                await waitTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));
                Assert.False(IsMarkedPaused(stateMachine));
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// Without maintenance, the delay lasts its full length and ends on time: the checks for maintenance neither cut it
        /// short nor lengthen it, and the service is never marked.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task WithoutMaintenance_TheDelayEndsOnTimeAndNeverMarksTheService()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var delay = TimeSpan.FromSeconds(2.5);
            var markedDuringTheDelay = false;

            var stopwatch = Stopwatch.StartNew();
            var wait = awaiter.WaitForDelayAsync(delay, ScheduledStartDescription, TestContext.Current.CancellationToken);
            while (!wait.IsCompleted && stopwatch.Elapsed < MarkTimeout)
            {
                markedDuringTheDelay |= IsMarkedPaused(stateMachine) || awaiter.ServiceIsPausedForDatabaseMaintenance;
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            await AssertEndsAsync(wait, "The delay");
            stopwatch.Stop();

            // Task.Delay's timer runs on the system's coarse clock (about 15.6 ms ticks on Windows), so by the high-resolution
            // stopwatch it can end a fraction of a millisecond early (seen: 2499.6 ms for 2500). A delay cut short by a
            // maintenance check would end hundreds of milliseconds early, so a small early tolerance keeps the test's point.
            var earlyTolerance = TimeSpan.FromMilliseconds(20);
            Assert.True(stopwatch.Elapsed >= delay - earlyTolerance, $"The delay ended after {stopwatch.Elapsed.TotalMilliseconds:0.0} ms, more than {earlyTolerance.TotalMilliseconds:0} ms before its {delay.TotalMilliseconds:0} ms.");
            // The delay's end is seen here within about 50 ms; the rest is a margin for a busy machine.
            Assert.True(stopwatch.Elapsed < delay + TimeSpan.FromSeconds(1), $"The delay ended after {stopwatch.Elapsed.TotalMilliseconds:0} ms, {(stopwatch.Elapsed - delay).TotalMilliseconds:0} ms late.");
            Assert.False(markedDuringTheDelay, "The service was marked paused with no maintenance in progress.");
        }

        /// <summary>
        /// A delay shorter than the awaiter's first check interval, during maintenance, ends on time and leaves the service
        /// unmarked and not held: the service then pauses at its loop's maintenance wait, as before.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task DuringMaintenance_AShortDelay_IsNeitherMarkedNorHeld()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                var stopwatch = Stopwatch.StartNew();
                await AssertEndsAsync(awaiter.WaitForDelayAsync(TimeSpan.FromMilliseconds(300), ThrottleDescription, TestContext.Current.CancellationToken), "The short delay");
                stopwatch.Stop();

                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"The short delay ended after {stopwatch.Elapsed.TotalMilliseconds:0} ms: it was held.");
                Assert.False(IsMarkedPaused(stateMachine), "A delay shorter than the first check interval marked the service.");
                Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// Captures what the awaiter logs about this test's service. Every awaiter logs through the same class logger, so the
        /// lines are filtered by the service's name; the tests in this class run one at a time, and no other test class uses
        /// this service's awaiter.
        /// </summary>
        static LogLineCapture CaptureAwaiterLog() => new(typeof(BackgroundServiceAwaiter<>));

        static int Count(LogLineCapture capture, string levelAndMessage) =>
            capture.Lines.Count(line => line == levelAndMessage);

        static string PausingLine(string description) => "INFO|******** PAUSING SERVICE: " + ServiceName + " for database maintenance while it waits " + description + ".";
        static string StillWaitingLine(string description) => "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance. It is still waiting " + description + ".";
        const string ResumingLine = "INFO|******** RESUMING SERVICE: " + ServiceName + " after database maintenance.";
        static string CancellationLine(string description) => "WARN|******** CANCELLATION REQUESTED while " + ServiceName + " is paused for database maintenance after or during its wait " + description + ".";

        /// <summary>
        /// Maintenance starts and ends during a long delay: one PAUSING line and one line saying the service resumed but still
        /// waits, each naming the wait as the caller described it.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(Descriptions))]
        public async Task Log_MaintenanceStartsAndEndsWhileDelaying_OnePausingAndOneStillWaitingLine(string description)
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, description, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Assert.True(await BecomesTrueWithinAsync(() => !IsMarkedPaused(stateMachine), MarkTimeout), "The mark stayed after maintenance ended.");
                await Task.Delay(TimeSpan.FromSeconds(1.5), TestContext.Current.CancellationToken);

                Assert.Equal(1, Count(capture, PausingLine(description)));
                Assert.Equal(1, Count(capture, StillWaitingLine(description)));
                Assert.Equal(0, Count(capture, ResumingLine) + Count(capture, CancellationLine(description)));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// The delay ends during maintenance and the service is held until maintenance ends: one PAUSING line and one
        /// RESUMING line.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(Descriptions))]
        public async Task Log_HeldUntilMaintenanceEnds_OnePausingAndOneResumingLine(string description)
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine, ShortMaintenanceCheckInterval);
            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var wait = awaiter.WaitForDelayAsync(TimeSpan.FromSeconds(1.5), description, TestContext.Current.CancellationToken);
            try
            {
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await AssertEndsAsync(wait, "The delay after maintenance");

                Assert.Equal(1, Count(capture, PausingLine(description)));
                Assert.Equal(1, Count(capture, ResumingLine));
                Assert.Equal(0, Count(capture, StillWaitingLine(description)) + Count(capture, CancellationLine(description)));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }

        /// <summary>
        /// A stop while the service counts as paused: a cancellation warning, and no RESUMING line, since maintenance is still
        /// running.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(Descriptions))]
        public async Task Log_AStopWhilePaused_LogsTheCancellationWarningNotResuming(string description)
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var waitTokenSource = CreateWaitTokenSource();
            var wait = awaiter.WaitForDelayAsync(LongDelay, description, waitTokenSource.Token);
            try
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(() => IsMarkedPaused(stateMachine), MarkTimeout), "The service was not marked paused.");
                await waitTokenSource.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(StopTimeout, TestContext.Current.CancellationToken));

                Assert.Equal(1, Count(capture, PausingLine(description)));
                Assert.Equal(1, Count(capture, CancellationLine(description)));
                Assert.Equal(0, Count(capture, ResumingLine) + Count(capture, StillWaitingLine(description)));
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await StopAsync(waitTokenSource, wait);
            }
        }

        /// <summary>
        /// A delay with no maintenance logs nothing.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Log_WithoutMaintenance_NothingIsLogged()
        {
            using var capture = CaptureAwaiterLog();
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);

            await AssertEndsAsync(awaiter.WaitForDelayAsync(TimeSpan.FromSeconds(2.5), ScheduledStartDescription, TestContext.Current.CancellationToken), "The delay");

            Assert.DoesNotContain(capture.Lines, line => line.Contains(ServiceName, StringComparison.Ordinal));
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
