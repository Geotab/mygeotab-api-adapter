using Dapper;
using Npgsql;
using System;
using System.Data.Common;
using System.Globalization;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Skips a PostgreSQL database test whose rows must fall in the adapter's dated partitions. A row dated outside them lands
    /// in its table's DEFAULT partition, where the location batch functions, for one, don't look for unprocessed rows the
    /// same way, so the test would fail with a message that doesn't say why. A scratch database set up with one
    /// spManagePartitions call has only that call's batch of partitions: a call creates at most 180 and returns true while
    /// more remain. SQL Server has no DEFAULT partition, so a SQL Server test is never skipped here.
    /// </summary>
    static class PartitionCoverage
    {
        // Each partitioned table's dated partitions, from the lowest bound to the highest; then the narrowest span that every
        // table covers. A table with no dated partition gives nulls.
        const string CoverageSql = @"
SELECT MAX(t.lowest) AS ""Lowest"", MIN(t.highest) AS ""Highest"", COALESCE(bool_or(t.lowest IS NULL), true) AS ""AnyTableWithout""
FROM (
    SELECT pt.partrelid,
           MIN(substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid) FROM 'FROM \(''([^'']+)''\)')::timestamp) AS lowest,
           MAX(substring(pg_catalog.pg_get_expr(c.relpartbound, c.oid) FROM 'TO \(''([^'']+)''\)')::timestamp) AS highest
    FROM pg_catalog.pg_partitioned_table pt
    JOIN pg_catalog.pg_class p ON p.oid = pt.partrelid
    JOIN pg_catalog.pg_namespace n ON n.oid = p.relnamespace AND n.nspname = 'public'
    LEFT JOIN pg_catalog.pg_inherits i ON i.inhparent = pt.partrelid
    LEFT JOIN pg_catalog.pg_class c ON c.oid = i.inhrelid AND pg_catalog.pg_get_expr(c.relpartbound, c.oid) <> 'DEFAULT'
    GROUP BY pt.partrelid
) t;";

        sealed class Coverage
        {
            public DateTime? Lowest { get; set; }
            public DateTime? Highest { get; set; }
            public bool AnyTableWithout { get; set; }
        }

        /// <summary>
        /// On PostgreSQL, skips the test unless every partitioned table's dated partitions cover <paramref name="from"/> to
        /// <paramref name="to"/>, naming the remedy.
        /// </summary>
        public static async Task SkipUnlessPostgreSqlPartitionsCoverAsync(DbConnection connection, DbTransaction transaction, DateTime from, DateTime to)
        {
            if (connection is not NpgsqlConnection)
            {
                return;
            }
            var coverage = await connection.QuerySingleAsync<Coverage>(CoverageSql, transaction: transaction);
            if (coverage.AnyTableWithout == false && coverage.Lowest <= from && coverage.Highest > to)
            {
                return;
            }
            var covered = coverage.AnyTableWithout || coverage.Lowest == null || coverage.Highest == null
                ? "a partitioned table has no dated partition"
                : $"the dated partitions every partitioned table has cover {Day(coverage.Lowest.Value)} to {Day(coverage.Highest.Value)}";
            Assert.Skip($"This test writes rows dated {Day(from)} to {Day(to)}, and {covered}: rows outside them land in the DEFAULT partitions. Call spManagePartitions until it returns false, each call in its own transaction, on a database whose MinDateTimeUTC is no later than {Day(from)}.");
        }

        static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
