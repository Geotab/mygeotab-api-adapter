using System;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Guards the Geotab DIG Adapter's SQL Server Level 2 maintenance view, <c>[gda].[vwStatsForLevel2DigMaintenance]</c>, in
    /// the cumulative script and the 5.3.0.0 upgrade, the last definition along the upgrade path.
    /// <para>
    /// The view lists only the indexes that the statements Level 2 issues can act on: row-store clustered and nonclustered
    /// indexes (sys.indexes.type 1 and 2) that allow page locks, and columnstore indexes (types 5 and 6, which report page
    /// locks off but can be rebuilt and reorganized). An XML or spatial index (types 3 and 4) on a partitioned table can't be
    /// rebuilt or reorganized one partition at a time (error 7731), and an index with ALLOW_PAGE_LOCKS = OFF can't be
    /// reorganized (error 1943); one such statement failed the whole Level 2 run. The filter is the MyGeotab API Adapter's
    /// (<see cref="Level2MaintenanceViewSqlServerScriptTests.ExpectedRawPartitionStatsWhere"/>), and both install paths must
    /// store the same view, description included: SQL Server stores the comment lines before CREATE as part of it.
    /// </para>
    /// </summary>
    public class DigLevel2MaintenanceViewSqlServerScriptTests
    {
        const string ViewName = "[gda].[vwStatsForLevel2DigMaintenance]";
        const string CumulativeScript = "MSSQL_CumulativeSchemaCreation.sql";
        const string UpgradeScript = "MSSQL_5.3.0.0_Upgrade.sql";

        static string ReadDescribedBatch(string fileName) => DigLevel1MaintenanceViewScriptTests.ReadWholeBatch(fileName, "VIEW", ViewName);

        [Fact]
        public void TheCumulativeScriptAndThe530UpgradeDefineTheSameView()
        {
            Assert.Equal(ReadDescribedBatch(CumulativeScript), ReadDescribedBatch(UpgradeScript));
        }

        [Theory]
        [InlineData(CumulativeScript)]
        [InlineData(UpgradeScript)]
        public void TheViewListsOnlyTheIndexesLevel2CanMaintain(string fileName)
        {
            var problem = Level2MaintenanceViewSqlServerScriptTests.FindIndexFilterProblem(ViewName, fileName, ReadDescribedBatch(fileName));

            Assert.True(problem == null, problem);
        }

        /// <summary>
        /// Each change to the shipped filter that would list an index Level 2 can't maintain, or leave out one it can.
        /// </summary>
        public static TheoryData<string, string, string> FilterPerturbations => new()
        {
            { "filter removed", "      AND ((idx.[type] IN (1, 2) AND idx.[allow_page_locks] = 1) OR idx.[type] IN (5, 6))\n", "" },
            { "XML indexes (type 3) added", "idx.[type] IN (1, 2) AND", "idx.[type] IN (1, 2, 3) AND" },
            { "spatial indexes (type 4) added", "OR idx.[type] IN (5, 6))", "OR idx.[type] IN (4, 5, 6))" },
            { "page-lock term dropped", "(idx.[type] IN (1, 2) AND idx.[allow_page_locks] = 1)", "(idx.[type] IN (1, 2))" },
            { "OR and AND swapped", "AND idx.[allow_page_locks] = 1) OR idx.[type] IN (5, 6))", "OR idx.[allow_page_locks] = 1) AND idx.[type] IN (5, 6))" },
            { "filter moved into a comment", "      AND ((idx.[type] IN (1, 2)", "      -- AND ((idx.[type] IN (1, 2)" },
        };

        [Theory]
        [MemberData(nameof(FilterPerturbations))]
        public void TheFilterCheckFails_WhenTheFilterIsChanged(string change, string shipped, string perturbed)
        {
            foreach (var fileName in new[] { CumulativeScript, UpgradeScript })
            {
                var batch = ReadDescribedBatch(fileName);
                Assert.True(batch.Contains(shipped, StringComparison.Ordinal), $"{fileName}: the text to change ({change}) is not in the shipped view; update this perturbation.");
                var problem = Level2MaintenanceViewSqlServerScriptTests.FindIndexFilterProblem(ViewName, fileName, batch.Replace(shipped, perturbed));
                Assert.True(problem != null, $"{fileName}: the filter check passed with the {change}.");
            }
        }
    }
}
