using Dapper;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The SQL Server Level 2 maintenance view, <c>[dbo].[vwStatsForLevel2DBMaintenance]</c>, leaves out the indexes that the
    /// statements Level 2 issues can't act on: XML and spatial indexes, which can't be rebuilt or reorganized one partition at
    /// a time (error 7731), and indexes with ALLOW_PAGE_LOCKS = OFF, which can't be reorganized (error 1943). The adapter
    /// creates none, but a customer may add one to an adapter table, and the view listed every fragmented index, so one such
    /// index could fail every Level 2 run.
    /// <para>
    /// The test creates a table with a primary XML index, a spatial index, a nonclustered index with page locks off and an
    /// ordinary nonclustered control index, fragments them all, and reads the view. The control index must be listed, so that
    /// the test can fail; the other three must meet the view's criteria, computed from sys.dm_db_index_physical_stats in the
    /// same read, so that a pass means the filter removed indexes the view would otherwise have returned; and none of them
    /// may be listed. Everything happens in one transaction, which is rolled back. <see cref="RunAsync"/> is shared with the
    /// Geotab DIG Adapter's test of its own view.
    /// </para>
    /// <para>
    /// Opt-in: set MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to a scratch adapter database (a cumulative install or
    /// one upgraded to 5.3.0.0 or later); without it, the test is skipped. The login needs CREATE TABLE and ALTER on dbo. It
    /// runs in <see cref="GcapDatabaseTestCollection"/>, alone, because the view reads every dbo index, which other tests in
    /// it change.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class Level2MaintenanceViewSqlServerIndexTypesDatabaseTests
    {
        const int CommandTimeoutSeconds = 120;
        const int Rows = 5000;
        internal const string Table = "L2IndexTypesTest";
        const string ControlIndex = "IX_L2IndexTypesTest_Control";
        const string NoPageLocksIndex = "IX_L2IndexTypesTest_NoPageLocks";
        const string XmlIndex = "PXML_L2IndexTypesTest";
        const string SpatialIndex = "SIX_L2IndexTypesTest";
        static readonly string[] UnmaintainableIndexes = { XmlIndex, SpatialIndex, NoPageLocksIndex };

        sealed class IndexState
        {
            public string IndexName { get; set; }
            public byte IndexType { get; set; }
            public bool AllowPageLocks { get; set; }
            public bool MeetsViewCriteria { get; set; }
            public double? FragmentationPct { get; set; }
            public long? IndexSizeKB { get; set; }
        }

        [Fact]
        public async Task SqlServer_TheLevel2MaintenanceView_LeavesOutXmlSpatialAndNoPageLockIndexes()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            await RunAsync(connectionString, "dbo", "vwStatsForLevel2DBMaintenance");
        }

        /// <summary>
        /// Creates the test table and its four indexes in <paramref name="schema"/>, fragments them, reads
        /// <paramref name="viewName"/> (in the same schema) and checks what it lists, all in one transaction that is rolled back.
        /// </summary>
        internal static async Task RunAsync(string connectionString, string schema, string viewName)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

            // A clustered primary key is what XML and spatial indexes need. Every key is random, so that each index fragments.
            await connection.ExecuteAsync(new CommandDefinition($@"
CREATE TABLE [{schema}].[{Table}] (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_{Table} PRIMARY KEY CLUSTERED,
    ControlKey uniqueidentifier NOT NULL,
    NoPageLocksKey uniqueidentifier NOT NULL,
    Doc xml NOT NULL,
    Location geography NOT NULL);
CREATE NONCLUSTERED INDEX {ControlIndex} ON [{schema}].[{Table}] (ControlKey);
CREATE NONCLUSTERED INDEX {NoPageLocksIndex} ON [{schema}].[{Table}] (NoPageLocksKey) WITH (ALLOW_PAGE_LOCKS = OFF);
CREATE PRIMARY XML INDEX {XmlIndex} ON [{schema}].[{Table}] (Doc);
CREATE SPATIAL INDEX {SpatialIndex} ON [{schema}].[{Table}] (Location) USING GEOGRAPHY_AUTO_GRID;",
                transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

            // Keys in random order split pages throughout each index, which leaves its leaf level fragmented. They go in 100
            // batches of 50: SQL Server sorts one INSERT's rows by the index key before inserting them, so a single INSERT of
            // all 5,000 rows fills pages in order and leaves the index almost unfragmented.
            await connection.ExecuteAsync(new CommandDefinition($@"
DECLARE @batch int = 0;
WHILE @batch < @Rows / 50
BEGIN
    INSERT INTO [{schema}].[{Table}] (Id, ControlKey, NoPageLocksKey, Doc, Location)
    SELECT TOP (50) NEWID(), NEWID(), NEWID(),
        CAST(N'<r><a>' + CONVERT(nvarchar(36), NEWID()) + N'</a><b>' + CONVERT(nvarchar(36), NEWID()) + N'</b></r>' AS xml),
        geography::Point((ABS(CHECKSUM(NEWID())) % 17000) / 100.0 - 85, (ABS(CHECKSUM(NEWID())) % 35000) / 100.0 - 175, 4326)
    FROM sys.all_columns;
    SET @batch += 1;
END;",
                new { Rows }, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));

            // The view, and each test index's type, page-lock setting and whether it meets the view's criteria: a partition
            // more than 10% fragmented and more than 1 KB, measured on its in-row data as the view measures it.
            using var read = await connection.QueryMultipleAsync(new CommandDefinition($@"
SELECT IndexName FROM [{schema}].[{viewName}] WHERE TableName = @Table;
WITH Stats AS (
    SELECT ps.index_id,
        MAX(ps.avg_fragmentation_in_percent) AS FragmentationPct,
        MAX(ps.page_count) * 8 AS IndexSizeKB,
        MAX(CASE WHEN ps.avg_fragmentation_in_percent > 10 AND ps.page_count * 8 > 1 THEN 1 ELSE 0 END) AS MeetsViewCriteria
    FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@QualifiedTable), NULL, NULL, 'LIMITED') ps
    WHERE ps.alloc_unit_type_desc = N'IN_ROW_DATA'
    GROUP BY ps.index_id
)
SELECT idx.name AS IndexName, idx.type AS IndexType, idx.allow_page_locks AS AllowPageLocks,
    CAST(ISNULL(s.MeetsViewCriteria, 0) AS bit) AS MeetsViewCriteria, s.FragmentationPct, s.IndexSizeKB
FROM sys.indexes idx
LEFT JOIN Stats s ON s.index_id = idx.index_id
WHERE idx.object_id = OBJECT_ID(@QualifiedTable) AND idx.index_id > 1;",
                new { Table, QualifiedTable = $"[{schema}].[{Table}]" }, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));
            var listed = (await read.ReadAsync<string>()).ToHashSet();
            var indexes = (await read.ReadAsync<IndexState>()).ToDictionary(index => index.IndexName);
            await transaction.RollbackAsync(cancellationToken);

            // The indexes are what their names say, so that a pass doesn't rest on an index that wasn't made as intended.
            AssertIndex(indexes, ControlIndex, 2, true);
            AssertIndex(indexes, NoPageLocksIndex, 2, false);
            AssertIndex(indexes, XmlIndex, 3, null);
            AssertIndex(indexes, SpatialIndex, 4, null);

            Assert.True(listed.Contains(ControlIndex),
                $"{viewName} does not list {ControlIndex}, an ordinary nonclustered index the test fragmented ({Describe(indexes[ControlIndex])}), so it can't tell whether the other indexes are left out. It listed: {string.Join(", ", listed)}.");
            foreach (var name in UnmaintainableIndexes)
            {
                Assert.True(indexes[name].MeetsViewCriteria,
                    $"{name} does not meet {viewName}'s criteria ({Describe(indexes[name])}), so the test can't tell whether the view leaves it out.");
            }
            var wronglyListed = UnmaintainableIndexes.Where(listed.Contains).ToArray();
            Assert.True(wronglyListed.Length == 0,
                $"{viewName} lists {string.Join(", ", wronglyListed)}, which Level 2's REBUILD or REORGANIZE statements can't act on.");
        }

        static void AssertIndex(System.Collections.Generic.Dictionary<string, IndexState> indexes, string name, byte type, bool? allowPageLocks)
        {
            Assert.True(indexes.TryGetValue(name, out var index), $"The test index {name} was not created. Indexes found: {string.Join(", ", indexes.Keys)}.");
            Assert.True(index.IndexType == type, $"{name} has sys.indexes.type {index.IndexType}, not {type}.");
            if (allowPageLocks.HasValue)
            {
                Assert.True(index.AllowPageLocks == allowPageLocks.Value, $"{name} has allow_page_locks {index.AllowPageLocks}, not {allowPageLocks.Value}.");
            }
        }

        static string Describe(IndexState index) =>
            $"fragmentation {index.FragmentationPct?.ToString("0.##") ?? "NULL"}%, {index.IndexSizeKB?.ToString() ?? "NULL"} KB";
    }
}
