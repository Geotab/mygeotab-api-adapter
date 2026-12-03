using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// The publisher's half of the adapter's maintenance handshake, and the lease's heartbeat, in one loop: a hung loop
    /// stops both, so a hung publisher can't hold up the adapter's maintenance. Every <see cref="PollSeconds"/> a tick
    /// reads the lease and the adapter's request. While a request is active the read gate is closed, and once no read is
    /// open the request is acknowledged, each refresh included. A read still open <see cref="AckDeadlineSeconds"/> after
    /// the gate closed sets the lease's overdue flag, so the adapter stops waiting while the heartbeat carries on. The gate
    /// opens when the request is released or abandoned. The heartbeat is written at the end of a tick, so it goes stale,
    /// and the adapter stops waiting, when ticks keep failing. A lost lease stops the publisher at once.
    /// </summary>
    public sealed class MaintenanceCoordinator : IAsyncDisposable
    {
        /// <summary>
        /// How often a tick runs, in seconds.
        /// </summary>
        public const int PollSeconds = 5;

        /// <summary>
        /// How often the heartbeat is renewed, in seconds.
        /// </summary>
        public const int HeartbeatSeconds = 30;

        /// <summary>
        /// How long after the gate closed a read may stay open before the acknowledgement is overdue, in seconds.
        /// </summary>
        public const int AckDeadlineSeconds = 60;

        /// <summary>
        /// How often a tick that keeps failing is logged again, in seconds.
        /// </summary>
        internal const int FailureLogIntervalSeconds = 60;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherLeaseStore store;
        readonly Guid leaseId;
        readonly ReadGate gate;
        readonly IPublisherStopper stopper;
        readonly TimeProvider timeProvider;
        readonly CancellationTokenSource loopStopTokenSource = new();
        Task? loop;
        long lastHeartbeatTimestamp;
        long gateClosedTimestamp;
        Guid? pausedForRequestId;
        Guid? lastAcknowledgedRequestId;
        bool leaseLost;
        long? failingSinceTimestamp;
        long lastFailureLogTimestamp;
        int failedTicks;

        /// <summary>
        /// Initializes a new instance of the <see cref="MaintenanceCoordinator"/> class, just after the lease was taken.
        /// </summary>
        public MaintenanceCoordinator(IPublisherLeaseStore store, Guid leaseId, ReadGate gate, IPublisherStopper stopper, TimeProvider timeProvider)
        {
            this.store = store;
            this.leaseId = leaseId;
            this.gate = gate;
            this.stopper = stopper;
            this.timeProvider = timeProvider;
            // The take wrote the first heartbeat.
            lastHeartbeatTimestamp = timeProvider.GetTimestamp();
        }

        /// <summary>
        /// Runs the first tick, so a publisher starting while a request is active starts paused, then starts the loop.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await TickSafelyAsync(cancellationToken);
            loop = RunAsync(loopStopTokenSource.Token);
        }

        /// <summary>
        /// Ends the loop, waiting for a tick in flight.
        /// </summary>
        public async Task StopAsync()
        {
            try
            {
                await loopStopTokenSource.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed, so already stopped.
            }
            if (loop != null)
            {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is this coordinator's own, started by StartAsync.
                await loop;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            loopStopTokenSource.Dispose();
        }

        async Task RunAsync(CancellationToken stopToken)
        {
            while (leaseLost == false)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(PollSeconds), timeProvider, stopToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                await TickSafelyAsync(stopToken);
            }
        }

        async Task TickSafelyAsync(CancellationToken cancellationToken)
        {
            try
            {
                await TickAsync(cancellationToken);
                if (failingSinceTimestamp != null)
                {
                    logger.Info($"The maintenance coordinator's tick succeeded after {failedTicks.ToString(CultureInfo.InvariantCulture)} failed attempt(s).");
                    failingSinceTimestamp = null;
                    failedTicks = 0;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Stopping.
            }
            catch (Exception exception)
            {
                failedTicks++;
                var now = timeProvider.GetTimestamp();
                if (failingSinceTimestamp is not long failingSince)
                {
                    failingSinceTimestamp = now;
                    lastFailureLogTimestamp = now;
                    logger.Error(exception, $"The maintenance coordinator's tick failed: {PublisherErrorClassifier.Describe(exception)} It tries again every {PollSeconds.ToString(CultureInfo.InvariantCulture)} seconds; the read gate stays {(gate.IsOpen ? "open" : "closed")} meanwhile, and the heartbeat isn't renewed.");
                }
                else if (timeProvider.GetElapsedTime(lastFailureLogTimestamp, now) >= TimeSpan.FromSeconds(FailureLogIntervalSeconds))
                {
                    lastFailureLogTimestamp = now;
                    logger.Warn($"The maintenance coordinator's tick is still failing ({failedTicks.ToString(CultureInfo.InvariantCulture)} attempts in {((long)timeProvider.GetElapsedTime(failingSince, now).TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds): {PublisherErrorClassifier.Describe(exception)}");
                }
            }
        }

        /// <summary>
        /// One tick: read, act on the request, renew the heartbeat when it's due.
        /// </summary>
        internal async Task TickAsync(CancellationToken cancellationToken)
        {
            if (leaseLost)
            {
                return;
            }
            var state = await store.ReadCoordinatorStateAsync(leaseId, cancellationToken);
            if (state.LeaseHeld == false)
            {
                LoseLease("the lease's row names another publisher's lease");
                return;
            }

            if (state.RequestActive && state.RequestId is Guid requestId)
            {
                await PauseForAsync(state, requestId, cancellationToken);
            }
            else
            {
                await ResumeAsync(state, cancellationToken);
            }

            var heartbeatStarted = timeProvider.GetTimestamp();
            if (timeProvider.GetElapsedTime(lastHeartbeatTimestamp, heartbeatStarted) >= TimeSpan.FromSeconds(HeartbeatSeconds))
            {
                if (await store.HeartbeatAsync(leaseId, cancellationToken) == false)
                {
                    LoseLease("its heartbeat found another publisher's lease");
                    return;
                }
                lastHeartbeatTimestamp = heartbeatStarted;
            }
        }

        async Task PauseForAsync(CoordinatorState state, Guid requestId, CancellationToken cancellationToken)
        {
            if (pausedForRequestId == null)
            {
                var wasOpen = gate.IsOpen;
                gate.Close();
                gateClosedTimestamp = timeProvider.GetTimestamp();
                pausedForRequestId = requestId;
                logger.Info(wasOpen
                    ? $"Pausing reads of the adapter's tables for the adapter's {Describe(state)}."
                    : $"Starting paused: the adapter's {Describe(state)} is in progress.");
            }
            else if (pausedForRequestId != requestId)
            {
                // The deadline keeps running from when the gate closed.
                pausedForRequestId = requestId;
                logger.Info($"The adapter replaced its maintenance request: reads stay paused for its {Describe(state)}.");
            }

            var openReadCount = gate.OpenReadCount;
            if (openReadCount == 0)
            {
                if ((state.RequestAcknowledged == false || state.AckOverdue) && await store.AcknowledgeAsync(leaseId, requestId, cancellationToken))
                {
                    if (state.AckOverdue)
                    {
                        logger.Info($"Acknowledged the adapter's maintenance request {requestId} late, now that no read of the adapter's tables is open; the adapter waits for this publisher again.");
                    }
                    else if (lastAcknowledgedRequestId != requestId)
                    {
                        logger.Info($"Acknowledged the adapter's maintenance request {requestId}: no read of the adapter's tables is open.");
                    }
                    else
                    {
                        logger.Debug($"Acknowledged a refresh of the adapter's maintenance request {requestId}.");
                    }
                    lastAcknowledgedRequestId = requestId;
                }
            }
            else if (state.AckOverdue == false && timeProvider.GetElapsedTime(gateClosedTimestamp) >= TimeSpan.FromSeconds(AckDeadlineSeconds)
                && await store.SetAckOverdueAsync(leaseId, cancellationToken))
            {
                logger.Error($"{openReadCount.ToString(CultureInfo.InvariantCulture)} read(s) of the adapter's tables are still open {AckDeadlineSeconds.ToString(CultureInfo.InvariantCulture)} seconds after the adapter's maintenance request {requestId} paused them, so the publisher can't acknowledge it. It has told the adapter not to wait for it; the heartbeat carries on.");
            }
        }

        async Task ResumeAsync(CoordinatorState state, CancellationToken cancellationToken)
        {
            if (gate.IsOpen == false)
            {
                if (pausedForRequestId is Guid pausedFor)
                {
                    if (state.RequestAbandoned && state.RequestId == pausedFor)
                    {
                        logger.Warn($"The adapter's maintenance request {pausedFor} hasn't been refreshed for {PublisherLeaseStore.RequestAbandonedAfterMinutes.ToString(CultureInfo.InvariantCulture)} minutes, so the adapter stopped during its run; treating the request as abandoned and resuming reads of the adapter's tables.");
                    }
                    else
                    {
                        logger.Info($"The adapter released its maintenance request {pausedFor}; resuming reads of the adapter's tables.");
                    }
                }
                gate.Open();
                pausedForRequestId = null;
            }
            if (state.AckOverdue)
            {
                await store.ClearAckOverdueAsync(leaseId, cancellationToken);
            }
        }

        void LoseLease(string finding)
        {
            leaseLost = true;
            gate.Close();
            stopper.StopAtOnce($"The lease on the adapter database is no longer this publisher's: {finding}. Another publisher took it after this one's heartbeat went stale, so this one stops before it writes anything more.");
        }

        static string Describe(CoordinatorState state)
        {
            return $"{state.Operation ?? "maintenance"} run (request {state.RequestId}, from {state.RequestMachineName ?? "an unnamed machine"})";
        }
    }
}
