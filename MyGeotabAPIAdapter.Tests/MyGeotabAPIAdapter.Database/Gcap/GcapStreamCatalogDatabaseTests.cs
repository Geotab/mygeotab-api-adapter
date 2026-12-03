using Dapper;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Holds <see cref="GcapStreamCatalog"/> to a real adapter database: each streamed table has its key and stamp
    /// columns, and no column rounds more coarsely than the bounds the manifest widens it to. A key column that kept
    /// fewer digits than its <see cref="GcapKeyPrecision"/> assumes could round a row's key past the batch's KeyMax, and
    /// the Cloud Analytics Publisher would never read that row. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapStreamCatalogDatabaseTests
    {
        sealed class ColumnType
        {
            public string DataType { get; set; }
            public int? DatetimePrecision { get; set; }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EachStreamsColumns_ExistAndKeepAtLeastTheCatalogsPrecision(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var schema = provider == "PostgreSQL" ? "public" : "dbo";
            var problems = new List<string>();

            foreach (var stream in GcapStreamCatalog.Streams)
            {
                var stamp = await ReadColumnTypeAsync(connection, schema, stream.TableName, stream.StampColumn);
                CheckRoundingStep(problems, stream.TableName, stream.StampColumn, stamp, TimeSpan.TicksPerMicrosecond);
                if (stream.KeyColumn != null)
                {
                    var key = await ReadColumnTypeAsync(connection, schema, stream.TableName, stream.KeyColumn);
                    CheckRoundingStep(problems, stream.TableName, stream.KeyColumn, key, (long)stream.KeyPrecision.Value);
                }
            }

            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        static async Task<ColumnType> ReadColumnTypeAsync(DbConnection connection, string schema, string table, string column)
        {
            const string sql = "SELECT DATA_TYPE AS DataType, CAST(DATETIME_PRECISION AS int) AS DatetimePrecision FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @Schema AND TABLE_NAME = @Table AND COLUMN_NAME = @Column;";
            return await connection.QuerySingleOrDefaultAsync<ColumnType>(sql, new { Schema = schema, Table = table, Column = column });
        }

        /// <summary>
        /// Records a problem unless the column is a date-time type whose rounding step is at most
        /// <paramref name="allowedStepTicks"/>: PostgreSQL's timestamp or SQL Server's datetime2, with p fractional digits,
        /// rounds to 10^(7 - p) ticks. Any other type (SQL Server's datetime rounds to 1/300 s) is a problem.
        /// </summary>
        static void CheckRoundingStep(List<string> problems, string table, string column, ColumnType columnType, long allowedStepTicks)
        {
            if (columnType == null)
            {
                problems.Add($"{table}.{column} doesn't exist.");
                return;
            }
            if (columnType.DataType is not ("timestamp without time zone" or "datetime2") || columnType.DatetimePrecision is not int digits)
            {
                problems.Add($"{table}.{column} is {columnType.DataType}, not a timestamp or datetime2.");
                return;
            }
            var stepTicks = (long)Math.Pow(10, 7 - digits);
            if (stepTicks > allowedStepTicks)
            {
                problems.Add($"{table}.{column} keeps {digits} fractional digits, so it rounds to {stepTicks} ticks, coarser than the {allowedStepTicks} ticks the manifest widens it to.");
            }
        }
    }
}
