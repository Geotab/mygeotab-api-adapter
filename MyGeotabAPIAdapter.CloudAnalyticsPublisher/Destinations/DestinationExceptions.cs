namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// A destination's operation failed. A permanent failure (access denied; a missing bucket, container or file system;
    /// a wrong region; a missing credential) needs the operator; a transient one (throttling, a server error, a timeout,
    /// a dropped connection, a lock held too long) passes on its own. Either way the publisher logs it and retries the
    /// step later. The message names the store's operation, the path and the store's own error code, never a credential.
    /// </summary>
    public class DestinationException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="DestinationException"/> class.
        /// </summary>
        /// <param name="message">What failed, naming the operation, the path and the store's error.</param>
        /// <param name="isPermanent">Whether it needs the operator rather than time.</param>
        /// <param name="innerException">The store's or the SDK's exception, if any.</param>
        public DestinationException(string message, bool isPermanent, Exception? innerException = null)
            : base(message, innerException)
        {
            IsPermanent = isPermanent;
        }

        /// <summary>
        /// Whether the failure needs the operator rather than time.
        /// </summary>
        public bool IsPermanent { get; }
    }

    /// <summary>
    /// A marker swap's condition failed: the marker isn't at the version the swap named, or a create found one there.
    /// The caller reads the marker again to tell its own committed write, met by a retry, from someone else's.
    /// </summary>
    public sealed class MarkerConflictException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="MarkerConflictException"/> class.
        /// </summary>
        /// <param name="message">What was found.</param>
        /// <param name="innerException">The store's exception, if any.</param>
        public MarkerConflictException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// A built file's bytes don't match the size and checksums it was recorded with: it changed, or was torn, after it
    /// was measured. Nothing was published under its name; the caller builds it again from the rows it covers.
    /// </summary>
    public sealed class LocalFileChangedException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="LocalFileChangedException"/> class.
        /// </summary>
        /// <param name="message">Which file, and what differed.</param>
        /// <param name="innerException">The store's exception, if the store found it.</param>
        public LocalFileChangedException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
