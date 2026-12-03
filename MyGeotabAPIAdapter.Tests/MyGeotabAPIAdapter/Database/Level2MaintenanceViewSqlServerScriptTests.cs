using System.Text.RegularExpressions;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the SQL Server Level 2 maintenance view, <c>[dbo].[vwStatsForLevel2DBMaintenance]</c>, in the cumulative script
    /// and the 5.3.0.0 upgrade, the last definition along the upgrade path.
    /// <para>
    /// The view leaves out the indexes of tables whose names begin with stg_ (the staging tables). Each merge empties its
    /// staging table with TRUNCATE TABLE, so rebuilding or reorganizing one of its indexes is pointless. The filter must be in
    /// the view's code, not only in a comment, and both install paths must store the same view, description included.
    /// </para>
    /// <para>
    /// The view also lists only the indexes that the statements Level 2 issues can act on: row-store clustered and
    /// nonclustered indexes (sys.indexes.type 1 and 2) that allow page locks, and columnstore indexes (types 5 and 6, which
    /// report page locks off but can be rebuilt and reorganized). An XML or spatial index (types 3 and 4) on a partitioned
    /// table can't be rebuilt or reorganized one partition at a time (error 7731), and an index with ALLOW_PAGE_LOCKS = OFF
    /// can't be reorganized (error 1943); one such statement failed the whole Level 2 run. RawPartitionStats's WHERE clause
    /// must be exactly <see cref="ExpectedRawPartitionStatsWhere"/>, which the Geotab DIG Adapter's view shares.
    /// </para>
    /// </summary>
    public class Level2MaintenanceViewSqlServerScriptTests
    {
        const string ViewName = "[dbo].[vwStatsForLevel2DBMaintenance]";

        /// <summary>
        /// The view's whole batch in the named script, as SQL Server stores it (every comment line between the GO before it
        /// and its CREATE line included), with CREATE OR ALTER read as CREATE: see
        /// <see cref="Level1MaintenanceViewScriptTests.ReadWholeBatch"/>.
        /// </summary>
        static string ReadDescribedBatch(string fileName) => Level1MaintenanceViewScriptTests.ReadWholeBatch(fileName, "VIEW", ViewName);

        static string CodeOnly(string batch) => Regex.Replace(batch, @"--[^\n]*", "");

        [Fact]
        public void TheCumulativeScriptAndThe530UpgradeDefineTheSameView()
        {
            Assert.Equal(ReadDescribedBatch("MSSQL_CumulativeSchemaCreation.sql"), ReadDescribedBatch("MSSQL_5.3.0.0_Upgrade.sql"));
        }

        [Theory]
        [InlineData("MSSQL_CumulativeSchemaCreation.sql")]
        [InlineData("MSSQL_5.3.0.0_Upgrade.sql")]
        public void TheViewLeavesOutTheStagingTables(string fileName)
        {
            var code = CodeOnly(ReadDescribedBatch(fileName));
            var dboTables = Regex.Match(code, @"\bWITH\s+DboTables\s+AS\s*\((?<query>.*?)\)\s*,\s*RawPartitionStats\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);

            Assert.True(dboTables.Success, $"{ViewName} in {fileName}: no DboTables CTE found.");
            Assert.True(Regex.IsMatch(dboTables.Groups["query"].Value, @"\bWHERE\s+sch\.name\s*=\s*'dbo'\s+AND\s+obj\.type\s*=\s*'U'\s+AND\s+obj\.name\s+NOT\s+LIKE\s+N'stg\[_\]%'\s*$", RegexOptions.IgnoreCase),
                $"{ViewName} in {fileName} does not leave the staging tables (stg_) out of its DboTables CTE.");
        }

        /// <summary>
        /// RawPartitionStats's WHERE clause, the only place the view filters sys.indexes, with its comments removed, its
        /// identifier brackets dropped and every whitespace run read as one space: heaps and other allocation units left out,
        /// and only the index types and page-lock settings Level 2's statements can act on kept.
        /// </summary>
        internal const string ExpectedRawPartitionStatsWhere =
            "ps.index_id > 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA' AND ((idx.type IN (1, 2) AND idx.allow_page_locks = 1) OR idx.type IN (5, 6))";

        /// <summary>
        /// Null when the batch's RawPartitionStats WHERE clause is <see cref="ExpectedRawPartitionStatsWhere"/>, otherwise
        /// what is wrong with it. Shared with the Geotab DIG Adapter's view, whose identifiers are bracketed.
        /// </summary>
        internal static string FindIndexFilterProblem(string viewName, string fileName, string batch)
        {
            var code = CodeOnly(batch);
            var rawPartitionStats = Regex.Match(code, @"\bRawPartitionStats\s+AS\s*\((?<query>.*?)\)\s*,\s*PartitionStats\s+AS\b", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (rawPartitionStats.Success == false)
            {
                return $"{viewName} in {fileName}: no RawPartitionStats CTE found.";
            }
            var where = Regex.Match(rawPartitionStats.Groups["query"].Value, @"\bWHERE\b(?<clause>.*)$", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (where.Success == false)
            {
                return $"{viewName} in {fileName}: RawPartitionStats has no WHERE clause, so it lists every index type.";
            }
            var clause = Regex.Replace(where.Groups["clause"].Value.Replace("[", "").Replace("]", ""), @"\s+", " ").Trim();
            if (clause != ExpectedRawPartitionStatsWhere)
            {
                return $"{viewName} in {fileName}: RawPartitionStats's WHERE clause is \"{clause}\", but it must be \"{ExpectedRawPartitionStatsWhere}\", "
                    + "so that only the indexes Level 2's REBUILD and REORGANIZE statements can act on are listed.";
            }
            return null;
        }

        [Theory]
        [InlineData("MSSQL_CumulativeSchemaCreation.sql")]
        [InlineData("MSSQL_5.3.0.0_Upgrade.sql")]
        public void TheViewListsOnlyTheIndexesLevel2CanMaintain(string fileName)
        {
            var problem = FindIndexFilterProblem(ViewName, fileName, ReadDescribedBatch(fileName));

            Assert.True(problem == null, problem);
        }

        /// <summary>
        /// Each change to the shipped filter that would list an index Level 2 can't maintain, or leave out one it can.
        /// </summary>
        public static TheoryData<string, string, string> FilterPerturbations => new()
        {
            { "filter removed", "      AND ((idx.type IN (1, 2) AND idx.allow_page_locks = 1) OR idx.type IN (5, 6))\n", "" },
            { "XML indexes (type 3) added", "idx.type IN (1, 2) AND", "idx.type IN (1, 2, 3) AND" },
            { "spatial indexes (type 4) added", "OR idx.type IN (5, 6))", "OR idx.type IN (4, 5, 6))" },
            { "page-lock term dropped", "(idx.type IN (1, 2) AND idx.allow_page_locks = 1)", "(idx.type IN (1, 2))" },
            { "OR and AND swapped", "AND idx.allow_page_locks = 1) OR idx.type IN (5, 6))", "OR idx.allow_page_locks = 1) AND idx.type IN (5, 6))" },
            { "filter moved into a comment", "      AND ((idx.type IN (1, 2)", "      -- AND ((idx.type IN (1, 2)" },
        };

        [Theory]
        [MemberData(nameof(FilterPerturbations))]
        public void TheFilterCheckFails_WhenTheFilterIsChanged(string change, string shipped, string perturbed)
        {
            foreach (var fileName in new[] { "MSSQL_CumulativeSchemaCreation.sql", "MSSQL_5.3.0.0_Upgrade.sql" })
            {
                var batch = ReadDescribedBatch(fileName);
                Assert.True(batch.Contains(shipped, System.StringComparison.Ordinal), $"{fileName}: the text to change ({change}) is not in the shipped view; update this perturbation.");
                var problem = FindIndexFilterProblem(ViewName, fileName, batch.Replace(shipped, perturbed));
                Assert.True(problem != null, $"{fileName}: the filter check passed with the {change}.");
            }
        }
    }
}
