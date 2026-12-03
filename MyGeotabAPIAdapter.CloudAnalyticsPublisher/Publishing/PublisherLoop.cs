using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Runs publish cycles one at a time until the publisher stops. A cycle starts the cadence after the previous one
    /// started, or at once when the previous one stopped at its cap, so a backlog drains without waiting. A failed cycle
    /// is retried after an exponential back-off, except a stop at once, which ends the publisher, and a destination's
    /// refusal that needs the operator, which is retried at the back-off's cap.
    /// </summary>
    public sealed class PublisherLoop
    {
        readonly TimeSpan cadence;
        readonly IPublishCycle cycle;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStopper stopper;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherLoop"/> class.
        /// </summary>
        /// <param name="cycle">The cycle to run.</param>
        /// <param name="cadence">The time from one cycle's start to the next's: the global file delay.</param>
        /// <param name="stopper">Ends the publisher on a stop at once.</param>
        /// <param name="timeProvider">The clock.</param>
        public PublisherLoop(IPublishCycle cycle, TimeSpan cadence, IPublisherStopper stopper, TimeProvider timeProvider)
        {
            this.cycle = cycle;
            this.cadence = cadence;
            this.stopper = stopper;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// Runs cycles until <paramref name="stoppingToken"/> is cancelled or a cycle calls for a stop at once.
        /// </summary>
        public async Task RunAsync(CancellationToken stoppingToken)
        {
            var backOff = new BackOff();
            while (stoppingToken.IsCancellationRequested == false)
            {
                var cycleStarted = timeProvider.GetTimestamp();
                TimeSpan wait;
                try
                {
                    var outcome = await cycle.RunAsync(stoppingToken);
                    if (backOff.ConsecutiveFailures > 0)
                    {
                        logger.Info($"The publish cycle succeeded after {backOff.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture)} failed attempt(s).");
                    }
                    backOff.Reset();
                    wait = outcome is CycleOutcome.StoppedAtCap or CycleOutcome.Rebuild ? TimeSpan.Zero : cadence - timeProvider.GetElapsedTime(cycleStarted);
                }
                catch (Exception exception)
                {
                    var errorKind = PublisherErrorClassifier.Classify(exception, stoppingToken);
                    if (errorKind == PublisherErrorKind.Shutdown)
                    {
                        return;
                    }
                    if (errorKind == PublisherErrorKind.RefuseStart)
                    {
                        stopper.RefuseStart(PublisherErrorClassifier.FindRefusal(exception)!.Message);
                        return;
                    }
                    if (errorKind == PublisherErrorKind.StopAtOnce)
                    {
                        stopper.StopAtOnce(PublisherErrorClassifier.FindStop(exception)!.Message);
                        return;
                    }
                    wait = backOff.NextDelay();
                    if (errorKind == PublisherErrorKind.DestinationPermanent)
                    {
                        // A refusal that needs the operator: an error at every attempt, at the cap's pace.
                        wait = BackOff.MaximumDelay;
                    }
                    LogRetry(errorKind, exception, wait, backOff.ConsecutiveFailures);
                }

                if (wait > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(wait, timeProvider, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                }
            }
        }

        void LogRetry(PublisherErrorKind errorKind, Exception exception, TimeSpan wait, int consecutiveFailures)
        {
            var retry = $"Retrying in {wait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds (failed attempt {consecutiveFailures.ToString(CultureInfo.InvariantCulture)}).";
            switch (errorKind)
            {
                case PublisherErrorKind.Interrupted:
                    logger.Info($"The publish cycle was interrupted: {exception.Message} {retry}");
                    break;
                case PublisherErrorKind.DestinationTransient:
                    logger.Error($"The publish cycle failed on the destination: {PublisherErrorClassifier.Describe(exception)} {retry}");
                    break;
                case PublisherErrorKind.DestinationPermanent:
                    logger.Error($"The destination refused the publish cycle, and needs attention: {PublisherErrorClassifier.Describe(exception)} {retry}");
                    break;
                case PublisherErrorKind.Database:
                    logger.Error($"The publish cycle failed on the database: {PublisherErrorClassifier.Describe(exception)} {retry}");
                    break;
                case PublisherErrorKind.WorkingDirectoryFull:
                    logger.Error($"The publish cycle failed because the working directory's disk is full: {exception.Message} {retry}");
                    break;
                default:
                    logger.Error(exception, $"The publish cycle failed unexpectedly. {retry}");
                    break;
            }
        }
    }
}
