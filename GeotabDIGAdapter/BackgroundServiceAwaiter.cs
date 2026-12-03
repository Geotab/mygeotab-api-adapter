using MyGeotabAPIAdapter.Database.Models;
using NLog;
using System.Runtime.ExceptionServices;

namespace GeotabDIGAdapter
{
    /// <summary>
    /// A class that handles waiting for various reasons on behalf of a <see cref="BackgroundService"/>.
    /// </summary>
    class BackgroundServiceAwaiter<T> : IBackgroundServiceAwaiter<T> where T : BackgroundService
    {
        const int DatabaseMaintenanceCheckIntervalMilliseconds = 5000;
        const int StateMachineCheckIntervalMilliseconds = 1000;
        const int DIGCallFirstMaintenanceCheckDelayMilliseconds = 5000;

        readonly IPrerequisiteServiceChecker<DbGdaOServiceTracking> prerequisiteServiceChecker;
        readonly IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// How the log lines of <see cref="WaitForMyAdminCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/> describe a wait for a call to MyAdmin.
        /// </summary>
        const string MyAdminWaitDescription = "for MyAdmin";

        /// <summary>
        /// How the log lines of <see cref="WaitForDIGCallAsync{TResult}(Func{Task{TResult}}, CancellationToken, bool)"/> describe a wait for a call to the DIG API.
        /// </summary>
        const string DIGCallWaitDescription = "for the DIG API";

        /// <summary>
        /// How the log lines of the prerequisite waits describe a wait for the service's prerequisite services.
        /// </summary>
        const string PrerequisiteServicesWaitDescription = "for prerequisite services";

        // The state of the wait that counts as paused (a call to MyAdmin or the DIG API, or a wait for prerequisite services)
        // that WaitAsPausedDuringDatabaseMaintenanceCoreAsync is running, which WriteDuringMyAdminCallAsync reads too. There is
        // one awaiter per service, and a service runs one such wait at a time. Every read and change of these fields that
        // decides whether the service counts as paused, or whether a write may start, is made under pausableWaitLock.
        readonly object pausableWaitLock = new();
        bool pausableWaitIsRunning;
        bool pausableWaitAllowsGatedWrites;
        bool pausableWaitCountsAsPaused;
        bool pausableWaitWriteIsInProgress;

        /// <inheritdoc/>
        public bool ServiceIsPausedForDatabaseMaintenance { get; private set; }

        /// <summary>
        /// How long a call to MyAdmin, or a wait for prerequisite services, runs before the service can count as paused for
        /// database maintenance; how often any wait that counts as paused checks for maintenance after its first check; and how
        /// often the write gate checks whether maintenance has ended. Settable for tests.
        /// </summary>
        internal TimeSpan PausableWaitMaintenanceCheckInterval { get; set; } = TimeSpan.FromMilliseconds(StateMachineCheckIntervalMilliseconds);

        /// <summary>
        /// How long a call to the DIG API runs before the service can count as paused for database maintenance. Longer than for
        /// a call to MyAdmin, because a service that counted as paused is held after the call until maintenance ends: a healthy
        /// post of telemetry ends well within this, so DIG's answer is recorded at once, as it would be without maintenance, and
        /// the service pauses at its next maintenance wait instead. Only a slow call, or one in the DIG API helper's retries,
        /// counts as paused. Settable for tests.
        /// </summary>
        internal TimeSpan DIGCallFirstMaintenanceCheckDelay { get; set; } = TimeSpan.FromMilliseconds(DIGCallFirstMaintenanceCheckDelayMilliseconds);

        /// <inheritdoc/>
        public string ServiceName => typeof(T).Name;

        /// <summary>
        /// Initializes a new instance of the <see cref="BackgroundServiceAwaiter{T}"/> class.
        /// </summary>
        public BackgroundServiceAwaiter(IPrerequisiteServiceChecker<DbGdaOServiceTracking> prerequisiteServiceChecker, IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine)
        {
            this.prerequisiteServiceChecker = prerequisiteServiceChecker;
            this.stateMachine = stateMachine;
        }

        /// <summary>
        /// Indicates whether connectivity is lost in a way that should pause this service.
        /// <para>
        /// Deliberately narrower than "the state machine is Waiting". MyAdminNotAvailable and DIGNotAvailable
        /// are excluded on purpose: neither stops a service from draining its queues, and pausing on them would
        /// turn a MyAdmin outage into a telemetry outage. The Orchestrator owns recovering from those two.
        /// </para>
        /// </summary>
        bool IsConnectivityLost()
        {
            return stateMachine.CurrentState == State.Waiting && (stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable));
        }

