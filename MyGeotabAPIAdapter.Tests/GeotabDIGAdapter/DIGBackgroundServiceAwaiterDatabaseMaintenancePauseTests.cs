using GeotabDIGAdapter.Services;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DIGAwaiter = GeotabDIGAdapter.BackgroundServiceAwaiter<GeotabDIGAdapter.Services.DeviceSubscriptionService>;
using DIGPrerequisiteServiceChecker = GeotabDIGAdapter.IPrerequisiteServiceChecker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's twin of <see cref="BackgroundServiceAwaiterDatabaseMaintenancePauseTests"/>: how a service
    /// paused by the DIG awaiter's WaitForDatabaseMaintenanceCompletionIfNeededAsync reports its pause to a real DIG state
    /// machine, which the DIG database maintenance service reads through GetServicesNotYetPausedForDbMaintenance before it
    /// starts work.
    /// <para>
    /// Each pause request resets every service's pause status to "not paused". A service that is already paused when that
    /// reset lands, and stays paused, must still be reported as paused; otherwise the maintenance service waits out its whole
    /// limit for it. The reset can land after the mark in two ways: within the request that paused the service, and when a
    /// new request follows the release of an earlier one so closely that a service still paused by the earlier one never
    /// sees the release.
    /// </para>
    /// </summary>
    public class DIGBackgroundServiceAwaiterDatabaseMaintenancePauseTests
    {
        // The awaiter checks whether maintenance is still in progress every 5 seconds. A service whose mark was reset must be
        // reported as paused again by its next check; the extra time allows for a loaded machine.
        static readonly TimeSpan RemarkDeadline = TimeSpan.FromSeconds(9);

        // Any service that pauses for database maintenance would do.
        const string ServiceName = nameof(DeviceSubscriptionService);

        /// <summary>
        /// Builds a real DIG state machine with the one service registered, taking part in database maintenance pauses, and
        /// the application initialized, so that only the maintenance pause can put it in the Waiting state.
        /// </summary>
        static DIGStateMachine CreateStateMachine()
        {
            var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), [new ServiceOptions { ServiceName = ServiceName, PauseForDatabaseMaintenance = true }]);
            stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
            stateMachine.RegisterService(ServiceName, true);
            return stateMachine;
        }

        static DIGAwaiter CreateAwaiter(DIGStateMachine stateMachine) => new(Mock.Of<DIGPrerequisiteServiceChecker>(), stateMachine);

        static bool IsReportedPaused(DIGStateMachine stateMachine) => stateMachine.GetServicesNotYetPausedForDbMaintenance() == string.Empty;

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
        /// activation while maintenance is already active runs the same reset with the service already marked. The service
        /// stays paused throughout, so it must be reported as paused again by its next check.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenTheResetLandsAfterThePausedServiceMarkedItself_ItIsReportedPausedAgainByItsNextCheck()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var cancellationToken = cancellationTokenSource.Token;

            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");

                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.False(IsReportedPaused(stateMachine), "The reset did not run, so the test proves nothing.");

                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), RemarkDeadline, cancellationToken),
                    $"The service was still paused but still listed as not yet paused {RemarkDeadline} after the reset: {stateMachine.GetServicesNotYetPausedForDbMaintenance()}.");
                Assert.False(pauseTask.IsCompleted, "The service left the pause while maintenance was still in progress.");
                Assert.True(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }

            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
        }

        /// <summary>
        /// A new request follows the release of the previous one so closely that the paused service never sees the release.
        /// The service never resumed, so it is paused for the new request too and must be reported as paused by its next
        /// check.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenANewRequestFollowsTheReleaseBeforeThePausedServiceSeesIt_ItIsReportedPausedByItsNextCheck()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var cancellationToken = cancellationTokenSource.Token;

            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");

                // Released and requested again within microseconds: well inside the awaiter's 5-second wait between checks.
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
                Assert.False(IsReportedPaused(stateMachine), "The reset did not run, so the test proves nothing.");

                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), RemarkDeadline, cancellationToken),
                    $"The service was still paused but still listed as not yet paused {RemarkDeadline} after the new request: {stateMachine.GetServicesNotYetPausedForDbMaintenance()}.");
                Assert.False(pauseTask.IsCompleted, "The service left the pause, so it did not stay paused across the two requests as the test intends.");
                Assert.True(awaiter.ServiceIsPausedForDatabaseMaintenance);
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            }
        }

        /// <summary>
        /// A service that saw the release and resumed has not paused for the next request until it comes back to the awaiter.
        /// The awaiter clears the service's mark itself as it leaves the pause, and the confirmation at each check happens only
        /// inside the pause, so the next request finds the service not yet paused.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task WhenTheServiceSawTheReleaseAndResumed_ItIsNotReportedPausedForTheNextRequest()
        {
            var stateMachine = CreateStateMachine();
            var awaiter = CreateAwaiter(stateMachine);
            var cancellationToken = TestContext.Current.CancellationToken;

            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            var pauseTask = awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
            try
            {
                Assert.True(await WaitUntilAsync(() => IsReportedPaused(stateMachine), TimeSpan.FromSeconds(2), cancellationToken), "The service never reported its pause.");
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
                await pauseTask.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            Assert.False(awaiter.ServiceIsPausedForDatabaseMaintenance);
            Assert.Equal(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance());

            stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, true);
            try
            {
                Assert.Equal(ServiceName, stateMachine.GetServicesNotYetPausedForDbMaintenance());
            }
            finally
            {
                stateMachine.SetStateReason(DIGStateReason.AdapterDatabaseMaintenance, false);
            }
        }
    }
}
