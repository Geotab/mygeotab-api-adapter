using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's SQL Server Level 2 maintenance view, <c>[gda].[vwStatsForLevel2DigMaintenance]</c>, leaves out
    /// the indexes that the statements Level 2 issues can't act on: XML and spatial indexes, which can't be rebuilt or
    /// reorganized one partition at a time (error 7731), and indexes with ALLOW_PAGE_LOCKS = OFF, which can't be reorganized
    /// (error 1943). The adapter creates none, but a customer may add one to a gda table, and the view listed every
    /// fragmented index, so one such index could fail every Level 2 run.
    /// <para>
    /// The test is the MyGeotab API Adapter's (<see cref="Level2MaintenanceViewSqlServerIndexTypesDatabaseTests"/>), with its
    /// table in gda: a primary XML index, a spatial index, a nonclustered index with page locks off and an ordinary control
    /// index, all fragmented. The control index must be listed, the other three must meet the view's criteria, and none of
    /// them may be listed. Everything happens in one transaction, which is rolled back.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to a scratch database holding the gda schema (a cumulative
    /// install or one upgraded to 5.3.0.0 or later); without it, the test is skipped. The login needs CREATE TABLE and ALTER
    /// on gda. It runs in the partition tests' collection, because the view reads every gda index, which those tests change.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGLevel2MaintenanceViewSqlServerIndexTypesDatabaseTests
    {
        [Fact]
        public async Task SqlServer_TheLevel2MaintenanceView_LeavesOutXmlSpatialAndNoPageLockIndexes()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            await Level2MaintenanceViewSqlServerIndexTypesDatabaseTests.RunAsync(connectionString, "gda", "vwStatsForLevel2DigMaintenance");
        }
    }
}
