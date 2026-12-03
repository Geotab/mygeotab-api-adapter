using Dapper.Contrib.Extensions;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database.DataAccess
{
    /// <summary>
    /// The insert-only feed tables whose stored ids <see cref="IStoredFeedRecordIdReader"/> reads.
    /// </summary>
    public enum StoredFeedRecordTable { FaultData2, StatusData2, LogRecords2, AuditLogs2, BinaryData2 }

    /// <summary>
    /// Interface for a class that finds which of a batch's records an insert-only feed table already holds. Used only after the batch's write failed on a duplicate key, never on the normal path.
    /// </summary>
    public interface IStoredFeedRecordIdReader
    {
        /// <summary>
        /// Returns the ids, among <paramref name="records"/>, that <paramref name="table"/> already holds, read on the current unit of work's bulk connection and transaction, where the batch's rows are written. The match is on id within the records' DateTime range, which holds every row that can conflict on the table's primary key, of which DateTime is a part, and lets the partitions outside it be skipped; on SQL Server, the tables with a unique index on id (FaultData2, StatusData2 and LogRecords2) are matched on id alone, which also finds a row that the index rejects a record for. One query for each 1,000 records.
        /// </summary>
        /// <typeparam name="TId">The type of the table's ids: <see cref="long"/>, or <see cref="Guid"/> for AuditLogs2 and BinaryData2.</typeparam>
        /// <param name="context">The unit of work context whose unit of work writes the batch.</param>
        /// <param name="table">The table.</param>
        /// <param name="records">The id and DateTime of each of the batch's records.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="ArgumentException"><typeparamref name="TId"/> is not the type of <paramref name="table"/>'s ids.</exception>
        Task<HashSet<TId>> GetStoredIdsAsync<TId>(IDatabaseUnitOfWorkContext context, StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> records, CancellationToken cancellationToken) where TId : struct, IEquatable<TId>;
    }

    /// <summary>
    /// The <see cref="IStoredFeedRecordIdReader"/>. Every parameter has an explicit type: PostgreSQL's DateTime columns are timestamp without time zone, and a UTC value sent untyped would be compared as timestamptz, through the session's time zone, which can shift the result and defeats partition pruning.
    /// </summary>
    public sealed class StoredFeedRecordIdReader : IStoredFeedRecordIdReader
    {
        // The id list size the adapter already uses for an id list (GcapManifestPurger), well under SQL Server's 2,100 parameters.
        internal const int ChunkSize = 1000;

        // PostgreSQL stores FaultData2's DateTime to 100 microseconds (timestamp(4)), so a stored value can round past a record's own; the range is widened to cover it.
        internal static readonly TimeSpan RangeMargin = TimeSpan.FromMilliseconds(1);

        /// <inheritdoc/>
        public async Task<HashSet<TId>> GetStoredIdsAsync<TId>(IDatabaseUnitOfWorkContext context, StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> records, CancellationToken cancellationToken) where TId : struct, IEquatable<TId>
        {
            RequireIdType<TId>(table);
            ArgumentNullException.ThrowIfNull(records);
            var storedIds = new HashSet<TId>();
            if (records.Count == 0)
            {
                return storedIds;
            }
            ArgumentNullException.ThrowIfNull(context);

            var (connection, transaction) = GcapConnections.GetBulk(context);
            // No command wrap: the transaction policy that runs the unit of work owns the retries, as it does for the batch manifest's command. A timeout is recorded for
            // that policy, as a command wrap would record it, so that a failed rollback that replaces it doesn't make it a lost connection.
            var commandTimeoutSeconds = DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true);
            await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(async () =>
            {
                foreach (var chunk in Chunk(records))
                {
                    await using var command = connection.CreateCommand();
                    PopulateCommand(command, transaction, context.ProviderType, table, chunk, commandTimeoutSeconds);
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        storedIds.Add(await reader.GetFieldValueAsync<TId>(0, cancellationToken));
                    }
                }
            });
            return storedIds;
        }

        /// <summary>
        /// Throws an <see cref="ArgumentException"/> unless <typeparamref name="TId"/> is the type of <paramref name="table"/>'s ids.
        /// </summary>
        internal static void RequireIdType<TId>(StoredFeedRecordTable table)
        {
            var idType = IdTypeOf(table);
            if (typeof(TId) != idType)
            {
                throw new ArgumentException($"The ids of the {TableNameOf(table)} table are of type {idType.Name}, not {typeof(TId).Name}.", nameof(table));
            }
        }

        /// <summary>
        /// Orders <paramref name="records"/> by DateTime and cuts them into lists of at most <see cref="ChunkSize"/>, so that each command covers a narrow range.
        /// </summary>
        internal static List<List<(TId Id, DateTime DateTime)>> Chunk<TId>(IReadOnlyList<(TId Id, DateTime DateTime)> records)
        {
            return records.OrderBy(record => record.DateTime).Chunk(ChunkSize).Select(chunk => chunk.ToList()).ToList();
        }

        /// <summary>
        /// Gives <paramref name="command"/> the query for the ids of <paramref name="chunk"/> that <paramref name="table"/> holds, and its typed parameters: each id once, and, where the query has one, the chunk's DateTime range widened by <see cref="RangeMargin"/>.
        /// </summary>
        internal static void PopulateCommand<TId>(DbCommand command, DbTransaction transaction, DataAccessProviderType providerType, StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> chunk, int commandTimeoutSeconds)
        {
            RequireIdType<TId>(table);
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            command.Parameters.Clear();

            var ids = chunk.Select(record => record.Id).Distinct().ToArray();
            var (dateTimeFrom, dateTimeTo) = RangeOf(chunk);
            var isGuidTable = IdTypeOf(table) == typeof(Guid);
            switch (providerType)
            {
                case DataAccessProviderType.PostgreSQL:
                    var postgreSqlTableName = SqlMapperExtensions.FormatTableNameForSql(TableNameOf(table), "npgsqlconnection");
                    command.CommandText = $"SELECT \"id\" FROM {postgreSqlTableName} WHERE \"id\" = ANY(@Ids) AND \"DateTime\" >= @DateTimeFrom AND \"DateTime\" <= @DateTimeTo;";
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlParameter("Ids", NpgsqlDbType.Array | (isGuidTable ? NpgsqlDbType.Uuid : NpgsqlDbType.Bigint), ids));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("DateTimeFrom", dateTimeFrom));
                    command.Parameters.Add(GcapManifestWriter.NewNpgsqlTimestampParameter("DateTimeTo", dateTimeTo));
                    break;

                case DataAccessProviderType.SQLServer:
                    var sqlServerTableName = SqlMapperExtensions.FormatTableNameForSql(TableNameOf(table), "sqlconnection");
                    var idParameterNames = ids.Select((_, index) => $"@Id{index}").ToArray();
                    // OPENJSON or a table-valued parameter would need a database compatibility level or a type that the adapter doesn't otherwise require.
                    var commandText = $"SELECT [id] FROM {sqlServerTableName} WHERE [id] IN ({string.Join(", ", idParameterNames)})";
                    for (var index = 0; index < ids.Length; index++)
                    {
                        command.Parameters.Add(GcapManifestWriter.NewSqlParameter(idParameterNames[index], isGuidTable ? SqlDbType.UniqueIdentifier : SqlDbType.BigInt, ids[index]));
                    }
                    // AuditLogs2 and BinaryData2 have no index on id alone: the range lets their partitions outside it be skipped.
                    if (isGuidTable)
                    {
                        commandText += " AND [DateTime] >= @DateTimeFrom AND [DateTime] <= @DateTimeTo";
                        command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@DateTimeFrom", dateTimeFrom));
                        command.Parameters.Add(GcapManifestWriter.NewSqlDateTime2Parameter("@DateTimeTo", dateTimeTo));
                    }
                    command.CommandText = commandText + ";";
                    break;

                default:
                    throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
            }
        }

        /// <summary>
        /// The least and greatest DateTime of <paramref name="chunk"/>, each widened by <see cref="RangeMargin"/>, within DateTime's bounds.
        /// </summary>
        static (DateTime From, DateTime To) RangeOf<TId>(IReadOnlyList<(TId Id, DateTime DateTime)> chunk)
        {
            var least = chunk.Min(record => record.DateTime);
            var greatest = chunk.Max(record => record.DateTime);
            var from = least.Ticks - DateTime.MinValue.Ticks < RangeMargin.Ticks ? DateTime.MinValue : least - RangeMargin;
            var to = DateTime.MaxValue.Ticks - greatest.Ticks < RangeMargin.Ticks ? DateTime.MaxValue : greatest + RangeMargin;
            return (from, to);
        }

        static Type IdTypeOf(StoredFeedRecordTable table)
        {
            return table switch
            {
                StoredFeedRecordTable.FaultData2 or StoredFeedRecordTable.StatusData2 or StoredFeedRecordTable.LogRecords2 => typeof(long),
                StoredFeedRecordTable.AuditLogs2 or StoredFeedRecordTable.BinaryData2 => typeof(Guid),
                _ => throw new ArgumentOutOfRangeException(nameof(table), table, null)
            };
        }

        // The names the entity persisters write these tables by (each model's [Table] attribute), so that the read finds the table the write uses. The enum is the only input, so no caller's text reaches the query.
        static string TableNameOf(StoredFeedRecordTable table)
        {
            return table switch
            {
                StoredFeedRecordTable.FaultData2 => "FaultData2",
                StoredFeedRecordTable.StatusData2 => "StatusData2",
                StoredFeedRecordTable.LogRecords2 => "LogRecords2",
                StoredFeedRecordTable.AuditLogs2 => "AuditLogs2",
                StoredFeedRecordTable.BinaryData2 => "BinaryData2",
                _ => throw new ArgumentOutOfRangeException(nameof(table), table, null)
            };
        }
    }
}