        /// <summary>
        /// Indicates whether database maintenance is in progress.
        /// </summary>
        bool IsDatabaseMaintenanceInProgress()
        {
            return stateMachine.CurrentState == State.Waiting && stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseMaintenance);
        }

        /// <inheritdoc/>
        public async Task WaitForConfiguredIntervalAsync(TimeSpan delayTimeSpan, DelayIntervalType intervalType, CancellationToken cancellationToken)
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
                // Exit the delay early only for a state the service will actually act on. Breaking out on any
                // Waiting reason meant abandoning the delay for reasons that do not pause the service - see
                // IsConnectivityLost - so it immediately looped round and abandoned the next delay too,
                // spinning at zero delay with one log line per pass for as long as the reason stayed active.
                if (cancellationToken.IsCancellationRequested || IsConnectivityLost() || IsDatabaseMaintenanceInProgress())
                {
                    logger.Info($"{ServiceName} exiting {intervalTypeString} interval delay early due to state change or cancellation.");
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

                    while (IsConnectivityLost())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await Task.Delay(StateMachineCheckIntervalMilliseconds, cancellationToken);
                    }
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
                    // Report the pause to the state machine, not just to this instance. The service that
                    // requested the pause waits on GetServicesNotYetPausedForDbMaintenance, so a service that
                    // pauses without saying so is indistinguishable from one that ignored the request: the
                    // handshake could never complete and every maintenance run would time out and be skipped.
                    stateMachine.UpdateServicePauseStatus(ServiceName, true);
                    ServiceIsPausedForDatabaseMaintenance = true;
                    logger.Info($"******** PAUSING SERVICE: {ServiceName} for database maintenance.");

                    while (IsDatabaseMaintenanceInProgress())
                    {
                        // Confirmed again at every check, having just seen that maintenance is still in progress - not only on
                        // entering the pause. Each new pause request resets every service's status to "not paused", and one
                        // that follows the last so closely that this service never saw the release in between - as when
                        // Level 2 pauses for its offline rebuilds straight after partition management and retention - would
                        // otherwise wait out its whole timeout for a confirmation this service had no reason to send again.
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
        public async Task<TResult> WaitForMyAdminCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false)
        {
            TResult result = default!;
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(async () => { result = await call(); }, MyAdminWaitDescription, holdAfterFailure, PausableWaitMaintenanceCheckInterval, allowsGatedWrites: true, cancellationToken);
            return result;
        }

        /// <inheritdoc/>
        public async Task<TResult> WaitForDIGCallAsync<TResult>(Func<Task<TResult>> call, CancellationToken cancellationToken, bool holdAfterFailure = false)
        {
            // No write gate: the DIG API helper has no access to the adapter database, so nothing is written during the call.
            TResult result = default!;
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(async () => { result = await call(); }, DIGCallWaitDescription, holdAfterFailure, DIGCallFirstMaintenanceCheckDelay, allowsGatedWrites: false, cancellationToken);
            return result;
        }

        /// <inheritdoc/>
        public async Task WriteDuringMyAdminCallAsync(Func<Task> write, CancellationToken cancellationToken, bool writeIfStopped = false)
        {
            lock (pausableWaitLock)
            {
                // A call to the DIG API, or a wait for prerequisite services, writes nothing, so the gate is not open to it.
                if (pausableWaitIsRunning == false || pausableWaitAllowsGatedWrites == false)
                {
                    throw new InvalidOperationException($"{ServiceName} wrote to the adapter database through the MyAdmin call's write gate with no call to MyAdmin running. The gate is only for a write inside a call that {nameof(WaitForMyAdminCallAsync)} runs.");
                }
            }

            while (true)
            {
                lock (pausableWaitLock)
                {
                    var stopped = cancellationToken.IsCancellationRequested;
                    if (stopped && writeIfStopped == false)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    if (stopped || IsDatabaseMaintenanceInProgress() == false)
                    {
                        // The write starts now. The service must not count as paused while it runs: if it still does (the
                        // call's next check would have seen that maintenance ended, or a stop ended the call's checks), it stops
                        // counting as paused first.
                        if (pausableWaitCountsAsPaused == true)
                        {
                            pausableWaitCountsAsPaused = false;
                            stateMachine.UpdateServicePauseStatus(ServiceName, false);
                            ServiceIsPausedForDatabaseMaintenance = false;
                            logger.Info($"******** RESUMING SERVICE: {ServiceName} after database maintenance. It is still waiting {MyAdminWaitDescription}.");
                        }
                        pausableWaitWriteIsInProgress = true;
                        break;
                    }
                    // Maintenance is in progress: the write waits, and the call's checks count the service as paused meanwhile.
                }

                try
                {
                    await Task.Delay(PausableWaitMaintenanceCheckInterval, cancellationToken);
                }
                catch (OperationCanceledException) when (writeIfStopped == true && cancellationToken.IsCancellationRequested)
                {
                    // A stop, for a write that runs anyway: the next pass starts it.
                }
            }

            try
            {
                await write();
            }
            finally
            {
                lock (pausableWaitLock)
                {
                    pausableWaitWriteIsInProgress = false;
                }
            }
        }

        /// <summary>
        /// Runs a wait that counts the service as paused for database maintenance whenever maintenance is in progress while
        /// the wait goes on and no write through <see cref="WriteDuringMyAdminCallAsync"/> is in progress: a call to MyAdmin,
        /// during which the service writes to the adapter database only through that gate; a call to the DIG API; or a wait
        /// for prerequisite services. Neither of the last two writes anything, so the gate is not open to them.
        /// </summary>
        /// <remarks>
        /// The same core as the MyGeotab API Adapter's waits that count as paused, with a write gate. The MyAdmin and DIG API
        /// helpers retry a call that fails in most ways for as long as that goes on, and a service waits for its prerequisite
        /// services for as long as they take; the service is inside that wait the whole time: without this, maintenance would
        /// wait for the service until its time limit, and abandon its run.
        /// <para>
        /// The first check for maintenance comes only after <paramref name="firstCheckDelay"/>, so that a wait that ends that
        /// soon adds no delay, and the service pauses at its loop's maintenance wait as usual. After that, the service checks
        /// every <see cref="PausableWaitMaintenanceCheckInterval"/>, and its pause status is set again at every check while
        /// maintenance is in progress, because each new maintenance request resets every service's status, and cleared when
        /// maintenance ends while the wait goes on.
        /// </para>
        /// <para>
        /// Once maintenance has counted the service as paused, the service stays paused until maintenance ends, even if the
        /// wait ends first: after a wait that returned, always; after one that failed, only with
        /// <paramref name="holdAfterFailure"/>, and the exception is then passed on as it was thrown, with its original stack
        /// trace. Without it, an exception ends this method at once, and the service's pause status is cleared. A stop ends
        /// the hold at once with an <see cref="OperationCanceledException"/>, and the status is cleared then too. The wait
        /// itself is awaited, never abandoned: the helpers' calls and the prerequisite checks take the stop token themselves.
        /// </para>
        /// </remarks>
        /// <param name="startWait">Starts the wait.</param>
        /// <param name="waitDescription">How the log lines describe the wait, such as "for MyAdmin".</param>
        /// <param name="holdAfterFailure">Whether the service, if it has counted as paused, stays paused until maintenance ends after the wait fails, before the failure is passed on.</param>
        /// <param name="firstCheckDelay">How long the wait runs before the service can count as paused.</param>
        /// <param name="allowsGatedWrites">Whether the wait may write through <see cref="WriteDuringMyAdminCallAsync"/>: only a call to MyAdmin does.</param>
        /// <param name="cancellationToken">The stop token.</param>
        async Task WaitAsPausedDuringDatabaseMaintenanceCoreAsync(Func<Task> startWait, string waitDescription, bool holdAfterFailure, TimeSpan firstCheckDelay, bool allowsGatedWrites, CancellationToken cancellationToken)
        {
            var ownsWaitState = false;
            var waitEnded = false;
            try
            {
                // Set and the wait started inside this try, so that the finally below clears the state whatever happens,
                // even if starting the wait throws.
                lock (pausableWaitLock)
                {
                    if (pausableWaitIsRunning == true)
                    {
                        throw new InvalidOperationException($"{ServiceName} started a wait {waitDescription} that counts as paused for database maintenance while another was running. A service runs one such wait at a time.");
                    }
                    pausableWaitIsRunning = true;
                    pausableWaitAllowsGatedWrites = allowsGatedWrites;
                    ownsWaitState = true;
                }
                var wait = startWait();

                var checkDelay = firstCheckDelay;
                while (true)
                {
                    // Task.WhenAny doesn't throw: the wait's own result, or its cancellation, is observed below.
                    await Task.WhenAny(wait, Task.Delay(checkDelay, cancellationToken));
                    if (wait.IsCompleted || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    checkDelay = PausableWaitMaintenanceCheckInterval;

                    lock (pausableWaitLock)
                    {
                        if (IsDatabaseMaintenanceInProgress())
                        {
                            // A write in progress through the gate keeps the service from counting as paused: the next check
                            // tries again.
                            if (pausableWaitWriteIsInProgress == false)
                            {
                                stateMachine.UpdateServicePauseStatus(ServiceName, true);
                                if (pausableWaitCountsAsPaused == false)
                                {
                                    pausableWaitCountsAsPaused = true;
                                    ServiceIsPausedForDatabaseMaintenance = true;
                                    logger.Info($"******** PAUSING SERVICE: {ServiceName} for database maintenance while it waits {waitDescription}.");
                                }
                            }
                        }
                        else if (pausableWaitCountsAsPaused == true)
                        {
                            pausableWaitCountsAsPaused = false;
                            stateMachine.UpdateServicePauseStatus(ServiceName, false);
                            ServiceIsPausedForDatabaseMaintenance = false;
                            logger.Info($"******** RESUMING SERVICE: {ServiceName} after database maintenance. It is still waiting {waitDescription}.");
                        }
                    }
                }

                ExceptionDispatchInfo? waitFailure = null;
                try
                {
                    await wait;
                }
                catch (Exception exception) when (holdAfterFailure == true && pausableWaitCountsAsPaused == true)
                {
                    // Captured, not wrapped, so that the caller sees the exception as the wait threw it, stack trace included.
                    waitFailure = ExceptionDispatchInfo.Capture(exception);
                    if (IsDatabaseMaintenanceInProgress())
                    {
                        logger.Warn($"******** {ServiceName}'s wait {waitDescription} failed ({exception.GetType().Name}: {exception.Message}). It stays paused for database maintenance until maintenance ends before it handles the failure.");
                    }
                }

                // The wait has ended, so no write through the gate can start: the hold needs no lock.
                while (pausableWaitCountsAsPaused == true && IsDatabaseMaintenanceInProgress())
                {
                    stateMachine.UpdateServicePauseStatus(ServiceName, true);
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(DatabaseMaintenanceCheckIntervalMilliseconds, cancellationToken);
                }
                // Set before a held failure is passed on too: the hold has ended with maintenance, and is logged as such.
                waitEnded = true;
                waitFailure?.Throw();
            }
            finally
            {
                if (ownsWaitState == true)
                {
                    lock (pausableWaitLock)
                    {
                        if (pausableWaitCountsAsPaused == true)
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
                        pausableWaitCountsAsPaused = false;
                        pausableWaitWriteIsInProgress = false;
                        pausableWaitAllowsGatedWrites = false;
                        pausableWaitIsRunning = false;
                    }
                }
            }
        }

        /// <inheritdoc/>
        public async Task WaitForPrerequisiteServicesIfNeededAsync(List<DIGAdapterService> prerequisiteServices, CancellationToken cancellationToken)
        {
            // Through the core, so that a service waiting for its prerequisite services counts as paused during maintenance, as
            // the MyGeotab API Adapter's do. The checks only read, and every caller reaches its maintenance wait before its next
            // write, so a failure needs no hold.
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(() => prerequisiteServiceChecker.WaitForPrerequisiteServicesIfNeededAsync(ServiceName, prerequisiteServices, cancellationToken),
                PrerequisiteServicesWaitDescription, holdAfterFailure: false, PausableWaitMaintenanceCheckInterval, allowsGatedWrites: false, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task WaitForPrerequisiteServiceToProcessEntitiesAsync(DIGAdapterService prerequisiteService, CancellationToken cancellationToken)
        {
            // Through the core, for the same reasons as WaitForPrerequisiteServicesIfNeededAsync.
            await WaitAsPausedDuringDatabaseMaintenanceCoreAsync(() => prerequisiteServiceChecker.WaitForPrerequisiteServiceToProcessEntitiesAsync(ServiceName, prerequisiteService, cancellationToken),
                PrerequisiteServicesWaitDescription, holdAfterFailure: false, PausableWaitMaintenanceCheckInterval, allowsGatedWrites: false, cancellationToken);
        }
    }
}
