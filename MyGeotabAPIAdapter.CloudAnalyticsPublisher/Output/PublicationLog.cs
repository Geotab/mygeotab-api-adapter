using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// What a publication log event records.
    /// </summary>
    public enum PublicationLogEventType
    {
        /// <summary>A file was published.</summary>
        File,

        /// <summary>An export run started.</summary>
        ExportStarted,

        /// <summary>An export run completed.</summary>
        ExportCompleted,

        /// <summary>A snapshot run completed.</summary>
        SnapshotCompleted,

        /// <summary>A generation started.</summary>
        GenerationStarted,

        /// <summary>Rows the publisher couldn't publish: a gap.</summary>
        Gap
    }

    /// <summary>
    /// The names the publication log's <c>event</c> column gives each <see cref="PublicationLogEventType"/>.
    /// </summary>
    public static class PublicationLogEventTypeNames
    {
        /// <summary>
        /// Returns <paramref name="eventType"/>'s name in the log.
        /// </summary>
        public static string ToOutputName(this PublicationLogEventType eventType)
        {
            return eventType switch
            {
                PublicationLogEventType.File => "file",
                PublicationLogEventType.ExportStarted => "export_started",
                PublicationLogEventType.ExportCompleted => "export_completed",
                PublicationLogEventType.SnapshotCompleted => "snapshot_completed",
                PublicationLogEventType.GenerationStarted => "generation_started",
                PublicationLogEventType.Gap => "gap",
                _ => throw new NotSupportedException($"The '{eventType}' PublicationLogEventType is not supported.")
            };
        }
    }

    /// <summary>
    /// One event of the publication log. The log file supplies its log number, generation, token and source.
    /// </summary>
    /// <param name="Event">What happened.</param>
    /// <param name="RecordedUtc">When, by the publisher's clock, for information only.</param>
    /// <param name="TableName">The table it concerns; every event but <c>generation_started</c> has one.</param>
    /// <param name="Kind">A published file's kind.</param>
    /// <param name="SchemaVersion">A published file's table schema version.</param>
    /// <param name="FilePath">A published file's path relative to the root.</param>
    /// <param name="PositionFirst">A stream file's first entry, or a run's position tag.</param>
    /// <param name="PositionLast">A stream file's last entry, or a run's position tag again.</param>
    /// <param name="RowCount">A published file's rows, or a gap's.</param>
    /// <param name="KeyFrom">The partition-key range's start: of a partitioned table's data file, a gap, or an export
    /// chunk.</param>
    /// <param name="KeyTo">The partition-key range's end.</param>
    /// <param name="Reason">Why a generation started or a gap exists.</param>
    /// <param name="Detail">JSON for people; no documented query depends on it.</param>
    public sealed record PublicationLogEvent(
        PublicationLogEventType Event,
        DateTime RecordedUtc,
        string? TableName = null,
        OutputKind? Kind = null,
        int? SchemaVersion = null,
        string? FilePath = null,
        long? PositionFirst = null,
        long? PositionLast = null,
        long? RowCount = null,
        DateTime? KeyFrom = null,
        DateTime? KeyTo = null,
        string? Reason = null,
        string? Detail = null);

    /// <summary>
    /// What identifies a publication log file: the publisher and the database that wrote it, and its generation.
    /// </summary>
    /// <param name="PublisherVersion">The publisher's version.</param>
    /// <param name="AdapterDatabaseVersion">The adapter database's version, as start-up read it.</param>
    /// <param name="SourceEngine">The adapter database's engine.</param>
    /// <param name="SourceName">The MyGeotab database's name.</param>
    /// <param name="Generation">The generation the log file is written under.</param>
    /// <param name="GenerationToken">The generation's token.</param>
    public sealed record PublicationLogIdentity(
        string PublisherVersion,
        string AdapterDatabaseVersion,
        DataAccessProviderType SourceEngine,
        string SourceName,
        long Generation,
        string GenerationToken);

    /// <summary>
    /// The publication log: a table the publisher writes like any other, one file per cycle that publishes a file or
    /// records an event, under <see cref="OutputNames.PublicationLogFolder"/>. Its columns are snake_case; the first seven
    /// are REQUIRED. It has no <c>_publisher_</c> columns: it carries its own generation and source.
    /// </summary>
    public static class PublicationLog
    {
        /// <summary>
        /// The log's name in footers and the generated SQL.
        /// </summary>
        public const string TableName = "publication_log";

        /// <summary>
        /// The log's output schema version, 1 at the first release.
        /// </summary>
        public const int SchemaVersion = 1;

        /// <summary>
        /// The log's columns, in order.
        /// </summary>
        public static IReadOnlyList<OutputColumn> Columns { get; } =
        [
            new("log_number", ParquetType.Int64, true),
            new("event_number", ParquetType.Int32, true),
            new("event", ParquetType.String, true),
            new("recorded_utc", ParquetType.Timestamp, true),
            new("generation", ParquetType.Int64, true),
            new("generation_token", ParquetType.String, true),
            new("source", ParquetType.String, true),
            new("table_name", ParquetType.String, false),
            new("kind", ParquetType.String, false),
            new("schema_version", ParquetType.Int32, false),
            new("file_path", ParquetType.String, false),
            new("position_first", ParquetType.Int64, false),
            new("position_last", ParquetType.Int64, false),
            new("row_count", ParquetType.Int64, false),
            new("key_from", ParquetType.Timestamp, false),
            new("key_to", ParquetType.Timestamp, false),
            new("reason", ParquetType.String, false),
            new("detail", ParquetType.String, false),
        ];
    }
}
