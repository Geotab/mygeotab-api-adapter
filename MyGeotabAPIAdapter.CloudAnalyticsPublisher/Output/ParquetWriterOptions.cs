namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The writer's memory caps. A row group closes at 1,048,576 rows (Arrow's cap) or about 128 MiB of uncompressed
    /// values, whichever comes first, and at most one is open per file, so a wide table can't buffer gigabytes. Values
    /// reach the library in chunks of at most 1,024 rows or 8 MiB. Tests shrink the caps.
    /// </summary>
    public sealed record ParquetWriterOptions
    {
        /// <summary>
        /// The defaults.
        /// </summary>
        public static ParquetWriterOptions Default { get; } = new();

        /// <summary>
        /// The rows after which a row group closes.
        /// </summary>
        public int MaxRowGroupRows { get; init; } = 1_048_576;

        /// <summary>
        /// The estimated uncompressed bytes of values after which a row group closes.
        /// </summary>
        public long MaxRowGroupBytes { get; init; } = 128L * 1024 * 1024;

        /// <summary>
        /// The rows after which staged values are passed to the library.
        /// </summary>
        public int MaxChunkRows { get; init; } = 1_024;

        /// <summary>
        /// The estimated bytes of staged values after which they're passed to the library.
        /// </summary>
        public long MaxChunkBytes { get; init; } = 8L * 1024 * 1024;

        /// <summary>
        /// Throws an <see cref="ArgumentException"/> unless every cap is at least 1.
        /// </summary>
        public void Validate()
        {
            if (MaxRowGroupRows < 1 || MaxRowGroupBytes < 1 || MaxChunkRows < 1 || MaxChunkBytes < 1)
            {
                throw new ArgumentException("Every writer cap must be at least 1.");
            }
        }
    }
}
