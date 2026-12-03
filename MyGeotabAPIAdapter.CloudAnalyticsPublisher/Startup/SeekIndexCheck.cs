using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// A table a hinted read can reach: the read's shape, the columns the index it should seek through starts with, in
    /// order, and the name the adapter's scripts give that index.
    /// </summary>
    /// <param name="TableName">The adapter table.</param>
    /// <param name="Shape">The hinted read: <see cref="ReadShape.DeviceRanges"/> or <see cref="ReadShape.Location"/>.</param>
    /// <param name="LeadingColumns">The columns an index that serves the read well starts with, in this order.</param>
    /// <param name="InstalledIndexName">The adapter's own index for the read, as its cumulative script names it.</param>
    public sealed record SeekIndexRequirement(string TableName, ReadShape Shape, IReadOnlyList<string> LeadingColumns, string InstalledIndexName);

    /// <summary>
    /// What the seek-index check found.
    /// </summary>
    /// <param name="Refusals">A problem for each table whose hinted reads SQL Server can't run.</param>
    /// <param name="Warnings">A warning for each table whose hinted reads run, but without the index that serves them well.</param>
    public sealed record SeekIndexFindings(IReadOnlyList<string> Refusals, IReadOnlyList<string> Warnings)
    {
        /// <summary>Nothing found.</summary>
        public static SeekIndexFindings None { get; } = new([], []);
    }

    /// <summary>
    /// On SQL Server, whether two of the publisher's reads that seek by hint (<c>FORCESEEK</c>) can run: a device feed's
    /// device ranges, through its (DeviceId, partition key) index, and a location table's stamps and their count, through
    /// its (LongLatProcessed, partition key, id) index. Each is run once, as the reads build it, over empty input, so it
    /// reads no rows. SQL Server compiles it first, and raises error 8622 when no index lets it seek as the hint asks: the
    /// read can't run, so the start is refused. A device feed's partition-key index also serves the device ranges' seek,
    /// more slowly, so a missing device index makes its reads slow rather than failing them. Where every read runs, the
    /// catalog is checked for an index that serves each well, matched by its columns, never its name, so a DBA's own index
    /// serves as well as the adapter's; a table without one gets a warning. Every table those reads can reach is checked,
    /// whatever the table switches say: a cycle left unfinished rebuilds its files from the batches it recorded, a
    /// switched-off table's among them. The declaration check runs first, so each table exists and the login, which holds
    /// SELECT on it, sees its indexes. PostgreSQL has no hints, so nothing is checked there.
    /// </summary>
    public static class SeekIndexCheck
    {
        /// <summary>
        /// SQL Server's error when it can't build a plan that meets a query's hints.
        /// </summary>
        internal const int HintsCannotBeMetError = 8622;

        /// <summary>
        /// Starts each probe's text, so its plan is cached apart from the reads' own: a plan compiled for the probe's
        /// placeholder values is never reused by a read.
        /// </summary>
        internal const string ProbeMarker = "/* The publisher's start-up check: reads no rows. */ ";

        // The probes' placeholder key and stamp: any value serves, since the probes' lists are empty.
        static readonly DateTime ProbeTime = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// The adapter's own index for each table, as its cumulative script names it: what an operator restores.
        /// </summary>
        static readonly Dictionary<string, string> InstalledIndexNames = new(StringComparer.Ordinal)
        {
            ["LogRecords2"] = "IX_LogRecords2_DeviceId_DateTime",
            ["StatusData2"] = "IX_StatusData2_DeviceId_DateTime",
            ["FaultData2"] = "IX_FaultData2_DeviceId_DateTime",
            ["FaultDataLocations2"] = "IX_FaultDataLocations2_LongLatProcessed_DateTime_id",
            ["StatusDataLocations2"] = "IX_StatusDataLocations2_LongLatProcessed_DateTime_id",
        };

        /// <summary>
        /// Every table the hinted reads can reach, in catalog order: the device feeds (the streams whose batches can locate
        /// rows by device range), then the location tables.
        /// </summary>
        public static IReadOnlyList<SeekIndexRequirement> Requirements { get; } = GetRequirements();

        static IReadOnlyList<SeekIndexRequirement> GetRequirements()
        {
            var requirements = new List<SeekIndexRequirement>();
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.LocatorPolicy == GcapLocatorPolicy.DeviceFeed))
            {
                requirements.Add(new SeekIndexRequirement(stream.TableName, ReadShape.DeviceRanges, ["DeviceId", PartitionKey(Declaration(stream.TableName))], InstalledIndexNames[stream.TableName]));
            }
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.TableClass == GcapTableClass.Location))
            {
                requirements.Add(new SeekIndexRequirement(stream.TableName, ReadShape.Location, ["LongLatProcessed", PartitionKey(Declaration(stream.TableName))], InstalledIndexNames[stream.TableName]));
            }
            return requirements;
        }

        static TableDeclaration Declaration(string tableName) =>
            TableDeclarations.All.Single(table => string.Equals(table.TableName, tableName, StringComparison.Ordinal));

        // The partition key the reads bound, from the table's declaration, as the read statements take it.
        static string PartitionKey(TableDeclaration table) =>
            table.PartitionKey ?? throw new InvalidOperationException($"{table.TableName} has no partition key.");

        /// <summary>
        /// The statements that probe a table's hinted reads on SQL Server, as the reads build them, over empty lists: a
        /// device feed's device-range read; a location table's read and its count.
        /// </summary>
        internal static IReadOnlyList<AdapterReadCommand> ProbeCommands(SeekIndexRequirement requirement)
        {
            var table = Declaration(requirement.TableName);
            var keys = KeyRange.Closed(ProbeTime, ProbeTime);
            var commands = requirement.Shape switch
            {
                ReadShape.DeviceRanges => new[] { AdapterReadSql.Build(ReadStatement.ForDeviceRanges(table, [], new StampRange(ProbeTime, ProbeTime)), DataAccessProviderType.SQLServer) },
                ReadShape.Location => new[]
                {
                    AdapterReadSql.Build(ReadStatement.ForLocation(table, keys, []), DataAccessProviderType.SQLServer),
                    AdapterReadSql.BuildCount(new LocationCountStatement(table, keys, []), DataAccessProviderType.SQLServer),
                },
                _ => throw new InvalidOperationException($"{requirement.TableName}'s read, {requirement.Shape}, has no seek hint."),
            };
            return commands.Select(command => command with { Text = ProbeMarker + command.Text }).ToList();
        }

        /// <summary>
        /// On SQL Server, probes every <see cref="Requirements"/> entry's reads and, when all run, checks the catalog for
        /// the indexes that serve them well; <see cref="SeekIndexFindings.None"/> on PostgreSQL. Any error but 8622 is
        /// thrown.
        /// </summary>
        public static Task<SeekIndexFindings> CheckAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            if (providerType != DataAccessProviderType.SQLServer)
            {
                return Task.FromResult(SeekIndexFindings.None);
            }
            return CheckAsync(new SqlServerSeekIndexDatabase(connection, transaction), cancellationToken);
        }

        /// <summary>
        /// What the check asks of the database.
        /// </summary>
        internal interface ISeekIndexDatabase
        {
            /// <summary>
            /// Runs a probe; false when SQL Server can't build a plan that meets its hints.
            /// </summary>
            Task<bool> CanRunAsync(AdapterReadCommand probe, CancellationToken cancellationToken);

            /// <summary>
            /// The key columns of every index on the named tables.
            /// </summary>
            Task<IReadOnlyList<CatalogIndexColumn>> ReadIndexColumnsAsync(IReadOnlyList<string> tableNames, CancellationToken cancellationToken);
        }

        /// <summary>
        /// Probes each table's reads, in <see cref="Requirements"/> order, and refuses each table with one that can't run.
        /// Only when every read runs is the catalog read, for the warnings.
        /// </summary>
        internal static async Task<SeekIndexFindings> CheckAsync(ISeekIndexDatabase database, CancellationToken cancellationToken)
        {
            var refusals = new List<string>();
            foreach (var requirement in Requirements)
            {
                foreach (var probe in ProbeCommands(requirement))
                {
                    if (await database.CanRunAsync(probe, cancellationToken) == false)
                    {
                        refusals.Add($"SQL Server can't run the publisher's reads of [dbo].[{requirement.TableName}] (error {HintsCannotBeMetError}): the table lacks an index they seek through. The adapter's scripts create one, {requirement.InstalledIndexName}; create it again, or rebuild it if it's disabled.");
                        break;
                    }
                }
            }
            if (refusals.Count > 0)
            {
                return new SeekIndexFindings(refusals, []);
            }
            var columns = await database.ReadIndexColumnsAsync(Requirements.Select(requirement => requirement.TableName).ToArray(), cancellationToken);
            return new SeekIndexFindings([], FindWarnings(Requirements, columns));
        }

        /// <summary>
        /// How a probe runs: with the reads' own statement timeout, since SQL Server compiles it as it compiles the reads,
        /// and may first create or update statistics on a large table to do so.
        /// </summary>
        internal static CommandDefinition ProbeDefinition(AdapterReadCommand probe, DbTransaction? transaction, CancellationToken cancellationToken) =>
            new(probe.Text, probe.Parameters, transaction, AdapterReadLimits.Default.StatementTimeoutSeconds, cancellationToken: cancellationToken);

        /// <summary>
        /// The database's side of the check, on the start-up checks' connection and transaction. SQL Server rolls a
        /// transaction back on error 8622, and the client then runs the commands given that transaction without one, so
        /// the probes after one run outside it: they read no rows, the session keeps its lock timeout, and the start is
        /// refused anyway.
        /// </summary>
        sealed class SqlServerSeekIndexDatabase(DbConnection connection, DbTransaction? transaction) : ISeekIndexDatabase
        {
            public async Task<bool> CanRunAsync(AdapterReadCommand probe, CancellationToken cancellationToken)
            {
                try
                {
                    await connection.ExecuteAsync(ProbeDefinition(probe, transaction, cancellationToken));
                    return true;
                }
                catch (SqlException exception) when (exception.Number == HintsCannotBeMetError)
                {
                    return false;
                }
            }

            public async Task<IReadOnlyList<CatalogIndexColumn>> ReadIndexColumnsAsync(IReadOnlyList<string> tableNames, CancellationToken cancellationToken)
            {
                return (await connection.QueryAsync<CatalogIndexColumn>(new CommandDefinition(CatalogSql, new { TableNames = tableNames }, transaction, cancellationToken: cancellationToken))).ToList();
            }
        }

        /// <summary>
        /// One key column of an index, as SQL Server's catalog describes it, with its index's state.
        /// </summary>
        internal sealed class CatalogIndexColumn
        {
            public string TableName { get; set; } = string.Empty;
            public int IndexId { get; set; }
            public string? IndexName { get; set; }

            /// <summary>sys.indexes.type: 1 clustered and 2 nonclustered are rowstore.</summary>
            public int IndexType { get; set; }
            public bool IsDisabled { get; set; }
            public bool IsHypothetical { get; set; }
            public bool HasFilter { get; set; }
            public int KeyOrdinal { get; set; }
            public string ColumnName { get; set; } = string.Empty;
        }

        /// <summary>
        /// The key columns of every index on the named tables of schema dbo, a row each. Included columns, and a
        /// partitioned index's partitioning column when it isn't a key, have no key ordinal and are left out.
        /// </summary>
        internal const string CatalogSql =
            "SELECT t.[name] AS [TableName], i.[index_id] AS [IndexId], i.[name] AS [IndexName], CAST(i.[type] AS int) AS [IndexType], " +
            "i.[is_disabled] AS [IsDisabled], i.[is_hypothetical] AS [IsHypothetical], i.[has_filter] AS [HasFilter], " +
            "CAST(ic.[key_ordinal] AS int) AS [KeyOrdinal], c.[name] AS [ColumnName] " +
            "FROM sys.tables AS t " +
            "INNER JOIN sys.indexes AS i ON i.[object_id] = t.[object_id] " +
            "INNER JOIN sys.index_columns AS ic ON ic.[object_id] = i.[object_id] AND ic.[index_id] = i.[index_id] AND ic.[key_ordinal] > 0 " +
            "INNER JOIN sys.columns AS c ON c.[object_id] = ic.[object_id] AND c.[column_id] = ic.[column_id] " +
            "WHERE t.[schema_id] = SCHEMA_ID(N'dbo') AND t.[name] IN @TableNames;";

        /// <summary>
        /// Returns a warning for each requirement whose table has no index that serves its read well.
        /// </summary>
        internal static IReadOnlyList<string> FindWarnings(IReadOnlyList<SeekIndexRequirement> requirements, IReadOnlyList<CatalogIndexColumn> columns)
        {
            var warnings = new List<string>();
            foreach (var requirement in requirements)
            {
                var indexes = columns
                    .Where(column => string.Equals(column.TableName, requirement.TableName, StringComparison.Ordinal))
                    .GroupBy(column => column.IndexId)
                    .Select(index => index.OrderBy(column => column.KeyOrdinal).ToList());
                if (indexes.Any(index => CanServe(index, requirement.LeadingColumns)) == false)
                {
                    warnings.Add($"The table [dbo].[{requirement.TableName}] has no enabled, unfiltered rowstore index whose key starts with {string.Join(", ", requirement.LeadingColumns)}{(requirement.LeadingColumns.Count > 1 ? ", in that order" : string.Empty)}. The publisher's reads of it that seek through one run, but more slowly. The adapter's scripts create one, {requirement.InstalledIndexName}; create it again, or rebuild it if it's disabled.");
                }
            }
            return warnings;
        }

        // Whether an index, its key columns in order, can serve a seek on the leading columns.
        static bool CanServe(IReadOnlyList<CatalogIndexColumn> index, IReadOnlyList<string> leadingColumns)
        {
            var state = index[0];
            if (state.IndexType is not (1 or 2))
            {
                return false;
            }
            if (state.IsDisabled || state.IsHypothetical)
            {
                return false;
            }
            if (state.HasFilter)
            {
                return false;
            }
            var keyColumns = index.Select(column => column.ColumnName).ToList();
            return keyColumns.Count >= leadingColumns.Count && keyColumns.Take(leadingColumns.Count).SequenceEqual(leadingColumns, StringComparer.Ordinal);
        }
    }
}
