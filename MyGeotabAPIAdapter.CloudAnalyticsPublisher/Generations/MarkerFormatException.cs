namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The destination's marker can't be read: it isn't JSON, it was written by a later release, a field is missing,
    /// unknown or of the wrong kind, or its content is inconsistent. It needs the operator: at start-up the publisher
    /// refuses to start, and at runtime it stops at once, naming the field.
    /// </summary>
    public sealed class MarkerFormatException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="MarkerFormatException"/> class.
        /// </summary>
        /// <param name="message">What's wrong, naming the field.</param>
        /// <param name="innerException">The parser's exception, if any.</param>
        public MarkerFormatException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }
}
