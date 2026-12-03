using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// The manifest as the publisher uses it: a stream's entries above its cursor, one entry by id, a stream's highest id
    /// present and purged unread, the identity's last value, and the purge of what's consumed.
    /// </summary>
    public interface IManifestStore
    {
        /// <summary>
        /// Reads a stream's entries above an id, in id order.
        /// </summary>
        Task<IReadOnlyList<ManifestEntry>> ReadPageAsync(string tableName, string serviceId, long afterId, int limit, CancellationToken cancellationToken);

        /// <summary>
        /// Reads one entry, or null if no row has that id.
        /// </summary>
        Task<ManifestEntry?> ReadEntryAsync(long id, CancellationToken cancellationToken);

        /// <summary>
        /// The highest id among a stream's entries, or null if it has none.
        /// </summary>
        Task<long?> ReadHighestIdAsync(string tableName, string serviceId, CancellationToken cancellationToken);

        /// <summary>
        /// The highest last id of the purge summaries of a stream's batches that the adapter's safety net purged unread, or
        /// null if it has none.
        /// </summary>
        Task<long?> ReadHighestPurgedIdAsync(string tableName, string serviceId, CancellationToken cancellationToken);

        /// <summary>
        /// The last id the manifest's identity issued, or null if it never issued one.
        /// </summary>
        Task<long?> ReadIssuedIdentityAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Deletes up to <paramref name="maxRows"/> of a stream's entries at or below an id, in a transaction of its own.
        /// </summary>
        /// <returns>The rows deleted.</returns>
        Task<int> PurgeConsumedAsync(string tableName, string serviceId, long throughId, int maxRows, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The manifest on PostgreSQL or SQL Server, as the publisher's login. Its reads aren't gated: <c>gcap</c> isn't the
    /// adapter's maintenance's concern.
    /// </summary>
    public sealed class ManifestStore : IManifestStore
    {
        /// <summary>
        /// The most rows one purge statement deletes.
        /// </summary>
        public const int PurgeChunkSize = 1000;

        readonly IDatabaseUnitOfWorkContext context;
        readonly Statements sql;

        /// <summary>
        /// Initializes a new instance of the <see cref="ManifestStore"/> class.
        /// </summary>
        public ManifestStore(IDatabaseUnitOfWorkContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            this.context = context;
            sql = Statements.For(context.ProviderType);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ManifestEntry>> ReadPageAsync(string tableName, string serviceId, long afterId, int limit, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
            await using var connection = await PublisherConnections.OpenAsync(context);
            var rows = await connection.QueryAsync<EntryRow>(Command(sql.ReadPage, new { TableName = tableName, ServiceId = serviceId, AfterId = afterId, Limit = limit }, cancellationToken));
            return rows.Select(ToEntry).ToList();
        }

        /// <inheritdoc/>
        public async Task<ManifestEntry?> ReadEntryAsync(long id, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            var row = await connection.QuerySingleOrDefaultAsync<EntryRow>(Command(sql.ReadEntry, new { Id = id }, cancellationToken));
            return row == null ? null : ToEntry(row);
        }

        /// <inheritdoc/>
        public async Task<long?> ReadHighestIdAsync(string tableName, string serviceId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await connection.ExecuteScalarAsync<long?>(Command(sql.ReadHighestId, new { TableName = tableName, ServiceId = serviceId }, cancellationToken));
        }

        /// <inheritdoc/>
        public async Task<long?> ReadHighestPurgedIdAsync(string tableName, string serviceId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await connection.ExecuteScalarAsync<long?>(Command(sql.ReadHighestPurgedId, new { TableName = tableName, ServiceId = serviceId }, cancellationToken));
        }

        /// <inheritdoc/>
        public async Task<long?> ReadIssuedIdentityAsync(CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await connection.ExecuteScalarAsync<long?>(Command(sql.ReadIssuedIdentity, null, cancellationToken));
        }

        /// <inheritdoc/>
        public async Task<int> PurgeConsumedAsync(string tableName, string serviceId, long throughId, int maxRows, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
            await using var connection = await PublisherConnections.OpenAsync(context);
            var command = Command(sql.PurgeConsumed, new { TableName = tableName, ServiceId = serviceId, ThroughId = throughId, MaxRows = maxRows }, cancellationToken);
            // Autocommitted: each chunk is its own transaction, outside any read.
            return context.ProviderType == DataAccessProviderType.SQLServer
                ? await connection.ExecuteScalarAsync<int>(command)
                : await connection.ExecuteAsync(command);
        }

        static ManifestEntry ToEntry(EntryRow row)
        {
            return new ManifestEntry(
                row.Id,
                row.TableName,
                row.ServiceId,
                row.EntryKind,
                row.FeedVersion,
                row.RecordCount,
                DbParameters.AsUtc(row.StampMin),
                DbParameters.AsUtc(row.StampMax),
                DbParameters.AsUtc(row.BracketMin),
                DbParameters.AsUtc(row.BracketMax),
                DbParameters.AsUtc(row.KeyMin),
                DbParameters.AsUtc(row.KeyMax),
                (GcapLocatorKind)row.LocatorKind,
                row.Locator,
                DbParameters.AsUtc(row.RecordCreationTimeUtc));
        }

        static CommandDefinition Command(string text, object? parameters, CancellationToken cancellationToken)
        {
            return new CommandDefinition(text, parameters, null, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: cancellationToken);
        }

        sealed class EntryRow
        {
            public long Id { get; set; }
            public string TableName { get; set; } = string.Empty;
            public string ServiceId { get; set; } = string.Empty;
            public short EntryKind { get; set; }
            public long? FeedVersion { get; set; }
            public int RecordCount { get; set; }
            public DateTime StampMin { get; set; }
            public DateTime StampMax { get; set; }
            public DateTime? BracketMin { get; set; }
            public DateTime? BracketMax { get; set; }
            public DateTime? KeyMin { get; set; }
            public DateTime? KeyMax { get; set; }
            public short LocatorKind { get; set; }
            public byte[]? Locator { get; set; }
            public DateTime RecordCreationTimeUtc { get; set; }
        }

        /// <summary>
        /// Each statement, in one engine's dialect.
        /// </summary>
        internal sealed record Statements(string ReadPage, string ReadEntry, string ReadHighestId, string ReadHighestPurgedId, string ReadIssuedIdentity, string PurgeConsumed)
        {
            const string PgColumns = "\"id\", \"TableName\", \"ServiceId\", \"EntryKind\", \"FeedVersion\", \"RecordCount\", \"StampMin\", \"StampMax\", \"BracketMin\", \"BracketMax\", \"KeyMin\", \"KeyMax\", \"LocatorKind\", \"Locator\", \"RecordCreationTimeUtc\"";
            const string MsColumns = "[id], [TableName], [ServiceId], [EntryKind], [FeedVersion], [RecordCount], [StampMin], [StampMax], [BracketMin], [BracketMax], [KeyMin], [KeyMax], [LocatorKind], [Locator], [RecordCreationTimeUtc]";

            public static Statements For(DataAccessProviderType providerType) => providerType switch
            {
                DataAccessProviderType.PostgreSQL => PostgreSql,
                DataAccessProviderType.SQLServer => SqlServer,
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported."),
            };

            static readonly Statements PostgreSql = new(
                ReadPage: $"SELECT {PgColumns} FROM gcap.\"BatchManifest\" WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId AND \"id\" > @AfterId ORDER BY \"id\" LIMIT @Limit;",
                ReadEntry: $"SELECT {PgColumns} FROM gcap.\"BatchManifest\" WHERE \"id\" = @Id;",
                ReadHighestId: "SELECT MAX(\"id\") FROM gcap.\"BatchManifest\" WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId;",
                ReadHighestPurgedId: "SELECT MAX(\"LastManifestId\") FROM gcap.\"PurgeSummary\" WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId;",
                // NULL until the identity's sequence first issues a value.
                ReadIssuedIdentity: "SELECT pg_sequence_last_value(pg_get_serial_sequence('gcap.\"BatchManifest\"', 'id')::regclass);",
                PurgeConsumed: "WITH consumed AS (SELECT \"id\" FROM gcap.\"BatchManifest\" WHERE \"TableName\" = @TableName AND \"ServiceId\" = @ServiceId AND \"id\" <= @ThroughId ORDER BY \"id\" LIMIT @MaxRows) " +
                    "DELETE FROM gcap.\"BatchManifest\" m USING consumed WHERE m.\"id\" = consumed.\"id\";");

            static readonly Statements SqlServer = new(
                ReadPage: $"SELECT TOP (@Limit) {MsColumns} FROM [gcap].[BatchManifest] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId AND [id] > @AfterId ORDER BY [id];",
                ReadEntry: $"SELECT {MsColumns} FROM [gcap].[BatchManifest] WHERE [id] = @Id;",
                ReadHighestId: "SELECT MAX([id]) FROM [gcap].[BatchManifest] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId;",
                ReadHighestPurgedId: "SELECT MAX([LastManifestId]) FROM [gcap].[PurgeSummary] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId;",
                // NULL until the identity first issues a value; IDENT_CURRENT would return the seed instead.
                ReadIssuedIdentity: "SELECT CONVERT(bigint, [last_value]) FROM sys.identity_columns WHERE [object_id] = OBJECT_ID(N'[gcap].[BatchManifest]') AND [name] = N'id';",
                PurgeConsumed: "DELETE TOP (@MaxRows) FROM [gcap].[BatchManifest] WHERE [TableName] = @TableName AND [ServiceId] = @ServiceId AND [id] <= @ThroughId; SELECT @@ROWCOUNT;");
        }
    }
}
