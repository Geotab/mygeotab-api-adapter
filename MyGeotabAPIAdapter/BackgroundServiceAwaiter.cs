using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Database.Models;
using NLog;
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// A class that handles waiting for various reasons on behalf of a <see cref="BackgroundService"/>.
    /// </summary>
    class BackgroundServiceAwaiter<T> : IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        const int DatabaseMaintenanceCheckIntervalMilliseconds = 5000;
        const int StateMachineCheckIntervalMilliseconds = 1000;

        readonly IPrerequisiteServiceChecker<DbOServiceTracking2> prerequisiteServiceChecker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <inheritdoc/>
        public bool ServiceIsPausedForDatabaseMaintenance { get; private set; }

        /// <inheritdoc/>
        public string ServiceName => typeof(T).Name;

        /// <summary>
        /// Initializes a new instance of the <see cref="BackgroundServiceAwaiter<T>"/> class.
        /// </summary>
        public BackgroundServiceAwaiter(IPrerequisiteServiceChecker<DbOServiceTracking2> prerequisiteServiceChecker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine)
        {
            this.prerequisiteServiceChecker = prerequisiteServiceChecker;
            this.stateMachine = stateMachine;
        }

        /// <summary>
        /// Indicates whether connectivity is lost to either the MyGeotab API or the adapter database.
        /// </summary>
        bool IsConnectivityLost()
        {
            return stateMachine.CurrentState == State.Waiting && (stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable));
        }

        /// <summary>
        /// Indicates whether the database maintenance is in progress.
        /// </summary>
        bool IsDatabaseMaintenanceInProgress()
        {
            return stateMachine.CurrentState == State.Waiting && stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseMaintenance);
        }

        /// <inheritdoc/>
        public async Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken, Func<bool> endEarlyCondition = null, TimeSpan minimumDelayBeforeEndingEarly = default)
        {
            var intervalTypeString = intervalType.ToString().ToLower();
            var stateMachineCheckInterval = TimeSpan.FromMilliseconds(StateMachineCheckIntervalMilliseconds);
            var elapsedTimeSpan = TimeSpan.Zero;

            if (delayTimeSpan < TimeSpan.FromSeconds(30))
            {
                logger.Debug($"{ServiceName} pausing for the configured {intervalTypeString} interval ({delayTimeSpan}).");
            }
            else 
            {
                logger.Info($"{ServiceName} pausing for the configured {intervalTypeString} interval ({delayTimeSpan}).");
            }

            while (elapsedTimeSpan < delayTimeSpan)
            {
                // Exit the delay early if cancellation is requested or state changes to waiting for any reason.
                if (cancellationToken.IsCancellationRequested || stateMachine.CurrentState == State.Waiting)
                {
                    logger.Info($"{ServiceName} exiting {intervalTypeString} interval delay early due to state change or cancellation.");
                    break;
                }

                // Exit the delay early if the service's end-early condition is met, once the minimum delay before ending early has elapsed.
                if (endEarlyCondition != null && elapsedTimeSpan >= minimumDelayBeforeEndingEarly && endEarlyCondition())
                {
                    logger.Debug($"{ServiceName} ending {intervalTypeString} interval delay early: its end-early condition was met.");
                    break;
                }

                await Task.Delay(stateMachineCheckInterval, cancellationToken);
                elapsedTimeSpan += stateMachineCheckInterval;
            }
        }

        /// <inheritdoc/>
        public async Task<bool> WaitForConnectivityRestorationIfNeededAsync(CancellationToken cancellationToken)
        {
            if (IsConnectivityLost())
            {
                try
                { 
                    logger.Info($"******** PAUSING SERVICE: {ServiceName} while waiting for connectivity restoration.");

                    // A lost connection to MyGeotab leaves the adapter database up, so maintenance can start during this wait.
                    // Most callers start an iteration that writes to the adapter database as soon as this method returns, so
                    // the hold that follows a wait during which the service counted as paused is what keeps them from writing
                    // during maintenance once connectivity is back.
                    await WaitAsPausedDuringDatabaseMaintenanceAsync(async () =>
                    {
                        while (IsConnectivityLost())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await Task.Delay(StateMachineCheckIntervalMilliseconds, cancellationToken);
                        }
                    }, "for connectivity restoration", cancellationToken);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    logger.Warn($"******** CANCELLATION REQUESTED while {ServiceName} is waiting for connectivity restoration.");
                }
                finally
                {
                    logger.Info($"******** RESUMING SERVICE: {ServiceName} after connectivity restoration.");
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task WaitForDatabaseMaintenanceCompletionIfNeededAsync(CancellationToken cancellationToken)
        {
            if (IsDatabaseMaintenanceInProgress())
            {
                try
                {
                    stateMachine.UpdateServicePauseStatus(ServiceName, true);
                    ServiceIsPausedForDatabaseMaintenance = true;
                    logger.Info($"******** PAUSING SERVICE: {ServiceName} for database maintenance.");

                    while (IsDatabaseMaintenanceInProgress())
                    {
                        // Confirmed again at every check, having just seen that maintenance is still in progress - not only on
                        // entering the pause. Each new pause request resets every service's status to "not paused", after the
                        // state has changed to Waiting, so the reset can land after this service has already marked itself
                        // paused: either within the request that paused it, or in a request that follows the release of the
                        // last one so closely that this service never saw the release in between - as when Level 2 pauses for
                        // its offline rebuilds straight after the periodic partition run. Without this, the service that
                        // requested the pause would wait out its whole limit for a confirmation this service had no reason to
                        // send again, and skip its work.
                        stateMachine.UpdateServicePauseStatus(ServiceName, true);
                        cancellationToken.ThrowIfCancellationRequested();
                        await Task.Delay(DatabaseMaintenanceCheckIntervalMilliseconds, cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    logger.Warn($"******** CANCELLATION REQUESTED while {ServiceName} is paused for database maintenance.");
                }
                finally
                {
                    stateMachine.UpdateServicePauseStatus(ServiceName, false);
                    ServiceIsPausedForDatabaseMaintenance = false;
                    logger.Info($"******** RESUMING SERVICE: {ServiceName} after database maintenance.");
                }
            }
        }

        /// <inheritdoc/>
        public async Task WaitForDelayAsync(TimeSpan delay, string waitDescription, CancellationToken cancellationToken)
        {
            await WaitAsPausedDuringDatabaseMaintenanceAsync(() => Task.Delay(delay, cancellationToken), waitDescription, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<bool> WaitForMyGeotabCallAsync(Func<Task> call, CancellationToken cancellationToken, bool holdAfterFailure = false)
        {
            return await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(call, MyGeotabWaitDescription, holdAfterFailure, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<TResult> WaitForMyGeotabCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false)
        {
            TResult result = default;
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(async () => { result = await call(); }, MyGeotabWaitDescription, holdAfterFailure, cancellationToken);
            return result;
        }

        /// <inheritdoc/>
        public async Task WaitForPrerequisiteServicesIfNeededAsync(List<AdapterService> prerequisiteServices, CancellationToken cancellationToken)
        {
            await WaitAsPausedDuringDatabaseMaintenanceAsync(
                () => prerequisiteServiceChecker.WaitForPrerequisiteServicesIfNeededAsync(ServiceName, prerequisiteServices, cancellationToken), PrerequisiteWaitDescription, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task WaitForPrerequisiteServiceToProcessEntitiesAsync(AdapterService prerequisiteService, CancellationToken cancellationToken)
        {
            await WaitAsPausedDuringDatabaseMaintenanceAsync(
                () => prerequisiteServiceChecker.WaitForPrerequisiteServiceToProcessEntitiesAsync(ServiceName, prerequisiteService, cancellationToken), PrerequisiteWaitDescription, cancellationToken);
        }

        /// <summary>
        /// How the log lines of <see cref="WaitAsPausedDuringDatabaseMaintenanceAsync"/> describe both waits for prerequisite services.
        /// </summary>
        const string PrerequisiteWaitDescription = "for prerequisite services";

        /// <summary>
        /// How the log lines of <see cref="WaitAsPausedDuringDatabaseMaintenanceCoreAsync"/> describe a wait for a call to MyGeotab, for the MyGeotab call waits (<see cref="WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/> and its generic overload), which call it directly.
        /// </summary>
        const string MyGeotabWaitDescription = "for MyGeotab";

        /// <summary>
        /// How long a wait that can count as paused for database maintenance runs before the service can count as paused,
        /// and how often it checks for maintenance after that. Settable for tests.
        /// </summary>
        internal TimeSpan PausableWaitMaintenanceCheckInterval { get; set; } = TimeSpan.FromMilliseconds(StateMachineCheckIntervalMilliseconds);

        /// <summary>
        /// Runs a wait during which the service writes nothing to the adapter database, and counts the service as paused for
        /// database maintenance whenever maintenance is in progress while the wait goes on.
        /// </summary>
        /// <remarks>
        /// The waits that run through this method can each last longer than maintenance will wait for every service to pause:
        /// a wait for a prerequisite that is switched off, has never run, or is itself paused for maintenance (a service
        /// reaches the maintenance wait, <see cref="WaitForDatabaseMaintenanceCompletionIfNeededAsync"/>, only once its
        /// prerequisites are running); a wait for connectivity restoration; and a delay (<see cref="WaitForDelayAsync"/>),
        /// such as a location service's sleep until its next scheduled start, or its throttle interval; and any wait that a
        /// caller supplies directly, such as the zone-stop filter's wait, on behalf of the ExceptionEvent processor, for the
        /// Rule cache's first update, which can't come while the Rule processor is itself paused for maintenance. Maintenance
        /// would otherwise time out waiting for a service in one of them. A call to MyGeotab (<see cref="WaitForMyGeotabCallAsync(Func{Task}, CancellationToken, bool)"/>)
        /// runs through the same core, <see cref="WaitAsPausedDuringDatabaseMaintenanceCoreAsync"/>: the MyGeotab API
        /// helper retries a call that times out, or that MyGeotab answers with "service temporarily unavailable", for as long
        /// as that goes on, and the service is inside those retries the whole time.
        /// <para>
        /// The first check for maintenance comes only after <see cref="PausableWaitMaintenanceCheckInterval"/>: the
        /// prerequisite check usually reads the adapter database and finishes well within it, and a service whose wait ends
        /// that soon (one whose prerequisites are running, say) then pauses at the maintenance wait as usual, rather than
        /// here. After that, the service's pause status is set again at every check while maintenance is in progress, because
        /// each new maintenance request resets every service's status, and cleared when maintenance ends while the wait goes
        /// on.
        /// </para>
        /// <para>
        /// Once maintenance has counted the service as paused, the service stays paused until maintenance ends, even if the
        /// wait ends first. Every caller of the prerequisite waits and of the delays reaches the maintenance wait before its
        /// next write anyway; most callers of the connectivity wait don't, and write as soon as it returns, so for them the
        /// hold is what keeps maintenance's assumption true, as it is for the zone-stop filter's caller, which writes the
        /// batch it filtered as soon as the filter returns. An exception from the wait ends this method at once and clears
        /// the service's pause status, even during maintenance, as before this pause existed: the callers let it end the
        /// service's loop. A stop ends the hold at once, and ends the wait as soon as the wait observes it (a database read
        /// already running keeps its own token); the status is cleared then too.
        /// </para>
        /// <para>
        /// The checks run on the caller's flow. Unless the service has counted as paused, the method returns as soon as the
        /// wait ends: it adds no delay.
        /// </para>
        /// </remarks>
        /// <param name="startWait">Starts the wait.</param>
        /// <param name="waitDescription">What the service is waiting for, as the log lines describe the wait: "for prerequisite services", for example.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>, which the wait also observes.</param>
        public async Task WaitAsPausedDuringDatabaseMaintenanceAsync(Func<Task> startWait, string waitDescription, CancellationToken cancellationToken)
        {
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(startWait, waitDescription, false, cancellationToken);
        }

        /// <summary>
        /// The body of <see cref="WaitAsPausedDuringDatabaseMaintenanceAsync"/>, which describes the wait, with the option to
        /// stay paused after a wait that fails.
        /// </summary>
        /// <remarks>
        /// With <paramref name="holdAfterFailure"/> <c>false</c>, an exception from the wait ends this method at once, as
        /// <see cref="WaitAsPausedDuringDatabaseMaintenanceAsync"/> describes: the callers' catch blocks write nothing, and
        /// their loops reach the maintenance wait before any write, so they need no hold, and a fatal error is not delayed
        /// until maintenance ends. A caller whose handling of a failure writes to the adapter database passes <c>true</c>: if
        /// the service has counted as paused, it stays paused until maintenance ends, and the exception is then rethrown as it
        /// was thrown, with its original stack trace. A stop during that hold ends it with an
        /// <see cref="OperationCanceledException"/> instead.
        /// </remarks>
        /// <param name="startWait">Starts the wait.</param>
        /// <param name="waitDescription">What the service is waiting for, as the log lines describe the wait.</param>
        /// <param name="holdAfterFailure">Whether the service, if it has counted as paused, stays paused until maintenance ends after the wait fails, before the failure is passed on.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>, which the wait also observes.</param>
        /// <returns><c>true</c> if the service counted as paused for database maintenance when the wait ended, and so was held until maintenance ended; otherwise, <c>false</c>.</returns>
        async Task<bool> WaitAsPausedDuringDatabaseMaintenanceCoreAsync(Func<Task> startWait, string waitDescription, bool holdAfterFailure, CancellationToken cancellationToken)
        {
            var wait = startWait();
            var pausedForDatabaseMaintenance = false;
            var waitEnded = false;
            try
            {
                while (true)
                {
                    // Task.WhenAny doesn't throw: the wait's own result, or its cancellation, is observed below.
                    await Task.WhenAny(wait, Task.Delay(PausableWaitMaintenanceCheckInterval, cancellationToken));
                    if (wait.IsCompleted || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (IsDatabaseMaintenanceInProgress())
                    {
                        stateMachine.UpdateServicePauseStatus(ServiceName, true);
                        if (pausedForDatabaseMaintenance == false)
                        {
                            pausedForDatabaseMaintenance = true;
                            ServiceIsPausedForDatabaseMaintenance = true;
                            logger.Info($"******** PAUSING SERVICE: {ServiceName} for database maintenance while it waits {waitDescription}.");
                        }
                    }
                    else if (pausedForDatabaseMaintenance == true)
                    {
                        pausedForDatabaseMaintenance = false;
                        stateMachine.UpdateServicePauseStatus(ServiceName, false);
                        ServiceIsPausedForDatabaseMaintenance = false;
                        logger.Info($"******** RESUMING SERVICE: {ServiceName} after database maintenance. It is still waiting {waitDescription}.");
                    }
                }

                ExceptionDispatchInfo waitFailure = null;
                try
                {
                    await wait;
                }
                catch (Exception exception) when (holdAfterFailure == true && pausedForDatabaseMaintenance == true)
                {
                    // Captured, not wrapped, so that the caller sees the exception as the wait threw it, stack trace included.
                    waitFailure = ExceptionDispatchInfo.Capture(exception);
                    if (IsDatabaseMaintenanceInProgress())
                    {
                        logger.Warn($"******** {ServiceName}'s wait {waitDescription} failed ({exception.GetType().Name}: {exception.Message}). It stays paused for database maintenance until maintenance ends before it handles the failure.");
                    }
                }

                while (pausedForDatabaseMaintenance == true && IsDatabaseMaintenanceInProgress())
                {
                    stateMachine.UpdateServicePauseStatus(ServiceName, true);
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(DatabaseMaintenanceCheckIntervalMilliseconds, cancellationToken);
                }
                // Set before a held failure is passed on too: the hold has ended with maintenance, and is logged as such.
                waitEnded = true;
                waitFailure?.Throw();
                return pausedForDatabaseMaintenance;
            }
            finally
            {
                if (pausedForDatabaseMaintenance == true)
                {
                    stateMachine.UpdateServicePauseStatus(ServiceName, false);
                    ServiceIsPausedForDatabaseMaintenance = false;
                    if (waitEnded)
                    {
                        logger.Info($"******** RESUMING SERVICE: {ServiceName} after database maintenance.");
                    }
                    else if (cancellationToken.IsCancellationRequested)
                    {
                        logger.Warn($"******** CANCELLATION REQUESTED while {ServiceName} is paused for database maintenance after or during its wait {waitDescription}.");
                    }
                    else
                    {
                        logger.Warn($"******** {ServiceName} no longer counts as paused for database maintenance: its wait {waitDescription} failed.");
                    }
                }
            }
        }
    }
}
