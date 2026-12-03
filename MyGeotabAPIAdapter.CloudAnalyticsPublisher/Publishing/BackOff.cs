namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// An exponential back-off for retries: 5 seconds, doubling after each consecutive failure, capped at 5 minutes, and
    /// back to 5 seconds after a success.
    /// </summary>
    public sealed class BackOff
    {
        /// <summary>
        /// The first delay.
        /// </summary>
        public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The longest delay.
        /// </summary>
        public static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(5);

        TimeSpan nextDelay = InitialDelay;

        /// <summary>
        /// The failures since the last success.
        /// </summary>
        public int ConsecutiveFailures { get; private set; }

        /// <summary>
        /// Records a failure and returns how long to wait before the retry.
        /// </summary>
        public TimeSpan NextDelay()
        {
            var delay = nextDelay;
            ConsecutiveFailures++;
            nextDelay = delay >= MaximumDelay / 2 ? MaximumDelay : delay * 2;
            return delay;
        }

        /// <summary>
        /// Records a success: the next failure waits the first delay again.
        /// </summary>
        public void Reset()
        {
            nextDelay = InitialDelay;
            ConsecutiveFailures = 0;
        }
    }
}
