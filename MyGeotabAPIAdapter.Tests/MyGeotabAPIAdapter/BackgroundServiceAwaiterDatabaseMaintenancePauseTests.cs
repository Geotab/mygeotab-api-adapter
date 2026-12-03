using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how a service paused by <see cref="BackgroundServiceAwaiter{T}.WaitForDatabaseMaintenanceCompletionIfNeededAsync"/>
    /// reports its pause to a real <see cref="StateMachine2{T}"/>, which <see cref="DatabaseMaintenanceService2"/> reads through
    /// <see cref="IStateMachine2{T}.GetServicesNotYetPausedForDbMaintenance"/> before it starts work.
    /// <para>
    /// Each pause request resets every service's pause status to "not paused". A service that is already paused when that
    /// reset lands, and stays paused, must still be reported as paused; otherwise the maintenance service waits out its whole
    /// limit for it and skips its work. The reset can land after the mark in two ways: within the request that paused the
    /// service, because the state changes to Waiting before the reset runs, so a service can see the request and mark itself
    /// paused in between; and when a new request follows the release of an earlier one so closely that a service still paused
    /// by the earlier one never sees the release.
    /// </para>
    /// </summary>
    public class BackgroundServiceAwaiterDatabaseMaintenancePauseTests
    {
        // The awaiter checks whether maintenance is still in progress every 5 seconds. A service whose mark was reset must be
        // reported as paused again by its next check; the extra time allows for a loaded machine.
        static readonly TimeSpan RemarkDeadline = TimeSpan.FromSeconds(9);

        // The service the pause was seen to miss in a live run; any service that pauses for database maintenance would do.
        const string ServiceName = nameof(DiagnosticProcessor2);

        /// <summary>
        /// Builds a real state machine with the one service registered, taking part in database maintenance pauses, and the
        /// application initialized, so that only the maintenance pause can put it in the Waiting state.
        /// </summary>
        static StateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine()
        {
            var stateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(),
                new List<ServiceOptions> { new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true } });
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        static BackgroundServiceAwaiter<DiagnosticProcessor2> CreateAwaiter(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            new(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), stateMachine);

        static bool IsReportedPaused(IStateMachine2<DbMyGeotabVersionInfo2> stateMachine) =>
            stateMachine.GetServicesNotYetPausedForDbMaintenance() == string.Empty;

        /// <summary>
        /// Polls <paramref name="condition"/> until it holds or <paramref name="timeout"/> passes, and says whether it held.
        /// </summary>
        static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(50, cancellationToken);
            }
            return condition();
        }

        /// <summary>
        /// The reset of the request that paused the service lands after the service marked itself paused. A second
        /// activation while maintenance is already active runs the same reset with the service already marked, which is the
        /// order a service that sees the Waiting state before the reset runs produces. The service stays paused throughout,
        /// so it must be reported as paused again by its next check.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenTheResetLandsAfterThePausedServiceMarkedItself_ItIsReportedPausedAgainByItsNextCheck()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var cancellationToken = cancellationTokenSource.Token;

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");

                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.False(IsReportedPaused(stateMachine), "The reset did not run, so the test proves nothing.");

                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), RemarkDeadline, cancellationToken),
                    $"The service was still paused but still listed as not yet paused {RemarkDeadline} after the reset: {stateMachine.GetServicesNotYetPausedForDbMaintenance()}.");
                Assert.False(pauseTask.IsCompleted, "The service left the pause while maintenance was still in progress.");
                Assert.True(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
        }

        /// <summary>
        /// A new request follows the release of the previous one so closely that the paused service never sees the release
        /// (as when Level 2 asks for its pause straight after the periodic partition run releases its own). The service never
        /// resumed, so it is paused for the new request too and must be reported as paused by its next check.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenANewRequestFollowsTheReleaseBeforeThePausedServiceSeesIt_ItIsReportedPausedByItsNextCheck()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var cancellationToken = cancellationTokenSource.Token;

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");

                // Released and requested again within microseconds: well inside the awaiter's 5-second wait between checks.
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.False(IsReportedPaused(stateMachine), "The reset did not run, so the test proves nothing.");

                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), RemarkDeadline, cancellationToken),
                    $"The service was still paused but still listed as not yet paused {RemarkDeadline} after the new request: {stateMachine.GetServicesNotYetPausedForDbMaintenance()}.");
                Assert.False(pauseTask.IsCompleted, "The service left the pause, so it did not stay paused across the two requests as the test intends.");
                Assert.True(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }
        }

        /// <summary>
        /// A service that saw the release and resumed has not paused for the next request until it comes back to the awaiter.
        /// The awaiter clears the service's mark itself as it leaves the pause, before any new request, and the confirmation
        /// at each check happens only inside the pause, so the next request finds the service not yet paused.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenTheServiceSawTheReleaseAndResumed_ItIsNotReportedPausedForTheNextRequest()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var cancellationToken = TestContext.Current.CancellationToken;

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            // Cleared by the awaiter on leaving, not by a later request's reset: no request has been made since the release.
            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            Assert.Equal(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance());

            stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
            try
            {
                Assert.Equal(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance());
            }
            finally
            {
                stateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
            }
        }
    }
}
