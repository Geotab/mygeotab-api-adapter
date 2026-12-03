using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration
{
    /// <summary>
    /// The class of a published table, which decides how it's captured and read.
    /// </summary>
    public enum PublishedTableClass
    {
        /// <summary>
        /// Class A: a partitioned table that a feed only ever inserts into, captured by manifest batches.
        /// </summary>
        InsertOnlyFeed,

        /// <summary>
        /// Class L: a location table, captured by the location services' intents.
        /// </summary>
        Location,

        /// <summary>
        /// Class U: a partitioned table whose rows are inserted or updated through a merge, captured by manifest batches.
        /// </summary>
        PartitionedUpsert,

        /// <summary>
        /// Class R: an unpartitioned reference table, captured by manifest batches from its merges.
        /// </summary>
        Reference,

        /// <summary>
        /// Class S: a small current-state table, not captured, published as whole-table snapshots on an interval.
        /// </summary>
        FullExport
    }

    /// <summary>
    /// A table the Cloud Analytics Publisher publishes.
    /// </summary>
    /// <param name="TableName">The adapter table's name, as in the database.</param>
    /// <param name="TableClass">How the table is captured and read.</param>
    public sealed record PublishedTable(string TableName, PublishedTableClass TableClass);

    /// <summary>
    /// The 29 tables the Cloud Analytics Publisher publishes: the 24 streamed tables of <see cref="GcapStreamCatalog"/>, then
    /// the 5 snapshot tables, in that order.
    /// </summary>
    public static class PublishedTables
    {
        static readonly string[] fullExportTableNames = ["DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2", "DefectSeverities2", "RepairStatuses2"];

        /// <summary>
        /// Every published table, class by class.
        /// </summary>
        public static IReadOnlyList<PublishedTable> All { get; } = GcapStreamCatalog.Streams
            .Select(stream => new PublishedTable(stream.TableName, ToPublishedTableClass(stream.TableClass)))
            .Concat(fullExportTableNames.Select(tableName => new PublishedTable(tableName, PublishedTableClass.FullExport)))
            .ToArray();

        // Settings name tables as configuration keys, which .NET matches without regard to case, so names are looked up
        // the same way and mapped to the database's spelling.
        static readonly Dictionary<string, PublishedTable> tablesByName = All.ToDictionary(table => table.TableName, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Looks up a published table by name, ignoring case.
        /// </summary>
        /// <param name="tableName">A table name, as written in the settings.</param>
        /// <param name="publishedTable">The table, under the database's spelling of its name.</param>
        /// <returns>Whether <paramref name="tableName"/> names a published table.</returns>
        public static bool TryGet(string? tableName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PublishedTable? publishedTable)
        {
            if (tableName == null)
            {
                publishedTable = null;
                return false;
            }
            return tablesByName.TryGetValue(tableName.Trim(), out publishedTable);
        }

        static PublishedTableClass ToPublishedTableClass(GcapTableClass tableClass)
        {
            return tableClass switch
            {
                GcapTableClass.InsertOnlyFeed => PublishedTableClass.InsertOnlyFeed,
                GcapTableClass.Location => PublishedTableClass.Location,
                GcapTableClass.PartitionedUpsert => PublishedTableClass.PartitionedUpsert,
                GcapTableClass.Reference => PublishedTableClass.Reference,
                _ => throw new NotSupportedException($"The '{tableClass}' GcapTableClass is not supported.")
            };
        }
    }
}
