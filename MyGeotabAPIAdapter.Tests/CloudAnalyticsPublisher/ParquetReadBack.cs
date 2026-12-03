using DuckDB.NET.Data;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Reads Parquet files back through DuckDB, a reader independent of the library that wrote them: rows, the schema as
    /// the file declares it, row-group and column-chunk metadata, and the footer's key-value metadata. Timestamps are
    /// compared as <c>epoch_us</c> integers, so no session time zone takes part.
    /// </summary>
    static class ParquetReadBack
    {
        /// <summary>
        /// A leaf column as the file's schema declares it.
        /// </summary>
        public sealed record SchemaColumn(string Name, string Type, string Repetition, string ConvertedType, string LogicalType);

        /// <summary>
        /// A column chunk's metadata.
        /// </summary>
        public sealed record ColumnChunk(long RowGroup, long RowGroupRows, string Column, string StatsMin, string StatsMax, long? NullCount, string Compression, string Encodings);

        /// <summary>
        /// Runs <paramref name="sql"/> on an in-memory DuckDB and returns its rows, with each BLOB as a byte array.
        /// </summary>
        public static List<object[]> Query(string sql)
        {
            using var connection = new DuckDBConnection("Data Source=:memory:");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<object[]>();
            while (reader.Read())
            {
                var row = new object[reader.FieldCount];
                for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
                {
                    var value = reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);
                    if (value is Stream stream)
                    {
                        using var copy = new MemoryStream();
                        stream.CopyTo(copy);
                        value = copy.ToArray();
                    }
                    row[ordinal] = value;
                }
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>
        /// Returns <paramref name="path"/> as a DuckDB string literal.
        /// </summary>
        public static string Literal(string path)
        {
            return "'" + path.Replace("\\", "/").Replace("'", "''") + "'";
        }

        /// <summary>
        /// Returns the file's leaf columns, in order.
        /// </summary>
        public static List<SchemaColumn> Schema(string path)
        {
            return Query($"SELECT name, type, repetition_type, converted_type, CAST(logical_type AS VARCHAR) FROM parquet_schema({Literal(path)}) WHERE num_children IS NULL")
                .Select(row => new SchemaColumn((string)row[0], (string)row[1], (string)row[2], (string)row[3], (string)row[4]))
                .ToList();
        }

        /// <summary>
        /// Returns every column chunk's metadata, by row group then column.
        /// </summary>
        public static List<ColumnChunk> Metadata(string path)
        {
            return Query($"SELECT row_group_id, row_group_num_rows, path_in_schema, stats_min_value, stats_max_value, stats_null_count, compression, encodings FROM parquet_metadata({Literal(path)}) ORDER BY row_group_id, column_id")
                .Select(row => new ColumnChunk((long)row[0], (long)row[1], (string)row[2], (string)row[3], (string)row[4], (long?)row[5], (string)row[6], (string)row[7]))
                .ToList();
        }

        /// <summary>
        /// Returns the footer's key-value metadata.
        /// </summary>
        public static Dictionary<string, string> Footer(string path)
        {
            return Query($"SELECT decode(key), decode(value) FROM parquet_kv_metadata({Literal(path)})")
                .ToDictionary(row => (string)row[0], row => (string)row[1]);
        }

        /// <summary>
        /// Returns the file's <c>created_by</c>, row count, row-group count and column orders.
        /// </summary>
        public static (string CreatedBy, long Rows, long RowGroups, string ColumnOrders) FileMetadata(string path)
        {
            var row = Query($"SELECT created_by, num_rows, num_row_groups, CAST(column_orders AS VARCHAR) FROM parquet_file_metadata({Literal(path)})").Single();
            return ((string)row[0], (long)row[1], (long)row[2], (string)row[3]);
        }

        /// <summary>
        /// Returns a timestamp column's minimum and maximum statistics in each row group, as microseconds since 1970.
        /// </summary>
        public static List<(long Min, long Max)> TimestampStatistics(string path, string column)
        {
            return Query($"SELECT epoch_us(CAST(stats_min_value AS TIMESTAMPTZ)), epoch_us(CAST(stats_max_value AS TIMESTAMPTZ)) FROM parquet_metadata({Literal(path)}) WHERE path_in_schema = '{column}' ORDER BY row_group_id")
                .Select(row => ((long)row[0], (long)row[1]))
                .ToList();
        }

        /// <summary>
        /// Returns <paramref name="value"/> as whole microseconds since 1970, floored (toward the past on both sides of
        /// 1970), the way the published TIMESTAMP(MICROS) must hold it. Written independently of the publisher's own
        /// floor, so a test catches a change to it.
        /// </summary>
        public static long Microseconds(DateTime value)
        {
            var ticks = value.Ticks - DateTime.UnixEpoch.Ticks;
            var microseconds = ticks / TimeSpan.TicksPerMicrosecond;
            return ticks % TimeSpan.TicksPerMicrosecond < 0 ? microseconds - 1 : microseconds;
        }
    }
}
