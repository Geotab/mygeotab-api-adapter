#nullable enable
using MyGeotabAPIAdapter.Database;
using NLog;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// The adapter's half of the Cloud Analytics Publisher's maintenance handshake, for one maintenance run. At the start it
    /// reads whether a publisher is present and writes the request that it pause; a publisher that isn't present isn't
    /// waited for, but one that starts during the run reads the request and starts paused. From the request to the release
    /// it refreshes the request at each interval, so that the publisher can tell a long wait or run from an abandoned one.
    /// The run's wait polls <see cref="IsPublisherPausedAsync"/>, which reports the publisher paused once it acknowledges,
    /// and stops waiting for it once its heartbeat goes stale or it says its acknowledgement is overdue. At the end,
    /// <see cref="ReleaseAsync"/> stops the refreshes, awaiting any in flight, and then releases the request.
    /// <para>
    /// Every write, and every read of the publisher's state, is best effort: a failure is logged as a warning and never
    /// changes the run's outcome. A failed request write, or a failed read, ends the wait for the publisher, whose lock and
    /// statement timeouts then bound any contention; a missed release is covered by the publisher treating a request not
    /// refreshed for 10 minutes as abandoned.
    /// </para>
    /// </summary>
    internal sealed class GcapMaintenancePause
    {
        readonly IGcapMaintenanceRequestStore store;
        readonly string operation;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly CancellationTokenSource refreshStop = new();
        Guid? requestId;
        Task refreshLoop = Task.CompletedTask;
        bool released;

        /// <summary>
        /// Whether the run still waits for the publisher to acknowledge the request.
        /// </summary>
        public bool IsWaitingForPublisher { get; private set; }

        /// <summary>
        /// The machine named in the publisher's lease when it was last read, if any.
        /// </summary>
        public string? PublisherMachineName { get; private set; }

        /// <summary>
        /// The publisher's machine as a log message names it.
        /// </summary>
        public string PublisherDescription => string.IsNullOrEmpty(PublisherMachineName) ? "the Cloud Analytics Publisher" : $"the Cloud Analytics Publisher on {PublisherMachineName}";

        GcapMaintenancePause(IGcapMaintenanceRequestStore store, string operation)
        {
            this.store = store;
            this.operation = operation;
        }

        /// <summary>
        /// Begins the handshake for a run: reads whether a publisher is present, writes the request, and starts its refreshes.
        /// </summary>
        /// <param name="store">The store that reads and writes the handshake's rows.</param>
        /// <param name="operation">The run, one of <see cref="GcapMaintenanceOperation"/>'s values.</param>
        /// <param name="machineName">This copy's machine name.</param>
        /// <param name="refreshInterval">How often to refresh the request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public static async Task<GcapMaintenancePause> BeginAsync(IGcapMaintenanceRequestStore store, string operation, string machineName, TimeSpan refreshInterval, CancellationToken cancellationToken)
        {
            var pause = new GcapMaintenancePause(store, operation);
            var isPublisherPresent = false;
            try
            {
                var publisherState = await store.ReadPublisherStateAsync(null, cancellationToken);
                isPublisherPresent = publisherState.IsPresent;
                pause.PublisherMachineName = publisherState.MachineName;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pause.logger.Warn($"Could not read whether a Cloud Analytics Publisher is present before the {operation} maintenance run, so the run won't wait for one. {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                pause.requestId = await store.WriteRequestAsync(operation, machineName, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pause.logger.Warn($"Could not write the request that the Cloud Analytics Publisher pause for the {operation} maintenance run, so the run won't wait for it. {ex.GetType().Name}: {ex.Message}");
                return pause;
            }

            pause.IsWaitingForPublisher = isPublisherPresent;
            pause.refreshLoop = pause.RefreshUntilStoppedAsync(pause.requestId.Value, refreshInterval);
            if (isPublisherPresent)
            {
                pause.logger.Info($"Asked {pause.PublisherDescription} to pause for the {operation} maintenance run.");
            }
            return pause;
        }

        /// <summary>
        /// Returns whether the run may stop waiting for the publisher: it has acknowledged the request, or the run no longer
        /// waits for it (none was present, the request couldn't be written, its heartbeat went stale, it said its
        /// acknowledgement is overdue, its state couldn't be read, or <see cref="StopWaiting"/> was called).
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        public async Task<bool> IsPublisherPausedAsync(CancellationToken cancellationToken)
        {
            if (IsWaitingForPublisher == false)
            {
                return true;
            }

            GcapPublisherState publisherState;
            try
            {
                publisherState = await store.ReadPublisherStateAsync(requestId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                IsWaitingForPublisher = false;
                logger.Warn($"Could not read whether {PublisherDescription} has paused for the {operation} maintenance run, so the run no longer waits for it. {ex.GetType().Name}: {ex.Message}");
                return true;
            }

            PublisherMachineName = publisherState.MachineName ?? PublisherMachineName;
            if (publisherState.IsAcknowledged)
            {
                IsWaitingForPublisher = false;
                logger.Info($"The {operation} maintenance run's request was acknowledged by {PublisherDescription}, which has paused.");
                return true;
            }
            if (publisherState.IsPresent == false)
            {
                IsWaitingForPublisher = false;
                logger.Warn($"The {operation} maintenance run no longer waits for {PublisherDescription}: before acknowledging the request, its heartbeat stopped, or it said that it can't acknowledge in time.");
                return true;
            }
            return false;
        }

        /// <summary>
        /// Stops waiting for the publisher. The request stays in place, refreshed, until the release, so the publisher still
        /// pauses if it acknowledges late.
        /// </summary>
        public void StopWaiting()
        {
            IsWaitingForPublisher = false;
        }

        /// <summary>
        /// Ends the handshake: stops the refreshes, awaiting any in flight so that none can follow, then releases the request.
        /// Never throws. Calling it again does nothing.
        /// </summary>
        public async Task ReleaseAsync()
        {
            if (released)
            {
                return;
            }
            released = true;
            IsWaitingForPublisher = false;

            await refreshStop.CancelAsync();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is this pause's own, started by BeginAsync.
            await refreshLoop;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            refreshStop.Dispose();

            if (requestId is not Guid writtenRequestId)
            {
                return;
            }
            try
            {
                await store.ReleaseAsync(writtenRequestId);
            }
            catch (Exception ex)
            {
                logger.Warn($"Could not release the request that the Cloud Analytics Publisher pause for the {operation} maintenance run. The publisher treats a request that isn't refreshed for 10 minutes as abandoned and resumes then. {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Refreshes the request at each interval until <see cref="ReleaseAsync"/> stops it. A refresh in flight runs to its
        /// end.
        /// </summary>
        async Task RefreshUntilStoppedAsync(Guid writtenRequestId, TimeSpan refreshInterval)
        {
            using var timer = new PeriodicTimer(refreshInterval);
            var warnedNotInPlace = false;
            try
            {
                while (await timer.WaitForNextTickAsync(refreshStop.Token))
                {
                    try
                    {
                        if (await store.RefreshRequestAsync(writtenRequestId) == false && warnedNotInPlace == false)
                        {
                            warnedNotInPlace = true;
                            logger.Warn($"The request that the Cloud Analytics Publisher pause for the {operation} maintenance run is no longer in place, so it can't be refreshed: something replaced or released it.");
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warn($"Could not refresh the request that the Cloud Analytics Publisher pause for the {operation} maintenance run; the next refresh is in {refreshInterval.TotalSeconds} seconds. {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped by the release.
            }
        }
    }
}
