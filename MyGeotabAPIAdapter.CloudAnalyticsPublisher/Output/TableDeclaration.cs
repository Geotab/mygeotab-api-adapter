using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// A column's type in the output files. One rule maps both engines' types into these, the wider type winning where
    /// they differ, so a file's schema never depends on the engine.
    /// </summary>
    public enum ParquetType
    {
        /// <summary>INT64: bigint.</summary>
        Int64,

        /// <summary>INT32: integer or int, and the narrower integers where an engine's column is wider.</summary>
        Int32,

        /// <summary>INT32 annotated INT(16): smallint, and tinyint on SQL Server.</summary>
        Int16,

        /// <summary>BOOLEAN: boolean or bit.</summary>
        Boolean,

        /// <summary>DOUBLE: double precision or float.</summary>
        Double,

        /// <summary>FLOAT: real.</summary>
        Float,

        /// <summary>STRING (UTF-8): text, varchar or nvarchar.</summary>
        String,

        /// <summary>STRING holding a uuid as 36 lowercase, hyphenated characters: uuid or uniqueidentifier.</summary>
        Uuid,

        /// <summary>BYTE_ARRAY, no annotation: bytea or varbinary.</summary>
        Bytes,

        /// <summary>INT64 TIMESTAMP(MICROS, isAdjustedToUTC = true): timestamp or datetime2, read as UTC.</summary>
        Timestamp
    }

    /// <summary>
    /// A published column: its database name, identical on both engines, and its output type.
    /// </summary>
    public sealed record ColumnDeclaration(string Name, ParquetType Type);

    /// <summary>
    /// A published table's declaration, reviewed like code: the columns the publisher selects, by name, in the cumulative
    /// scripts' order, the output schema they make, and the keys it reads and publishes the table by. A column the
    /// declaration doesn't name is never published.
    /// </summary>
    /// <param name="TableName">The adapter table's name.</param>
    /// <param name="TableClass">How the table is captured and read.</param>
    /// <param name="SchemaVersion">The table's output schema version, 1 at the first release. It rises whenever the
    /// table's columns change.</param>
    /// <param name="PartitionKey">A partitioned table's partition key, one of its timestamp columns; null for an
    /// unpartitioned table (classes R and S).</param>
    /// <param name="StampColumn">The column a stream's batches are read back by; null for class S, which has no
    /// stream.</param>
    /// <param name="MergeKey">The columns that identify a row across its versions: id, or a natural key where the
    /// database assigns the id or the adapter matches on another column.</param>
    /// <param name="PostgreSqlPagingKey">The unique key, in order, that runs page by on PostgreSQL.</param>
    /// <param name="SqlServerPagingKey">The unique key, in order, that runs page by on SQL Server.</param>
    /// <param name="Columns">The published columns, in the cumulative scripts' order.</param>
    public sealed record TableDeclaration(
        string TableName,
        PublishedTableClass TableClass,
        int SchemaVersion,
        string? PartitionKey,
        string? StampColumn,
        IReadOnlyList<string> MergeKey,
        IReadOnlyList<string> PostgreSqlPagingKey,
        IReadOnlyList<string> SqlServerPagingKey,
        IReadOnlyList<ColumnDeclaration> Columns);
}
