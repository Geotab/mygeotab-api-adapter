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

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Writes generated rows into one of the adapter's tables as fast as the engine takes them, for the volume databases
    /// only: PostgreSQL's binary COPY, and SQL Server's bulk copy under a table lock. The columns not listed take their
    /// defaults or NULL. Constraints are checked as the rows go in, so SQL Server's foreign keys stay trusted and the
    /// plans measured afterwards are the ones a customer's database gets.
    /// </summary>
    static class VolumeBulkLoader
    {
        /// <summary>
        /// The rows SQL Server's bulk copy is given at a time.
        /// </summary>
        const int SqlServerChunkRows = 100_000;

        /// <summary>
        /// A column the loader writes: its name, its PostgreSQL type, and the .NET type SQL Server's bulk copy is given.
        /// </summary>
        public sealed record Column(string Name, NpgsqlDbType PostgreSqlType, Type ClrType);

        /// <summary>
        /// Writes <paramref name="rows"/> into <paramref name="table"/>, each row's values in <paramref name="columns"/>'
        /// order, in one transaction; returns how many it wrote. A <see cref="DateTime"/> must be of kind Unspecified, as
        /// the adapter's are.
        /// </summary>
        public static async Task<long> LoadAsync<TRow>(DbConnection connection, string provider, string table, IReadOnlyList<Column> columns, IEnumerable<TRow> rows, Func<TRow, object[]> values, CancellationToken token)
        {
            return provider == "SQLServer"
                ? await LoadSqlServerAsync((SqlConnection)connection, table, columns, rows, values, token)
                : await LoadPostgreSqlAsync((NpgsqlConnection)connection, table, columns, rows, values, token);
        }

        static async Task<long> LoadPostgreSqlAsync<TRow>(NpgsqlConnection connection, string table, IReadOnlyList<Column> columns, IEnumerable<TRow> rows, Func<TRow, object[]> values, CancellationToken token)
        {
            var copy = $"COPY public.\"{table}\" ({string.Join(", ", columns.Select(column => $"\"{column.Name}\""))}) FROM STDIN (FORMAT BINARY)";
            long written = 0;
            await using var importer = await connection.BeginBinaryImportAsync(copy, token);
            foreach (var row in rows)
            {
                var rowValues = values(row);
                await importer.StartRowAsync(token);
                for (var i = 0; i < columns.Count; i++)
                {
                    if (rowValues[i] is null)
                    {
                        await importer.WriteNullAsync(token);
                    }
                    else
                    {
                        await importer.WriteAsync(rowValues[i], columns[i].PostgreSqlType, token);
                    }
                }
                written++;
            }
            await importer.CompleteAsync(token);
            return written;
        }

        static async Task<long> LoadSqlServerAsync<TRow>(SqlConnection connection, string table, IReadOnlyList<Column> columns, IEnumerable<TRow> rows, Func<TRow, object[]> values, CancellationToken token)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints, transaction)
            {
                DestinationTableName = $"[dbo].[{table}]",
                BatchSize = SqlServerChunkRows,
                BulkCopyTimeout = 0,
            };
            using var chunk = new DataTable();
            foreach (var column in columns)
            {
                chunk.Columns.Add(column.Name, column.ClrType);
                bulkCopy.ColumnMappings.Add(column.Name, column.Name);
            }
            long written = 0;
            foreach (var row in rows)
            {
                chunk.Rows.Add(values(row).Select(value => value ?? DBNull.Value).ToArray());
                written++;
                if (chunk.Rows.Count == SqlServerChunkRows)
                {
                    await bulkCopy.WriteToServerAsync(chunk, token);
                    chunk.Clear();
                }
            }
            if (chunk.Rows.Count != 0)
            {
                await bulkCopy.WriteToServerAsync(chunk, token);
            }
            await transaction.CommitAsync(token);
            return written;
        }
    }
}
