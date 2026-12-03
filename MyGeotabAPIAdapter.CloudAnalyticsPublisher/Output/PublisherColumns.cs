namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The four columns the publisher adds at the end of every data file, after the table's own. The <c>_publisher_</c>
    /// prefix can't collide with an adapter column.
    /// </summary>
    public static class PublisherColumns
    {
        /// <summary>
        /// The generation the file was written under.
        /// </summary>
        public const string Generation = "_publisher_generation";

        /// <summary>
        /// The ordering column: a stream row's read group's last manifest entry id, or a run's position tag.
        /// </summary>
        public const string Position = "_publisher_position";

        /// <summary>
        /// The file's kind: <c>stream</c>, <c>export</c>, <c>snapshot</c> or <c>repair</c>.
        /// </summary>
        public const string Kind = "_publisher_kind";

        /// <summary>
        /// The MyGeotab database's name.
        /// </summary>
        public const string Source = "_publisher_source";

        /// <summary>
        /// The four columns, in order, all REQUIRED.
        /// </summary>
        public static IReadOnlyList<OutputColumn> All { get; } =
        [
            new(Generation, ParquetType.Int64, true),
            new(Position, ParquetType.Int64, true),
            new(Kind, ParquetType.String, true),
            new(Source, ParquetType.String, true),
        ];
    }
}
