#nullable enable
using Dapper;
using MyGeotabAPIAdapter.Database.DataAccess;
using NpgsqlTypes;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// What the safety-net purge removed from gcap.BatchManifest for one stream in one chunk, as written to
    /// gcap.PurgeSummary. The stamp bounds include the batches' brackets. <see cref="KeyRanges"/> is a JSON array of the
    /// batches' key windows, <c>[{"KeyMin":"2026-10-01T00:00:00.0000000Z","KeyMax":"..."}]</c>, sorted and merged where they
    /// overlap or lie within a day of each other, so that a repair reads those windows rather than one span widened by an
    /// outlier; null when no batch of the stream has keys.
    /// </summary>
    public sealed record GcapPurgeSummary(string TableName, string ServiceId, long FirstManifestId, long LastManifestId, int BatchCount, long RecordCountTotal,
        DateTime StampMin, DateTime StampMax, DateTime? KeyMin, DateTime? KeyMax, string? KeyRanges);

    /// <summary>
    /// Interface for the adapter's safety net for gcap.BatchManifest: it purges rows that nothing has consumed for longer
    /// than the configured age, recording in gcap.PurgeSummary what they covered, so that the Cloud Analytics Publisher can
    /// repair the gap. The publisher deletes every row it consumes at each cycle, so a row that old is one that nothing has
    /// consumed. The adapter calls it only with the batch manifest switched on.
    /// </summary>
    public interface IGcapManifestPurger
    {
        /// <summary>
        /// Purges the rows whose RecordCreationTimeUtc is more than <paramref name="maxAgeDays"/> days before the database's
        /// clock, oldest first, in chunks of at most 1,000 rows on a connection of its own. Each chunk is one transaction:
        /// one gcap.PurgeSummary row per stream in the chunk, then the delete.
        /// </summary>
        /// <param name="maxAgeDays">The age in days beyond which an unconsumed row is purged.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The summaries written, empty when nothing was old enough.</returns>
        Task<IReadOnlyList<GcapPurgeSummary>> PurgeExpiredAsync(int maxAgeDays, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// How often the adapter checks for manifest rows to purge.
    /// </summary>
    public static class GcapManifestPurgeSchedule
    {
        /// <summary>
        /// The least time between two checks.
        /// </summary>
        public const int IntervalMinutes = 60;

        /// <summary>
        /// Whether a check is due: none has been made yet, or the last was at least <see cref="IntervalMinutes"/> ago.
        /// </summary>
        public static bool IsDue(DateTime? lastCheckUtc, DateTime nowUtc)
        {
            return lastCheckUtc == null || nowUtc - lastCheckUtc.Value >= TimeSpan.FromMinutes(IntervalMinutes);
        }
    }

    /// <summary>
    /// The <see cref="IGcapManifestPurger"/>. Rows are taken in id order, which follows their creation order: each chunk
    /// is the first 1,000 rows' prefix of rows old enough, so the read is a seek on the primary key rather than a scan for
    /// RecordCreationTimeUtc, which has no index.
    /// </summary>
    public class GcapManifestPurger : IGcapManifestPurger
    {
        /// <summary>
        /// The most rows one chunk purges.
        /// </summary>
        internal const int ChunkSize = 1000;

        /// <summary>
        /// Key windows closer than this are merged.
        /// </summary>
        internal static readonly TimeSpan KeyWindowMergeGap = TimeSpan.FromDays(1);

        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;

        /// <summary>
        /// A manifest row as the purge reads it.
        /// </summary>
        internal sealed class ManifestRow
        {
            public long id { get; set; }
            public string TableName { get; set; } = "";
            public string ServiceId { get; set; } = "";
            public int RecordCount { get; set; }
            public DateTime StampMin { get; set; }
            public DateTime StampMax { get; set; }
            public DateTime? BracketMin { get; set; }
            public DateTime? BracketMax { get; set; }
            public DateTime? KeyMin { get; set; }
            public DateTime? KeyMax { get; set; }
            public bool IsExpired { get; set; }
        }

        sealed record KeyWindow(string KeyMin, string KeyMax);

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapManifestPurger"/> class.
        /// </summary>
        /// <param name="adapterContext">The context whose standalone connections the purge opens.</param>
        public GcapManifestPurger(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext)
        {
            this.adapterContext = adapterContext;
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<GcapPurgeSummary>> PurgeExpiredAsync(int maxAgeDays, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxAgeDays, 1);
            var providerType = adapterContext.ProviderType;
            var timeoutSeconds = adapterContext.TimeoutSecondsForDatabaseTasks;
            var readChunkSql = GetReadChunkSql(providerType);
            var deleteSql = GetDeleteSql(providerType);
            var written = new List<GcapPurgeSummary>();

            await using var connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            while (true)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                var rows = (await connection.QueryAsync<ManifestRow>(new CommandDefinition(readChunkSql, new { MaxAgeDays = maxAgeDays, ChunkSize }, transaction, timeoutSeconds, cancellationToken: cancellationToken))).AsList();
                var expiredRows = rows.TakeWhile(row => row.IsExpired).ToList();
                if (expiredRows.Count == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    break;
                }

                var summaries = Summarize(expiredRows);
                foreach (var summary in summaries)
                {
                    await using var command = connection.CreateCommand();
                    PopulateInsertSummaryCommand(command, transaction, providerType, summary, timeoutSeconds);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                await connection.ExecuteAsync(new CommandDefinition(deleteSql, new { Ids = expiredRows.Select(row => row.id).ToArray() }, transaction, timeoutSeconds, cancellationToken: cancellationToken));
                await transaction.CommitAsync(cancellationToken);
                written.AddRange(summaries);

                // A full chunk of old rows may have more behind it; otherwise the old rows have run out.
                if (expiredRows.Count < ChunkSize)
                {
                    break;
                }
            }
            return written;
        }

        /// <summary>
        /// Returns one summary per stream in <paramref name="rows"/>, in the order of each stream's first row.
        /// </summary>
        internal static IReadOnlyList<GcapPurgeSummary> Summarize(IReadOnlyList<ManifestRow> rows)
        {
            return rows
                .GroupBy(row => (row.TableName, row.ServiceId))
                .OrderBy(stream => stream.Min(row => row.id))
                .Select(stream =>
                {
                    var batches = stream.ToList();
                    var keyedBatches = batches.Where(row => row.KeyMin != null && row.KeyMax != null).ToList();
                    var keyWindows = keyedBatches.Count == 0 ? null : MergeKeyWindows(keyedBatches.Select(row => (row.KeyMin!.Value, row.KeyMax!.Value)));
                    return new GcapPurgeSummary(stream.Key.TableName, stream.Key.ServiceId,
                        batches.Min(row => row.id), batches.Max(row => row.id), batches.Count, batches.Sum(row => (long)row.RecordCount),
                        batches.Min(row => row.BracketMin is DateTime bracketMin && bracketMin < row.StampMin ? bracketMin : row.StampMin),
                        batches.Max(row => row.BracketMax is DateTime bracketMax && bracketMax > row.StampMax ? bracketMax : row.StampMax),
                        keyWindows?[0].Min, keyWindows?.Max(window => window.Max),
                        keyWindows == null ? null : FormatKeyRanges(keyWindows));
                })
                .ToList();
        }

        /// <summary>
        /// Sorts <paramref name="windows"/> and merges those that overlap or lie within <see cref="KeyWindowMergeGap"/> of
        /// each other.
        /// </summary>
        internal static IReadOnlyList<(DateTime Min, DateTime Max)> MergeKeyWindows(IEnumerable<(DateTime Min, DateTime Max)> windows)
        {
            var merged = new List<(DateTime Min, DateTime Max)>();
            foreach (var window in windows.OrderBy(window => window.Min).ThenBy(window => window.Max))
            {
                if (merged.Count != 0)
                {
                    var last = merged[^1];
                    var lastReach = last.Max > DateTime.MaxValue - KeyWindowMergeGap ? DateTime.MaxValue : last.Max + KeyWindowMergeGap;
                    if (window.Min <= lastReach)
                    {
                        merged[^1] = (last.Min, window.Max > last.Max ? window.Max : last.Max);
                        continue;
                    }
                }
                merged.Add(window);
            }
            return merged;
        }

        /// <summary>
        /// Returns <paramref name="windows"/> as gcap.PurgeSummary.KeyRanges' JSON.
        /// </summary>
        internal static string FormatKeyRanges(IReadOnlyList<(DateTime Min, DateTime Max)> windows)
        {
            static string Format(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            return JsonSerializer.Serialize(windows.Select(window => new KeyWindow(Format(window.Min), Format(window.Max))));
        }

        /// <summary>
        /// Returns the statement that reads the first rows in id order, each with whether it's old enough to purge.
        /// </summary>
        internal static string GetReadChunkSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT \"id\", \"TableName\", \"ServiceId\", \"RecordCount\", \"StampMin\", \"StampMax\", \"BracketMin\", \"BracketMax\", \"KeyMin\", \"KeyMax\", " +
                    "(\"RecordCreationTimeUtc\" < (clock_timestamp() AT TIME ZONE 'UTC') - make_interval(days => @MaxAgeDays)) AS \"IsExpired\" " +
                    "FROM gcap.\"BatchManifest\" ORDER BY \"id\" LIMIT @ChunkSize;",
                DataAccessProviderType.SQLServer =>
                    "SELECT TOP (@ChunkSize) [id], [TableName], [ServiceId], [RecordCount], [StampMin], [StampMax], [BracketMin], [BracketMax], [KeyMin], [KeyMax], " +
                    "CAST(CASE WHEN [RecordCreationTimeUtc] < DATEADD(DAY, -@MaxAgeDays, SYSUTCDATETIME()) THEN 1 ELSE 0 END AS bit) AS [IsExpired] " +
                    "FROM [gcap].[BatchManifest] ORDER BY [id];",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that deletes the rows whose ids it's given (@Ids).
        /// </summary>
        internal static string GetDeleteSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL => "DELETE FROM gcap.\"BatchManifest\" WHERE \"id\" = ANY(@Ids);",
                DataAccessProviderType.SQLServer => "DELETE FROM [gcap].[BatchManifest] WHERE [id] IN @Ids;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Gives <paramref name="command"/> the insert of <paramref name="summary"/>, with typed parameters, as the manifest
        /// writer binds its own.
        /// </summary>
        static void PopulateInsertSummaryCommand(DbCommand command, DbTransaction transaction, DataAccessProviderType providerType, GcapPurgeSummary summary, int commandTimeoutSeconds)
        {
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            switch (providerType)
            {
                case DataAccessProviderType.PostgreSQL:
                    command.CommandText = "INSERT INTO gcap.\"PurgeSummary\" (\"TableName\", \"ServiceId\", \"FirstManifestId\", \"LastManifestId\", \"BatchCount\", \"RecordCountTotal\", \"StampMin\", \"StampMax\", \"KeyMin\", \"KeyMax\", \"KeyRanges\") " +
                        "VALUES (@TableName, @ServiceId, @FirstManifestId, @LastManifestId, @BatchCount, @RecordCountTotal, @StampMin, @StampMax, @KeyMin, @KeyMax, @KeyRanges);";
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("TableName", NpgsqlDbType.Varchar, summary.TableName));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("ServiceId", NpgsqlDbType.Varchar, summary.ServiceId));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("FirstManifestId", NpgsqlDbType.Bigint, summary.FirstManifestId));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("LastManifestId", NpgsqlDbType.Bigint, summary.LastManifestId));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("BatchCount", NpgsqlDbType.Integer, summary.BatchCount));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("RecordCountTotal", NpgsqlDbType.Bigint, summary.RecordCountTotal));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("StampMin", summary.StampMin));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("StampMax", summary.StampMax));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("KeyMin", summary.KeyMin));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("KeyMax", summary.KeyMax));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("KeyRanges", NpgsqlDbType.Text, summary.KeyRanges));
                    break;

                case DataAccessProviderType.SQLServer:
                    command.CommandText = "INSERT INTO [gcap].[PurgeSummary] ([TableName], [ServiceId], [FirstManifestId], [LastManifestId], [BatchCount], [RecordCountTotal], [StampMin], [StampMax], [KeyMin], [KeyMax], [KeyRanges]) " +
                        "VALUES (@TableName, @ServiceId, @FirstManifestId, @LastManifestId, @BatchCount, @RecordCountTotal, @StampMin, @StampMax, @KeyMin, @KeyMax, @KeyRanges);";
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@TableName", SqlDbType.NVarChar, summary.TableName, 100));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@ServiceId", SqlDbType.NVarChar, summary.ServiceId, 50));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@FirstManifestId", SqlDbType.BigInt, summary.FirstManifestId));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@LastManifestId", SqlDbType.BigInt, summary.LastManifestId));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@BatchCount", SqlDbType.Int, summary.BatchCount));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@RecordCountTotal", SqlDbType.BigInt, summary.RecordCountTotal));
                    command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@StampMin", summary.StampMin));
                    command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@StampMax", summary.StampMax));
                    command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@KeyMin", summary.KeyMin));
                    command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@KeyMax", summary.KeyMax));
                    command.Parameters.Add(GcapManifestWriter.NewSqlParameter("@KeyRanges", SqlDbType.NVarChar, summary.KeyRanges, -1));
                    break;

                default:
                    throw UnsupportedProvider(providerType);
            }
        }

        static NotSupportedException UnsupportedProvider(DataAccessProviderType providerType)
        {
            return new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
        }
    }
}
