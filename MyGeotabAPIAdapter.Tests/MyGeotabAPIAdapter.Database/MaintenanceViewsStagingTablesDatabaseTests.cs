using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The two database maintenance views, vwStatsForLevel1DBMaintenance and vwStatsForLevel2DBMaintenance, on whichever
    /// install MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING or MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING names
    /// (a cumulative install or one upgraded to 5.3.0.0 or later), return nothing of the tables whose names begin with stg_
    /// (the staging tables). Each merge empties its staging table with TRUNCATE TABLE, so statistics on one, or a rebuilt
    /// index, have no lasting value. Level 1 maintenance runs while the merges do: updating a staging table's statistics
    /// (SQL Server) could deadlock with a merge, and analyzing or vacuuming one (PostgreSQL) delayed it. Level 2 pauses the
    /// other services, but before version 5.3.0.0 not the group and rule processors, whose merges could run while it rebuilt
    /// a staging index.
    /// <para>
    /// Each test makes a staging table, stg_ZoneTypes2, and another table, ExceptionEvents2PendingRules, qualify under the
    /// view's criteria (the PostgreSQL Level 2 view lists every valid B-tree index, and the staging table's
    /// indexes are B-trees, so that test writes nothing), then reads the view. The
    /// other table must be among its rows, and the staging table must meet the view's criteria, computed directly from the
    /// catalog in the same read, so that a pass means the filter removed a table the view would otherwise have returned; and
    /// no row may be a staging table. The tests run in <see cref="GcapDatabaseTestCollection"/>, alone, because other tests
    /// in it write to both tables.
    /// </para>
    /// <para>
    /// Opt-in: without the connection string, a test is skipped. Don't point it at a database an adapter is writing to.
    /// SQL Server: the rows are written in one transaction, the view read inside it (the row counts, modification counters
    /// and index pages it reads include uncommitted rows), and the transaction rolled back. SQL Server keeps any statistics
    /// the Level 1 test builds, and the higher modification counters, after the rollback. PostgreSQL: pg_stat_user_tables
    /// counts only committed rows, and only once the writing backend has flushed its statistics, so the Level 1 test commits
    /// its rows, reads the view until both tables qualify (or a timeout), and then deletes the rows it wrote.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class MaintenanceViewsStagingTablesDatabaseTests
    {
        const int CommandTimeoutSeconds = 120;
        const int RowsPerTable = 5000;
        const string StagingTable = "stg_ZoneTypes2";
        const string ControlTable = "ExceptionEvents2PendingRules";
        const string RowPrefix = "L1ViewStagingTest";
        static readonly TimeSpan StatisticsWait = TimeSpan.FromSeconds(30);

        static void AssertNoStagingTables(string viewName, string[] tableNames, bool stagingTableQualifies, string stagingTableState)
        {
            Assert.True(tableNames.Contains(ControlTable),
                $"{viewName} does not return {ControlTable}, which the test made qualify, so it can't tell whether staging tables are left out. It returned: {string.Join(", ", tableNames.Distinct())}.");
            Assert.True(stagingTableQualifies,
                $"{StagingTable} does not meet {viewName}'s criteria ({stagingTableState}), so the test can't tell whether the view leaves it out.");
            var staging = tableNames.Where(name => name.StartsWith("stg_", StringComparison.Ordinal)).Distinct().ToArray();
            Assert.True(staging.Length == 0,
                $"{viewName} returns staging tables, which database maintenance must leave alone: {string.Join(", ", staging)}.");
        }

        [Fact]
        public async Task SqlServer_TheLevel1MaintenanceViewReturnsNoStagingTable()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

            string insertStaging = $@"
INSERT INTO [dbo].[{StagingTable}] (GeotabId, Comment, Name, EntityStatus, RecordLastChangedUtc)
SELECT TOP (@Rows) CONCAT(@Prefix, @Batch, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), NULL, N'Level 1 view test', 1, SYSUTCDATETIME()
FROM sys.all_columns a CROSS JOIN sys.all_columns b;";
            string insertControl = $@"
INSERT INTO [dbo].[{ControlTable}] (RuleGeotabId, ActiveFromDay, RecordLastChangedUtc)
SELECT TOP (@Rows) CONCAT(@Prefix, @Batch, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), '2026-01-01', SYSUTCDATETIME()
FROM sys.all_columns a CROSS JOIN sys.all_columns b;";
            foreach (var batch in new[] { "a", "b" })
            {
                var parameters = new { Rows = RowsPerTable, Prefix = RowPrefix, Batch = batch };
                await connection.ExecuteAsync(new CommandDefinition(insertStaging, parameters, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(insertControl, parameters, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));
                if (batch == "a")
                {
                    // A statistics object that has never been built (as on a table that has always been empty) has no
                    // modification counter, and the view leaves its table out; UPDATE STATISTICS on an empty table builds
                    // nothing. So the statistics are built once 5,000 rows are in, and the next 5,000 rows are the
                    // modifications since that the view counts.
                    await connection.ExecuteAsync(new CommandDefinition(
                        $"UPDATE STATISTICS [dbo].[{StagingTable}]; UPDATE STATISTICS [dbo].[{ControlTable}];",
                        transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                }
            }

            using var read = await connection.QueryMultipleAsync(new CommandDefinition($@"
SELECT TableName FROM [dbo].[vwStatsForLevel1DBMaintenance];
SELECT (SELECT MAX(sp.modification_counter) FROM sys.stats st CROSS APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) sp WHERE st.object_id = OBJECT_ID(N'[dbo].[{StagingTable}]')) AS ModificationCounter,
    (SELECT SUM(ps.row_count) FROM sys.dm_db_partition_stats ps WHERE ps.object_id = OBJECT_ID(N'[dbo].[{StagingTable}]') AND ps.index_id IN (0, 1)) AS RecordCount;",
                transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            var tableNames = (await read.ReadAsync<string>()).ToArray();
            var staging = await read.ReadSingleAsync<(long? ModificationCounter, long? RecordCount)>();
            await transaction.RollbackAsync(cancellationToken);

            AssertNoStagingTables("vwStatsForLevel1DBMaintenance", tableNames, staging.ModificationCounter > 1000 && staging.RecordCount > 0,
                $"modification counter {staging.ModificationCounter?.ToString() ?? "NULL"}, {staging.RecordCount?.ToString() ?? "NULL"} rows");
        }

        [Fact]
        public async Task PostgreSql_TheLevel1MaintenanceViewReturnsNoStagingTable()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            if (await connection.ExecuteScalarAsync<int>("SELECT current_setting('server_version_num')::integer;") < 150000)
            {
                Assert.Skip("This test needs PostgreSQL 15 or later, for pg_stat_force_next_flush().");
            }

            string deleteTestRows = $@"
DELETE FROM public.""{StagingTable}"" WHERE ""GeotabId"" LIKE @Pattern;
DELETE FROM public.""{ControlTable}"" WHERE ""RuleGeotabId"" LIKE @Pattern;";
            var pattern = new { Pattern = RowPrefix + "%" };
            await connection.ExecuteAsync(new CommandDefinition(deleteTestRows, pattern, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition($@"
INSERT INTO public.""{StagingTable}"" (""GeotabId"", ""Comment"", ""Name"", ""EntityStatus"", ""RecordLastChangedUtc"")
SELECT @Prefix || n, NULL, 'Level 1 view test', 1, now() AT TIME ZONE 'UTC' FROM generate_series(1, @Rows) AS n;
INSERT INTO public.""{ControlTable}"" (""RuleGeotabId"", ""ActiveFromDay"", ""RecordLastChangedUtc"")
SELECT @Prefix || n, DATE '2026-01-01', now() AT TIME ZONE 'UTC' FROM generate_series(1, @Rows) AS n;",
                    new { Prefix = RowPrefix, Rows = RowsPerTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition("SELECT pg_stat_force_next_flush();", cancellationToken: cancellationToken));

                string[] tableNames;
                (long LiveTuples, long DeadTuples, long ModsSinceLastAnalyze) staging;
                var stopwatch = Stopwatch.StartNew();
                while (true)
                {
                    // One transaction with a statistics snapshot, so that the view and the staging table's counters are
                    // read from the same statistics.
                    await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
                    {
                        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL stats_fetch_consistency = snapshot;", transaction: transaction, cancellationToken: cancellationToken));
                        tableNames = (await connection.QueryAsync<string>(new CommandDefinition(
                            @"SELECT ""TableName"" FROM public.""vwStatsForLevel1DBMaintenance"";",
                            transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
                        staging = await connection.QuerySingleAsync<(long, long, long)>(new CommandDefinition(
                            "SELECT n_live_tup, n_dead_tup, n_mod_since_analyze FROM pg_stat_user_tables WHERE schemaname = 'public' AND relname = @Table;",
                            new { Table = StagingTable }, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));
                        await transaction.CommitAsync(cancellationToken);
                    }
                    if ((tableNames.Contains(ControlTable) && Level1Qualifies(staging)) || stopwatch.Elapsed > StatisticsWait)
                    {
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }

                AssertNoStagingTables("vwStatsForLevel1DBMaintenance", tableNames, Level1Qualifies(staging),
                    $"n_live_tup {staging.LiveTuples}, n_dead_tup {staging.DeadTuples}, n_mod_since_analyze {staging.ModsSinceLastAnalyze}");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(deleteTestRows, pattern, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        /// <summary>
        /// The PostgreSQL Level 1 view's criteria, as its WHERE clause states them.
        /// </summary>
        static bool Level1Qualifies((long LiveTuples, long DeadTuples, long ModsSinceLastAnalyze) table) =>
            table.DeadTuples > 0.2m * table.LiveTuples || table.ModsSinceLastAnalyze > 0.1m * table.LiveTuples || table.DeadTuples > 1000;

        [Fact]
        public async Task SqlServer_TheLevel2MaintenanceViewReturnsNoStagingTableIndex()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

            // Keys in random order split pages throughout each index, which leaves its leaf level fragmented: the staging
            // table's index on GeotabId and the other table's clustered index on RuleGeotabId. They go in 100 batches of 50:
            // SQL Server sorts one INSERT's rows by the index key before inserting them, so a single INSERT of all 5,000
            // rows fills pages in order and leaves the index almost unfragmented.
            await connection.ExecuteAsync(new CommandDefinition($@"
DECLARE @batch int = 0;
WHILE @batch < @Rows / 50
BEGIN
    INSERT INTO [dbo].[{StagingTable}] (GeotabId, Comment, Name, EntityStatus, RecordLastChangedUtc)
    SELECT TOP (50) CONCAT(@Prefix, NEWID()), NULL, N'Level 2 view test', 1, SYSUTCDATETIME() FROM sys.all_columns;
    INSERT INTO [dbo].[{ControlTable}] (RuleGeotabId, ActiveFromDay, RecordLastChangedUtc)
    SELECT TOP (50) CONCAT(@Prefix, NEWID()), '2026-01-01', SYSUTCDATETIME() FROM sys.all_columns;
    SET @batch += 1;
END;",
                new { Rows = RowsPerTable, Prefix = "L2" }, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));

            using var read = await connection.QueryMultipleAsync(new CommandDefinition($@"
SELECT TableName FROM [dbo].[vwStatsForLevel2DBMaintenance];
SELECT COUNT(*) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(N'[dbo].[{StagingTable}]'), NULL, NULL, 'LIMITED') ps
WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA' AND ps.avg_fragmentation_in_percent > 10 AND ps.page_count * 8 > 1;",
                transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            var tableNames = (await read.ReadAsync<string>()).ToArray();
            var qualifyingStagingIndexes = await read.ReadSingleAsync<int>();
            await transaction.RollbackAsync(cancellationToken);

            AssertNoStagingTables("vwStatsForLevel2DBMaintenance", tableNames, qualifyingStagingIndexes > 0,
                $"{qualifyingStagingIndexes} of its index partitions over 10% fragmented and over 1 KB");
        }

        [Fact]
        public async Task PostgreSql_TheLevel2MaintenanceViewReturnsNoStagingTableIndex()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            // The view lists every valid B-tree index in public, measured or estimated, so no data is needed:
            // the staging table, whose indexes are B-trees, qualifies as soon as it has an index.
            var tableNames = (await connection.QueryAsync<string>(new CommandDefinition(
                @"SELECT ""TableName"" FROM public.""vwStatsForLevel2DBMaintenance"";",
                commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToArray();
            var stagingIndexes = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM pg_stat_user_indexes WHERE schemaname = 'public' AND relname = @Table;",
                new { Table = StagingTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

            Assert.True(tableNames.Any(name => name.StartsWith("stg_", StringComparison.Ordinal) == false),
                $"vwStatsForLevel2DBMaintenance returns no index of a non-staging table, so the test can't tell whether staging tables are left out.");
            Assert.True(stagingIndexes > 0, $"{StagingTable} has no index, so the test can't tell whether the view leaves the staging tables' indexes out.");
            var staging = tableNames.Where(name => name.StartsWith("stg_", StringComparison.Ordinal)).Distinct().ToArray();
            Assert.True(staging.Length == 0,
                $"vwStatsForLevel2DBMaintenance returns indexes of staging tables, which database maintenance must leave alone: {string.Join(", ", staging)}.");
        }
    }
}
