using Dapper;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// SQL Server's LogRecords2 indexes, on whichever install MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names (a
    /// cumulative install or one upgraded to 5.3.0.0 or later): the index on (DeviceId, DateTime) is
    /// IX_LogRecords2_DeviceId_DateTime and not unique, so that log records with the same device and DateTime but
    /// different ids are all stored, as on PostgreSQL; the old unique UI_LogRecords2_DeviceId_DateTime is gone; and the
    /// indexes on id stay unique. Opt-in: without the connection string, the test is skipped. It only reads the catalog.
    /// </summary>
    public class LogRecordsIndexDatabaseTests
    {
        // The 5.3.0.0 upgrade script's test of the index (its change 13 step and its end check): an index of that name
        // that is nonclustered, not unique, enabled, not hypothetical and unfiltered, has the key columns DeviceId ASC, DateTime ASC in that
        // order and no included columns, and is partitioned on DateTime by DateTimePartitionScheme_MyGeotabApiAdapter.
        const string MatchingIndexSql = @"
SELECT CASE WHEN EXISTS (
    SELECT 1
    FROM sys.indexes AS i
    INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id
    WHERE i.object_id = OBJECT_ID(N'[dbo].[LogRecords2]')
      AND i.name = N'IX_LogRecords2_DeviceId_DateTime'
      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND ps.name = N'DateTimePartitionScheme_MyGeotabApiAdapter'
      AND NOT EXISTS (SELECT 1 FROM sys.index_columns AS ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND (ic.is_included_column = 1 OR ic.key_ordinal > 2))
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1 AND ic.is_descending_key = 0 AND c.name = N'DeviceId')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 2 AND ic.is_descending_key = 0 AND c.name = N'DateTime')
      AND EXISTS (SELECT 1 FROM sys.index_columns AS ic INNER JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.partition_ordinal = 1 AND c.name = N'DateTime'))
THEN 1 ELSE 0 END;";

        sealed class CatalogIndex
        {
            public string Name { get; set; }
            public bool IsUnique { get; set; }
        }

        [Fact]
        public async Task LogRecords2_DeviceIdDateTimeIndexIsNotUnique_AndTheIdIndexesAre()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            var indexes = (await connection.QueryAsync<CatalogIndex>(new CommandDefinition(
                "SELECT name AS [Name], is_unique AS [IsUnique] FROM sys.indexes WHERE object_id = OBJECT_ID(N'[dbo].[LogRecords2]') AND name IS NOT NULL;",
                cancellationToken: TestContext.Current.CancellationToken))).ToList();
            var names = string.Join(", ", indexes.Select(index => $"{index.Name} (unique: {index.IsUnique})"));

            Assert.True(await connection.ExecuteScalarAsync<int>(new CommandDefinition(MatchingIndexSql, cancellationToken: TestContext.Current.CancellationToken)) == 1,
                $"dbo.LogRecords2 has no IX_LogRecords2_DeviceId_DateTime as the adapter's scripts create it. Its indexes: {names}.");
            Assert.DoesNotContain(indexes, index => index.Name == "UI_LogRecords2_DeviceId_DateTime");
            Assert.True(Assert.Single(indexes, index => index.Name == "UI_LogRecords2_Id").IsUnique, $"UI_LogRecords2_Id is not unique. The indexes: {names}.");
            Assert.True(Assert.Single(indexes, index => index.Name == "PK_LogRecords2").IsUnique, $"PK_LogRecords2 is not unique. The indexes: {names}.");
        }
    }
}
