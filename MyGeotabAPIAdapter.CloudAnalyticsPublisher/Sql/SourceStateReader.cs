using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// A service's tracking row as the adapter last wrote it.
    /// </summary>
    /// <param name="ServiceId">The service.</param>
    /// <param name="MachineName">The machine named in the row.</param>
    /// <param name="RecordLastChangedUtc">The row's stamp, which an announced write copies into the copy's writer status.</param>
    public sealed record TrackingRow(string ServiceId, string? MachineName, DateTime RecordLastChangedUtc);

    /// <summary>
    /// The small reads of the adapter's own tables the publisher's decisions need: the clear fingerprint, the adapter
    /// database's version, the tracking rows, the partitions, a table's lowest key; and the database's clock.
    /// </summary>
    public interface ISourceStateReader
    {
        /// <summary>
        /// The oldest <c>MyGeotabVersionInfo2</c> row's <c>RecordCreationTimeUtc</c>, or null if the table is empty.
        /// </summary>
        Task<DateTime?> ReadClearFingerprintAsync(CancellationToken cancellationToken);

        /// <summary>
        /// The newest <c>MiddlewareVersionInfo2</c> row's version, or null if there's none.
        /// </summary>
        Task<string?> ReadAdapterDatabaseVersionAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Every <c>OServiceTracking2</c> row.
        /// </summary>
        Task<IReadOnlyList<TrackingRow>> ReadTrackingRowsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// The database's UTC time.
        /// </summary>
        Task<DateTime> ReadDatabaseUtcNowAsync(CancellationToken cancellationToken);

        /// <summary>
        /// A partitioned table's partition boundaries, ascending and distinct, as the catalog holds them: on PostgreSQL
        /// each partition's bounds, its DEFAULT partition aside; on SQL Server its partition function's range values,
        /// each the start of a partition.
        /// </summary>
        /// <exception cref="InvalidDataException">A partition's bound isn't one the adapter makes.</exception>
        Task<IReadOnlyList<DateTime>> ReadPartitionBoundariesAsync(string tableName, CancellationToken cancellationToken);

        /// <summary>
        /// The adapter's partition interval, the newest <c>DBPartitionInfo2</c> row's, or null if there's none.
        /// </summary>
        Task<string?> ReadPartitionIntervalAsync(CancellationToken cancellationToken);

        /// <summary>
        /// A partitioned table's lowest partition key, of its processed rows only for a location table, or null when it
        /// has none.
        /// </summary>
        Task<DateTime?> ReadLowestKeyAsync(TableDeclaration table, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The small reads of the adapter's tables, each through the read gate, so a maintenance request finds none open, on a
    /// connection of its own in a READ COMMITTED transaction with the lock timeout.
    /// </summary>
    public sealed class SourceStateReader : ISourceStateReader
    {
        /// <summary>
        /// How long a table's lowest key may take to read: no index leads with AuditLogs2's key on either engine, so its
        /// read scans the table.
        /// </summary>
        public const int LowestKeyTimeoutSeconds = 300;

        readonly IDatabaseUnitOfWorkContext context;
        readonly ReadGate gate;

        /// <summary>
        /// Initializes a new instance of the <see cref="SourceStateReader"/> class.
        /// </summary>
        public SourceStateReader(IDatabaseUnitOfWorkContext context, ReadGate gate)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(gate);
            this.context = context;
            this.gate = gate;
        }

        bool IsSqlServer => context.ProviderType == DataAccessProviderType.SQLServer;

        /// <inheritdoc/>
        public Task<DateTime?> ReadClearFingerprintAsync(CancellationToken cancellationToken)
        {
            var text = IsSqlServer
                ? "SELECT MIN([RecordCreationTimeUtc]) FROM [dbo].[MyGeotabVersionInfo2];"
                : "SELECT MIN(\"RecordCreationTimeUtc\") FROM public.\"MyGeotabVersionInfo2\";";
            return GatedAsync(async (connection, transaction, token) => DbParameters.AsUtc(await connection.ExecuteScalarAsync<DateTime?>(Command(text, transaction, token))), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<string?> ReadAdapterDatabaseVersionAsync(CancellationToken cancellationToken)
        {
            var text = NewestAdapterDatabaseVersionText(context.ProviderType);
            return GatedAsync((connection, transaction, token) => connection.ExecuteScalarAsync<string?>(Command(text, transaction, token)), cancellationToken);
        }

        /// <summary>
        /// The statement that reads the newest <c>MiddlewareVersionInfo2</c> row's version, by id.
        /// </summary>
        internal static string NewestAdapterDatabaseVersionText(DataAccessProviderType providerType) => providerType == DataAccessProviderType.SQLServer
            ? "SELECT TOP (1) [DatabaseVersion] FROM [dbo].[MiddlewareVersionInfo2] ORDER BY [id] DESC;"
            : "SELECT \"DatabaseVersion\" FROM public.\"MiddlewareVersionInfo2\" ORDER BY \"id\" DESC LIMIT 1;";

        /// <inheritdoc/>
        public Task<IReadOnlyList<TrackingRow>> ReadTrackingRowsAsync(CancellationToken cancellationToken)
        {
            var text = IsSqlServer
                ? "SELECT [ServiceId], [AdapterMachineName], [RecordLastChangedUtc] FROM [dbo].[OServiceTracking2];"
                : "SELECT \"ServiceId\", \"AdapterMachineName\", \"RecordLastChangedUtc\" FROM public.\"OServiceTracking2\";";
            return GatedAsync<IReadOnlyList<TrackingRow>>(async (connection, transaction, token) =>
            {
                var rows = await connection.QueryAsync<TrackingDbRow>(Command(text, transaction, token));
                return rows.Select(row => new TrackingRow(row.ServiceId, row.AdapterMachineName, DbParameters.AsUtc(row.RecordLastChangedUtc))).ToList();
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<DateTime> ReadDatabaseUtcNowAsync(CancellationToken cancellationToken)
        {
            // The clock, not a table: no gate.
            var text = IsSqlServer ? "SELECT SYSUTCDATETIME();" : "SELECT clock_timestamp() AT TIME ZONE 'UTC';";
            await using var connection = await PublisherConnections.OpenAsync(context);
            return DbParameters.AsUtc(await connection.ExecuteScalarAsync<DateTime>(Command(text, null, cancellationToken)));
        }

        /// <inheritdoc/>
        public Task<IReadOnlyList<DateTime>> ReadPartitionBoundariesAsync(string tableName, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(tableName);
            return GatedAsync<IReadOnlyList<DateTime>>(async (connection, transaction, token) =>
            {
                if (IsSqlServer)
                {
                    var values = await connection.QueryAsync<DateTime>(new CommandDefinition(SqlServerPartitionBoundaries, new { TableName = $"[dbo].[{tableName}]" }, transaction, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: token));
                    return values.Select(DbParameters.AsUtc).Distinct().Order().ToList();
                }
                // The bounds come as text in the session's date style, which the server, the database or the role can
                // set to another; the transaction's own setting ends with it.
                await connection.ExecuteAsync(new CommandDefinition("SET LOCAL DateStyle = 'ISO, MDY';", null, transaction, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: token));
                var bounds = await connection.QueryAsync<string>(new CommandDefinition(
                    "SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_catalog.pg_inherits AS i " +
                    "INNER JOIN pg_catalog.pg_class AS c ON c.oid = i.inhrelid " +
                    "INNER JOIN pg_catalog.pg_class AS p ON p.oid = i.inhparent " +
                    "INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = p.relnamespace " +
                    "WHERE n.nspname = 'public' AND p.relname = @TableName;", new { TableName = tableName }, transaction, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: token));
                return ParsePostgreSqlBounds(tableName, bounds);
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<string?> ReadPartitionIntervalAsync(CancellationToken cancellationToken)
        {
            var text = IsSqlServer
                ? "SELECT TOP (1) [InitialPartitionInterval] FROM [dbo].[DBPartitionInfo2] ORDER BY [id] DESC;"
                : "SELECT \"InitialPartitionInterval\" FROM public.\"DBPartitionInfo2\" ORDER BY \"id\" DESC LIMIT 1;";
            return GatedAsync((connection, transaction, token) => connection.ExecuteScalarAsync<string?>(Command(text, transaction, token)), cancellationToken);
        }

        /// <inheritdoc/>
        public Task<DateTime?> ReadLowestKeyAsync(TableDeclaration table, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(table);
            var text = LowestKeyText(table, context.ProviderType);
            return GatedAsync(async (connection, transaction, token) => DbParameters.AsUtc(await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(text, null, transaction, LowestKeyTimeoutSeconds, cancellationToken: token))), cancellationToken);
        }

        /// <summary>
        /// The statement that reads <paramref name="table"/>'s lowest partition key: of its processed rows only for a
        /// location table, since an export reads only those.
        /// </summary>
        internal static string LowestKeyText(TableDeclaration table, DataAccessProviderType providerType)
        {
            var key = table.PartitionKey ?? throw new ArgumentException($"{table.TableName} isn't partitioned, so it has no lowest key.", nameof(table));
            var location = table.TableClass == PublishedTableClass.Location;
            return providerType == DataAccessProviderType.SQLServer
                ? $"SELECT MIN([{key}]) FROM [dbo].[{table.TableName}]{(location ? " WHERE [LongLatProcessed] = 1" : string.Empty)};"
                : $"SELECT MIN(\"{key}\") FROM public.\"{table.TableName}\"{(location ? " WHERE \"LongLatProcessed\" = true" : string.Empty)};";
        }

        /// <summary>
        /// SQL Server's partition boundaries of the table <c>@TableName</c> names, schema and all: its partition
        /// function's range values, through the scheme its heap or clustered index is on.
        /// </summary>
        internal const string SqlServerPartitionBoundaries = "SELECT CONVERT(datetime2(7), prv.[value]) FROM sys.indexes AS i " +
            "INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id " +
            "INNER JOIN sys.partition_range_values AS prv ON prv.function_id = ps.function_id " +
            "WHERE i.[object_id] = OBJECT_ID(@TableName) AND i.index_id IN (0, 1);";

        static readonly Regex PostgreSqlRange = new(@"^FOR VALUES FROM \('([^']+)'\) TO \('([^']+)'\)$", RegexOptions.CultureInvariant);
        static readonly string[] PostgreSqlTimeFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFF"];

        /// <summary>
        /// The boundaries in PostgreSQL's partition bounds, <c>FOR VALUES FROM ('...') TO ('...')</c>, each partition's
        /// two ends; the DEFAULT partition has none.
        /// </summary>
        internal static IReadOnlyList<DateTime> ParsePostgreSqlBounds(string tableName, IEnumerable<string> bounds)
        {
            var boundaries = new SortedSet<DateTime>();
            foreach (var bound in bounds)
            {
                if (string.Equals(bound, "DEFAULT", StringComparison.Ordinal))
                {
                    continue;
                }
                var match = PostgreSqlRange.Match(bound ?? string.Empty);
                if (match.Success == false)
                {
                    throw new InvalidDataException($"A partition of {tableName} has the bounds {bound}, which aren't the range of times the adapter's partition management makes.");
                }
                foreach (var group in new[] { match.Groups[1].Value, match.Groups[2].Value })
                {
                    boundaries.Add(DateTime.TryParseExact(group, PostgreSqlTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
                        ? time
                        : throw new InvalidDataException($"A partition of {tableName} is bounded by '{group}', which isn't a time."));
                }
            }
            return boundaries.ToList();
        }

        async Task<T> GatedAsync<T>(Func<DbConnection, DbTransaction, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
        {
            using var gated = await gate.EnterAsync(cancellationToken);
            await using var connection = await PublisherConnections.OpenAsync(context);
            gated.AttachConnection(connection);
            await using var transaction = await PublisherConnections.BeginWithLockTimeoutAsync(connection, context.ProviderType, gated.Token);
            var result = await read(connection, transaction, gated.Token);
            await transaction.CommitAsync(gated.Token);
            return result;
        }

        static CommandDefinition Command(string text, DbTransaction? transaction, CancellationToken cancellationToken)
        {
            return new CommandDefinition(text, null, transaction, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: cancellationToken);
        }

        sealed class TrackingDbRow
        {
            public string ServiceId { get; set; } = string.Empty;
            public string? AdapterMachineName { get; set; }
            public DateTime RecordLastChangedUtc { get; set; }
        }
    }
}
