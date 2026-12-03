#nullable enable
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The <see cref="IGcapManifestWriter"/>. Every parameter has an explicit type: a driver's default for a
    /// <see cref="DateTime"/> (SQL Server's <c>datetime</c>, or PostgreSQL's <c>timestamptz</c> for a UTC value) would
    /// round or shift the widened bounds in transit.
    /// </summary>
    public class GcapManifestWriter : IGcapManifestWriter
    {
        static readonly string[] insertColumnNames =
        {
            "TableName", "ServiceId", "EntryKind", "FeedVersion", "RecordCount", "StampMin", "StampMax", "BracketMin", "BracketMax", "KeyMin", "KeyMax", "LocatorKind", "Locator"
        };

        static readonly string postgreSqlInsertSql = BuildInsertSql(DataAccessProviderType.PostgreSQL, false);
        static readonly string postgreSqlInsertWithBracketSql = BuildInsertSql(DataAccessProviderType.PostgreSQL, true);
        static readonly string sqlServerInsertSql = BuildInsertSql(DataAccessProviderType.SQLServer, false);
        static readonly string sqlServerInsertWithBracketSql = BuildInsertSql(DataAccessProviderType.SQLServer, true);

        /// <inheritdoc/>
        public async Task InsertBatchEntryAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, GcapManifestEntry entry, int commandTimeoutSeconds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(entry);

            await using var command = connection.CreateCommand();
            PopulateInsertCommand(command, transaction, providerType, entry, commandTimeoutSeconds);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<DateTime> ReadDatabaseUtcNowAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, int commandTimeoutSeconds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(connection);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            command.CommandText = GetDatabaseUtcNowSql(providerType);
            var databaseUtcNow = await command.ExecuteScalarAsync(cancellationToken);
            return DateTime.SpecifyKind((DateTime)databaseUtcNow!, DateTimeKind.Unspecified);
        }

        /// <summary>
        /// Returns the statement that reads the database's clock in UTC at the moment of the call. PostgreSQL's now()
        /// would return the transaction's start instead.
        /// </summary>
        internal static string GetDatabaseUtcNowSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL => "SELECT clock_timestamp() AT TIME ZONE 'UTC';",
                DataAccessProviderType.SQLServer => "SELECT SYSUTCDATETIME();",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Gives <paramref name="command"/> the insert statement for <paramref name="entry"/> and its typed parameters.
        /// </summary>
        internal static void PopulateInsertCommand(DbCommand command, DbTransaction? transaction, DataAccessProviderType providerType, GcapManifestEntry entry, int commandTimeoutSeconds)
        {
            var hasBracket = entry.BracketMin != null;
            command.Transaction = transaction;
            command.CommandTimeout = commandTimeoutSeconds;
            command.Parameters.Clear();

            switch (providerType)
            {
                case DataAccessProviderType.PostgreSQL:
                    command.CommandText = hasBracket ? postgreSqlInsertWithBracketSql : postgreSqlInsertSql;
                    command.Parameters.Add(NewNpgsqlParameter("TableName", NpgsqlDbType.Varchar, entry.Stream.TableName));
                    command.Parameters.Add(NewNpgsqlParameter("ServiceId", NpgsqlDbType.Varchar, entry.Stream.ServiceId));
                    command.Parameters.Add(NewNpgsqlParameter("EntryKind", NpgsqlDbType.Smallint, entry.EntryKind));
                    command.Parameters.Add(NewNpgsqlParameter("FeedVersion", NpgsqlDbType.Bigint, entry.FeedVersion));
                    command.Parameters.Add(NewNpgsqlParameter("RecordCount", NpgsqlDbType.Integer, entry.RecordCount));
                    command.Parameters.Add(NewNpgsqlTimestampParameter("StampMin", entry.StampMin));
                    command.Parameters.Add(NewNpgsqlTimestampParameter("StampMax", entry.StampMax));
                    command.Parameters.Add(NewNpgsqlTimestampParameter("BracketMin", entry.BracketMin));
                    command.Parameters.Add(NewNpgsqlTimestampParameter("KeyMin", entry.KeyMin));
                    command.Parameters.Add(NewNpgsqlTimestampParameter("KeyMax", entry.KeyMax));
                    command.Parameters.Add(NewNpgsqlParameter("LocatorKind", NpgsqlDbType.Smallint, (short)entry.Locator.Kind));
                    command.Parameters.Add(NewNpgsqlParameter("Locator", NpgsqlDbType.Bytea, entry.LocatorBytes));
                    break;

                case DataAccessProviderType.SQLServer:
                    command.CommandText = hasBracket ? sqlServerInsertWithBracketSql : sqlServerInsertSql;
                    command.Parameters.Add(NewSqlParameter("@TableName", SqlDbType.NVarChar, entry.Stream.TableName, 100));
                    command.Parameters.Add(NewSqlParameter("@ServiceId", SqlDbType.NVarChar, entry.Stream.ServiceId, 50));
                    command.Parameters.Add(NewSqlParameter("@EntryKind", SqlDbType.SmallInt, entry.EntryKind));
                    command.Parameters.Add(NewSqlParameter("@FeedVersion", SqlDbType.BigInt, entry.FeedVersion));
                    command.Parameters.Add(NewSqlParameter("@RecordCount", SqlDbType.Int, entry.RecordCount));
                    command.Parameters.Add(NewSqlDateTime2Parameter("@StampMin", entry.StampMin));
                    command.Parameters.Add(NewSqlDateTime2Parameter("@StampMax", entry.StampMax));
                    command.Parameters.Add(NewSqlDateTime2Parameter("@BracketMin", entry.BracketMin));
                    command.Parameters.Add(NewSqlDateTime2Parameter("@KeyMin", entry.KeyMin));
                    command.Parameters.Add(NewSqlDateTime2Parameter("@KeyMax", entry.KeyMax));
                    command.Parameters.Add(NewSqlParameter("@LocatorKind", SqlDbType.SmallInt, (short)entry.Locator.Kind));
                    command.Parameters.Add(NewSqlParameter("@Locator", SqlDbType.VarBinary, entry.LocatorBytes, -1));
                    break;

                default:
                    throw UnsupportedProvider(providerType);
            }
        }

        /// <summary>
        /// Builds the insert statement. BracketMax is the database's clock inside the statement plus the margin, on a
        /// refresh only; the statement never returns the row, so it needs no right beyond INSERT.
        /// </summary>
        static string BuildInsertSql(DataAccessProviderType providerType, bool hasBracket)
        {
            var marginSeconds = (int)GcapManifestEntry.BracketMargin.TotalSeconds;
            string Quote(string name) => providerType == DataAccessProviderType.PostgreSQL ? $"\"{name}\"" : $"[{name}]";
            string Value(string name) => name != "BracketMax"
                ? $"@{name}"
                : !hasBracket
                    ? "NULL"
                    : providerType == DataAccessProviderType.PostgreSQL
                        ? $"(clock_timestamp() AT TIME ZONE 'UTC') + INTERVAL '{marginSeconds} seconds'"
                        : $"DATEADD(SECOND, {marginSeconds}, SYSUTCDATETIME())";

            var table = GcapDatabaseObjectNames.Qualify(GcapDatabaseObjectNames.BatchManifestTableName, providerType);
            var columns = string.Join(", ", insertColumnNames.Select(Quote));
            var values = string.Join(", ", insertColumnNames.Select(Value));
            return $"INSERT INTO {table} ({columns}) VALUES ({values});";
        }

        internal static NpgsqlParameter NewNpgsqlParameter(string name, NpgsqlDbType type, object? value)
        {
            return new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value };
        }

        internal static NpgsqlParameter NewNpgsqlTimestampParameter(string name, DateTime? value)
        {
            // timestamp without time zone takes an Unspecified DateTime; Npgsql refuses a UTC one for this type.
            return NewNpgsqlParameter(name, NpgsqlDbType.Timestamp, value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : null);
        }

        internal static SqlParameter NewSqlParameter(string name, SqlDbType type, object? value, int size = 0)
        {
            var parameter = new SqlParameter(name, type) { Value = value ?? DBNull.Value };
            if (size != 0)
            {
                parameter.Size = size;
            }
            return parameter;
        }

        internal static SqlParameter NewSqlDateTime2Parameter(string name, DateTime? value)
        {
            var parameter = NewSqlParameter(name, SqlDbType.DateTime2, value);
            parameter.Scale = 7;
            return parameter;
        }

        static NotSupportedException UnsupportedProvider(DataAccessProviderType providerType)
        {
            return new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
        }
    }
}
