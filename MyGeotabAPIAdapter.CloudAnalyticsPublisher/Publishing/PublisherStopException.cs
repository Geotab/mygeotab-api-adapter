namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Carrying on could publish something wrong, so the publisher stops at once with
    /// <see cref="PublisherExitCodes.StoppedAtOnce"/>: for example, another publisher took the lease. Nothing retries it.
    /// The message names the reason.
    /// </summary>
    public class PublisherStopException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherStopException"/> class.
        /// </summary>
        /// <param name="message">The reason, naming what was found.</param>
        /// <param name="innerException">The exception behind it, if any.</param>
        public PublisherStopException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
