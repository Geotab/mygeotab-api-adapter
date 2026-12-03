using Dapper;
using Microsoft.Data.SqlClient;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Services;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="DatabaseMaintenanceService2"/>'s Level 1 and Level 2 maintenance against a real database, on each
    /// engine, with a table and index whose names can't safely be placed in a maintenance statement (they hold a space and a
    /// dollar sign) beside a plain-named table and index, both made to need maintenance. The run must succeed, maintain the
    /// plain-named object, leave the odd-named one untouched, and warn about it. Such a name used to fail the whole run. The
    /// service's unit tests mock the views and statements; only a real database shows that the views list such objects and
    /// that the statements for the rest work.
    /// <para>
    /// Each test creates its two tables, MaintNameCheckPlain and "MaintNameCheck odd$name", committed (it first drops any
    /// that an earlier run left), makes both qualify under the view's criteria, and checks that the view lists both as
    /// needing maintenance before it runs the service, so that a pass means the odd-named object would have been
    /// maintained. It drops both tables at the end. Level 1 on PostgreSQL: rows inserted and 30% of them deleted, so both
    /// tables are over the vacuum thresholds; maintained means last_vacuum and last_analyze set. Level 2 on PostgreSQL: the
    /// tables are never analyzed, so the view measures their indexes with pgstattuple; 90% of the rows are deleted and the
    /// tables vacuumed, which leaves the indexes bloated; maintained means the index's relfilenode changed. Level 1 on SQL
    /// Server: the statistics built once half the rows are in, so the other half are modifications since; maintained means
    /// the modification counter reset. Level 2 on SQL Server: rows with random keys inserted in small batches, which
    /// fragments each clustered index; maintained means its fragmentation fell.
    /// </para>
    /// <para>
    /// One more test, on SQL Server Level 2, uses two plain-named tables, MaintSameNameA and MaintSameNameB, whose
    /// clustered indexes share a name, both fragmented the same way: the first is rebuilt whole, and the second must still
    /// be maintained.
    /// </para>
    /// <para>
    /// Opt-in: the scratch adapter database (a cumulative install or one upgraded to 5.3.0.0 or later) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names;
    /// without one, a test is skipped. The login must be able to create tables in the adapter's schema (public or dbo), and
    /// on PostgreSQL to call pgstattuple. The service maintains every object the view lists, not only the test's. Don't
    /// point it at a database an adapter is writing to. The tests run in <see cref="GcapDatabaseTestCollection"/>, alone,
    /// so that no other test logs through the service while a test reads its log lines.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class DatabaseMaintenanceService2ObjectNameDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;
        const string PlainTable = "MaintNameCheckPlain";
        const string PlainIndex = "IX_MaintNameCheckPlain_Key";
        const string OddTable = "MaintNameCheck odd$name";
        const string OddIndex = "MaintNameCheck odd$index";
        const string SkippedWarningText = "can't safely be placed in a maintenance statement";
        static readonly TimeSpan StatisticsWait = TimeSpan.FromSeconds(60);

        const string PgDropTablesSql = @"
DROP TABLE IF EXISTS public.""MaintNameCheckPlain"";
DROP TABLE IF EXISTS public.""MaintNameCheck odd$name"";";

        // Autovacuum off, so that nothing but the service vacuums or analyzes the tables while a test runs.
        const string PgCreateTablesSql = @"
CREATE TABLE public.""MaintNameCheckPlain"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_MaintNameCheckPlain_Key"" ON public.""MaintNameCheckPlain"" (""Key"");
CREATE TABLE public.""MaintNameCheck odd$name"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""MaintNameCheck odd$index"" ON public.""MaintNameCheck odd$name"" (""Key"");";

        const string SqlServerDropTablesSql = @"
DROP TABLE IF EXISTS [dbo].[MaintNameCheckPlain];
DROP TABLE IF EXISTS [dbo].[MaintNameCheck odd$name];";

        // STATISTICS_NORECOMPUTE stops SQL Server's automatic statistics updates from resetting the modification counters
        // that the Level 1 test builds up before the service runs; an UPDATE STATISTICS still updates them.
        const string SqlServerCreateTablesSql = @"
CREATE TABLE [dbo].[MaintNameCheckPlain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_MaintNameCheckPlain_Key] ON [dbo].[MaintNameCheckPlain] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);
CREATE TABLE [dbo].[MaintNameCheck odd$name] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [MaintNameCheck odd$index] ON [dbo].[MaintNameCheck odd$name] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);";

        /// <summary>
        /// The service, on the database the context connects to, with Level 1 and Level 2 enabled and due, no maintenance
        /// window, and the real <see cref="StringHelper"/>.
        /// </summary>
        static DatabaseMaintenanceService2 CreateService(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, IExceptionHelper exceptionHelper)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel1DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level1DatabaseMaintenanceIntervalMinutes).Returns(60);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes).Returns(1440);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenanceWindow).Returns(false);
            return new DatabaseMaintenanceService2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), exceptionHelper, Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), new StringHelper(), context, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>())
            {
                PauseCheckInterval = TimeSpan.FromMilliseconds(10)
            };
        }

        /// <summary>
        /// The exceptions handed to the exception helper, each with the prefix it was logged with.
        /// </summary>
        static string LoggedExceptions(Mock<IExceptionHelper> exceptionHelper)
        {
            var logged = exceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException))
                .Select(invocation => $"[{invocation.Arguments[2]}: {(invocation.Arguments[0] as Exception)?.Message}]")
                .ToList();
            return logged.Count == 0 ? "none" : string.Join(" ", logged);
        }

        /// <summary>
        /// Runs the level given once, and asserts that the run succeeded (showing the exceptions it logged if it didn't), that
        /// it warned once about the odd-named object, and that its completion line counts one skipped object.
        /// </summary>
        static async Task RunAndAssertTheOddNamedObjectWasSkippedAsync(string provider, string connectionString, int level, string oddName)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var service = CreateService(UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString), exceptionHelper.Object);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = level == 1
                ? await service.ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken)
                : await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            Assert.NotNull(maintenanceLog);
            Assert.True(maintenanceLog.Success, $"The Level {level} run was recorded as failed. Exceptions logged: {LoggedExceptions(exceptionHelper)}");
            var lines = capture.Lines;
            var warnings = lines.Where(line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.Contains(oddName, StringComparison.Ordinal)).ToList();
            Assert.True(warnings.Count == 1, $"Expected one warning naming {oddName}, found {warnings.Count}. Lines: {string.Join(" / ", lines)}");
            Assert.Contains(SkippedWarningText, warnings[0]);
            var completionLine = Assert.Single(lines, line => line.StartsWith($"INFO|Level {level} database maintenance completed successfully", StringComparison.Ordinal));
            Assert.Contains(level == 1 ? ". 1 table(s) skipped because" : ". 1 index(es) skipped because", completionLine);
        }

        static async Task<NpgsqlConnection> OpenPostgreSqlAsync(string connectionString)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        static Task PgExecuteAsync(NpgsqlConnection connection, string sql, object parameters = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        /// <summary>
        /// Fills both tables with <paramref name="rows"/> rows, keyed 1 to <paramref name="rows"/>, committed, and deletes
        /// those that <paramref name="deleteCondition"/> selects, committed.
        /// </summary>
        static async Task PgFillAndDeleteAsync(NpgsqlConnection connection, int rows, string deleteCondition)
        {
            foreach (var table in new[] { PlainTable, OddTable })
            {
                await PgExecuteAsync(connection, $@"INSERT INTO public.""{table}"" (""Key"", ""Payload"") SELECT n, repeat('x', 40) FROM generate_series(1, @Rows) AS n;", new { Rows = rows });
                await PgExecuteAsync(connection, $@"DELETE FROM public.""{table}"" WHERE {deleteCondition};");
            }
        }

        // Rows read with Dapper: records with settable properties, not positional ones, as Dapper converts a column to a
        // property's type but matches a constructor's parameter types exactly.
        sealed record PgLevel1Row { public string TableName { get; set; } public long LiveTuples { get; set; } public long DeadTuples { get; set; } public double? PctDeadTuples { get; set; } }

        sealed record PgTableActivity { public string TableName { get; set; } public DateTime? LastVacuum { get; set; } public DateTime? LastAnalyze { get; set; } }

        static async Task<Dictionary<string, PgTableActivity>> PgTableActivityAsync(NpgsqlConnection connection)
        {
            var rows = await connection.QueryAsync<PgTableActivity>(new CommandDefinition(
                @"SELECT relname AS ""TableName"", last_vacuum AS ""LastVacuum"", last_analyze AS ""LastAnalyze"" FROM pg_stat_user_tables WHERE schemaname = 'public' AND relname IN (@Plain, @Odd);",
                new { Plain = PlainTable, Odd = OddTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            return rows.ToDictionary(row => row.TableName);
        }

        /// <summary>
        /// Level 1 on PostgreSQL vacuums and analyzes the plain-named table, and skips the odd-named one with a warning.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level1_SkipsTheOddNamedTable_AndMaintainsThePlainNamedOne()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            if (await connection.ExecuteScalarAsync<int>("SELECT current_setting('server_version_num')::integer;") < 150000)
            {
                Assert.Skip("This test needs PostgreSQL 15 or later, for pg_stat_force_next_flush().");
            }

            await PgExecuteAsync(connection, PgDropTablesSql);
            try
            {
                await PgExecuteAsync(connection, PgCreateTablesSql);
                // 10,000 rows, 3,000 of them then deleted: 3,000 dead rows, over both of the service's vacuum thresholds.
                await PgFillAndDeleteAsync(connection, 10000, @"""Key"" > 7000");
                await connection.ExecuteAsync(new CommandDefinition("SELECT pg_stat_force_next_flush();", cancellationToken: cancellationToken));

                // pg_stat_user_tables counts the rows only once the writing backend has flushed its statistics.
                List<PgLevel1Row> qualifying;
                var stopwatch = Stopwatch.StartNew();
                while (true)
                {
                    qualifying = (await connection.QueryAsync<PgLevel1Row>(new CommandDefinition(
                        @"SELECT ""TableName"", ""LiveTuples"", ""DeadTuples"", ""PctDeadTuples""::float8 AS ""PctDeadTuples"" FROM public.""vwStatsForLevel1DBMaintenance"" WHERE ""TableName"" IN (@Plain, @Odd);",
                        new { Plain = PlainTable, Odd = OddTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                    if (qualifying.Count(row => row.PctDeadTuples > 0.2 || row.DeadTuples > 1000) == 2 || stopwatch.Elapsed > StatisticsWait)
                    {
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
                Assert.True(qualifying.Count(row => row.PctDeadTuples > 0.2 || row.DeadTuples > 1000) == 2,
                    $"vwStatsForLevel1DBMaintenance doesn't list both tables over the vacuum thresholds, so the test can't tell whether the odd-named one is skipped. It lists: {string.Join("; ", qualifying)}.");

                await RunAndAssertTheOddNamedObjectWasSkippedAsync("PostgreSQL", connectionString, 1, OddTable);

                Dictionary<string, PgTableActivity> activity;
                stopwatch.Restart();
                while (true)
                {
                    activity = await PgTableActivityAsync(connection);
                    if ((activity[PlainTable].LastVacuum != null && activity[PlainTable].LastAnalyze != null) || stopwatch.Elapsed > StatisticsWait)
                    {
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
                Assert.True(activity[PlainTable].LastVacuum != null && activity[PlainTable].LastAnalyze != null, $"{PlainTable} was not vacuumed and analyzed: {activity[PlainTable]}.");
                Assert.True(activity[OddTable].LastVacuum == null && activity[OddTable].LastAnalyze == null, $"{OddTable} was vacuumed or analyzed: {activity[OddTable]}.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(PgDropTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        sealed record PgLevel2Row { public string IndexName { get; set; } public long IndexSize { get; set; } public double IndexBloatRatio { get; set; } public bool IndexBloatRatioMeasured { get; set; } }

        static async Task<Dictionary<string, long>> PgIndexFileNodesAsync(NpgsqlConnection connection)
        {
            var rows = await connection.QueryAsync<(string IndexName, long FileNode)>(new CommandDefinition(
                @"SELECT c.relname, c.relfilenode::text::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relname IN (@Plain, @Odd);",
                new { Plain = PlainIndex, Odd = OddIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            return rows.ToDictionary(row => row.IndexName, row => row.FileNode);
        }

        /// <summary>
        /// Level 2 on PostgreSQL rebuilds the plain-named index, and skips the odd-named one with a warning.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level2_SkipsTheOddNamedIndex_AndMaintainsThePlainNamedOne()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenPostgreSqlAsync(connectionString);

            await PgExecuteAsync(connection, PgDropTablesSql);
            try
            {
                await PgExecuteAsync(connection, PgCreateTablesSql);
                // 20,000 rows, 90% of them then deleted, and the tables vacuumed: every index page keeps a tenth of its
                // entries, so the indexes are bloated. The tables are never analyzed, so the view measures their indexes.
                // VACUUM can't run in a transaction, nor in a command of more than one statement.
                await PgFillAndDeleteAsync(connection, 20000, @"""Key"" % 10 <> 0");
                await PgExecuteAsync(connection, @"VACUUM public.""MaintNameCheckPlain"";");
                await PgExecuteAsync(connection, @"VACUUM public.""MaintNameCheck odd$name"";");

                var rows = (await connection.QueryAsync<PgLevel2Row>(new CommandDefinition(
                    @"SELECT ""IndexName"", ""IndexSize"", ""IndexBloatRatio"", ""IndexBloatRatioMeasured"" FROM public.""vwStatsForLevel2DBMaintenance"" WHERE ""IndexName"" IN (@Plain, @Odd);",
                    new { Plain = PlainIndex, Odd = OddIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                var reindexable = rows.Where(row => row.IndexBloatRatioMeasured && row.IndexBloatRatio > DatabaseMaintenanceService2.PG_ReindexThreshold_BloatRatio && row.IndexSize > DatabaseMaintenanceService2.PG_ReindexThreshold_IndexSizeBytes).ToList();
                Assert.True(reindexable.Count == 2,
                    $"vwStatsForLevel2DBMaintenance doesn't list both indexes as measured and bloated over the rebuild threshold, so the test can't tell whether the odd-named one is skipped. It lists: {string.Join("; ", rows)}.");
                var fileNodesBefore = await PgIndexFileNodesAsync(connection);

                await RunAndAssertTheOddNamedObjectWasSkippedAsync("PostgreSQL", connectionString, 2, OddIndex);

                var fileNodesAfter = await PgIndexFileNodesAsync(connection);
                Assert.True(fileNodesAfter[PlainIndex] != fileNodesBefore[PlainIndex], $"{PlainIndex} was not rebuilt: its relfilenode is still {fileNodesBefore[PlainIndex]}.");
                Assert.True(fileNodesAfter[OddIndex] == fileNodesBefore[OddIndex], $"{OddIndex} was rebuilt: its relfilenode changed from {fileNodesBefore[OddIndex]} to {fileNodesAfter[OddIndex]}.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(PgDropTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        static async Task<SqlConnection> OpenSqlServerAsync(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        static Task SqlServerExecuteAsync(SqlConnection connection, string sql, object parameters = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        /// <summary>
        /// The table's name as OBJECT_ID takes it, quoted.
        /// </summary>
        static string SqlServerObjectName(string table) => $"[dbo].[{table}]";

        sealed record SqlServerLevel1Row { public string TableName { get; set; } public long ModsSinceLastStatsUpdate { get; set; } public double PctModsSinceLastStatsUpdate { get; set; } }

        /// <summary>
        /// The highest modification counter among the table's statistics.
        /// </summary>
        static async Task<long?> SqlServerModificationCounterAsync(SqlConnection connection, string table)
        {
            return await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT MAX(sp.modification_counter) FROM sys.stats st CROSS APPLY sys.dm_db_stats_properties(st.object_id, st.stats_id) sp WHERE st.object_id = OBJECT_ID(@Name);",
                new { Name = SqlServerObjectName(table) }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// Level 1 on SQL Server updates the plain-named table's statistics, and skips the odd-named table with a warning.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level1_SkipsTheOddNamedTable_AndMaintainsThePlainNamedOne()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenSqlServerAsync(connectionString);

            await SqlServerExecuteAsync(connection, SqlServerDropTablesSql);
            try
            {
                await SqlServerExecuteAsync(connection, SqlServerCreateTablesSql);
                // A statistics object that has never been built (as on a table that has always been empty) has no
                // modification counter, and the view leaves its table out. So the statistics are built once 5,000 rows are
                // in, and the next 5,000 rows are the modifications since: 50% of the table, over the service's threshold.
                foreach (var batch in new[] { "a", "b" })
                {
                    foreach (var table in new[] { PlainTable, OddTable })
                    {
                        await SqlServerExecuteAsync(connection, $@"
INSERT INTO [dbo].[{table}] (KeyValue)
SELECT TOP (5000) CONCAT(@Batch, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) FROM sys.all_columns a CROSS JOIN sys.all_columns b;", new { Batch = batch });
                        if (batch == "a")
                        {
                            await SqlServerExecuteAsync(connection, $"UPDATE STATISTICS [dbo].[{table}];");
                        }
                    }
                }

                var rows = (await connection.QueryAsync<SqlServerLevel1Row>(new CommandDefinition(
                    "SELECT TableName, ModsSinceLastStatsUpdate, PctModsSinceLastStatsUpdate FROM [dbo].[vwStatsForLevel1DBMaintenance] WHERE TableName IN (@Plain, @Odd);",
                    new { Plain = PlainTable, Odd = OddTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                Assert.True(rows.Count(row => row.PctModsSinceLastStatsUpdate > 10) == 2,
                    $"vwStatsForLevel1DBMaintenance doesn't list both tables over the statistics threshold, so the test can't tell whether the odd-named one is skipped. It lists: {string.Join("; ", rows)}.");
                var oddCounterBefore = await SqlServerModificationCounterAsync(connection, OddTable);

                await RunAndAssertTheOddNamedObjectWasSkippedAsync("SQLServer", connectionString, 1, OddTable);

                var plainCounterAfter = await SqlServerModificationCounterAsync(connection, PlainTable);
                var oddCounterAfter = await SqlServerModificationCounterAsync(connection, OddTable);
                Assert.True(plainCounterAfter == 0, $"{PlainTable}'s statistics were not updated: its modification counter is {plainCounterAfter?.ToString() ?? "NULL"}.");
                Assert.True(oddCounterAfter == oddCounterBefore, $"{OddTable}'s statistics were updated: its modification counter went from {oddCounterBefore?.ToString() ?? "NULL"} to {oddCounterAfter?.ToString() ?? "NULL"}.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        sealed record SqlServerLevel2Row { public string TableName { get; set; } public string IndexName { get; set; } public long PartitionNumber { get; set; } public double FragmentationPct { get; set; } }

        /// <summary>
        /// The fragmentation of the leaf level of the table's clustered index, as the view reads it.
        /// </summary>
        static async Task<double?> SqlServerFragmentationAsync(SqlConnection connection, string table)
        {
            return await connection.ExecuteScalarAsync<double?>(new CommandDefinition(
                "SELECT MAX(ps.avg_fragmentation_in_percent) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@Name), NULL, NULL, 'LIMITED') ps WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA';",
                new { Name = SqlServerObjectName(table) }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// Level 2 on SQL Server rebuilds the plain-named table's index, and skips the odd-named table's index with a warning.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level2_SkipsTheOddNamedIndex_AndMaintainsThePlainNamedOne()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenSqlServerAsync(connectionString);

            await SqlServerExecuteAsync(connection, SqlServerDropTablesSql);
            try
            {
                await SqlServerExecuteAsync(connection, SqlServerCreateTablesSql);
                // Keys in random order split pages throughout each clustered index, which leaves its leaf level fragmented.
                // They go in 100 batches of 50, each committed: SQL Server sorts one INSERT's rows by the index key before
                // inserting them, so a single INSERT of all 5,000 rows would fill pages in order.
                foreach (var table in new[] { PlainTable, OddTable })
                {
                    await SqlServerExecuteAsync(connection, $@"
DECLARE @batch int = 0;
WHILE @batch < 100
BEGIN
    INSERT INTO [dbo].[{table}] (KeyValue) SELECT TOP (50) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
    SET @batch += 1;
END;");
                }

                var rows = (await connection.QueryAsync<SqlServerLevel2Row>(new CommandDefinition(
                    "SELECT TableName, IndexName, PartitionNumber, FragmentationPct FROM [dbo].[vwStatsForLevel2DBMaintenance] WHERE TableName IN (@Plain, @Odd);",
                    new { Plain = PlainTable, Odd = OddTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                const double reorganizeThresholdPct = 10;
                Assert.True(rows.Where(row => row.FragmentationPct > reorganizeThresholdPct).Select(row => row.IndexName).Distinct().Count() == 2,
                    $"vwStatsForLevel2DBMaintenance doesn't list both indexes as fragmented over the reorganize threshold of {reorganizeThresholdPct}%, so the test can't tell whether the odd-named one is skipped. It lists: {string.Join("; ", rows)}.");
                var plainFragmentationBefore = await SqlServerFragmentationAsync(connection, PlainTable);
                var oddFragmentationBefore = await SqlServerFragmentationAsync(connection, OddTable);

                await RunAndAssertTheOddNamedObjectWasSkippedAsync("SQLServer", connectionString, 2, OddIndex);

                var plainFragmentationAfter = await SqlServerFragmentationAsync(connection, PlainTable);
                var oddFragmentationAfter = await SqlServerFragmentationAsync(connection, OddTable);
                Assert.True(plainFragmentationAfter < plainFragmentationBefore, $"{PlainIndex} was not rebuilt or reorganized: its fragmentation went from {plainFragmentationBefore}% to {plainFragmentationAfter}%.");
                Assert.True(oddFragmentationAfter == oddFragmentationBefore, $"{OddIndex} was rebuilt or reorganized: its fragmentation went from {oddFragmentationBefore}% to {oddFragmentationAfter}%.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        const string SameNameFirstTable = "MaintSameNameA";
        const string SameNameSecondTable = "MaintSameNameB";
        const string SharedIndex = "IX_MaintSameName_Key";

        const string SqlServerDropSameNameTablesSql = @"
DROP TABLE IF EXISTS [dbo].[MaintSameNameA];
DROP TABLE IF EXISTS [dbo].[MaintSameNameB];";

        // Two tables whose clustered indexes share a name, which SQL Server allows: an index name is unique only within its
        // table. The tables' names sort next to each other, so the view lists the second index's rows right after the first's.
        const string SqlServerCreateSameNameTablesSql = @"
CREATE TABLE [dbo].[MaintSameNameA] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_MaintSameName_Key] ON [dbo].[MaintSameNameA] (KeyValue);
CREATE TABLE [dbo].[MaintSameNameB] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_MaintSameName_Key] ON [dbo].[MaintSameNameB] (KeyValue);";

        /// <summary>
        /// Level 2 on SQL Server rebuilds an index whole, and still maintains the index of the same name on the next table in
        /// the view's order. The run used to pass over every row after a whole-index rebuild whose index had the rebuilt
        /// index's name, whatever its table, so the second index was never maintained, and nothing was logged about it.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level2_MaintainsAnIndexWithTheNameOfOneRebuiltWholeOnAnotherTable()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var connection = await OpenSqlServerAsync(connectionString);

            await SqlServerExecuteAsync(connection, SqlServerDropSameNameTablesSql);
            try
            {
                await SqlServerExecuteAsync(connection, SqlServerCreateSameNameTablesSql);
                // Fragmented as in the test above: random keys, inserted in committed batches.
                foreach (var table in new[] { SameNameFirstTable, SameNameSecondTable })
                {
                    await SqlServerExecuteAsync(connection, $@"
DECLARE @batch int = 0;
WHILE @batch < 100
BEGIN
    INSERT INTO [dbo].[{table}] (KeyValue) SELECT TOP (50) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
    SET @batch += 1;
END;");
                }

                // The first index must be rebuilt whole: its one partition fragmented over 30% puts all of its partitions
                // over the whole-index rebuild threshold of half. The second needs only to need maintenance of some kind.
                var rows = (await connection.QueryAsync<SqlServerLevel2Row>(new CommandDefinition(
                    "SELECT TableName, IndexName, PartitionNumber, FragmentationPct FROM [dbo].[vwStatsForLevel2DBMaintenance] WHERE TableName IN (@First, @Second);",
                    new { First = SameNameFirstTable, Second = SameNameSecondTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                Assert.True(rows.Any(row => row.TableName == SameNameFirstTable && row.FragmentationPct > 30) && rows.Any(row => row.TableName == SameNameSecondTable && row.FragmentationPct > 10),
                    $"vwStatsForLevel2DBMaintenance doesn't list {SameNameFirstTable}'s index as fragmented over 30% and {SameNameSecondTable}'s as fragmented over 10%, so the test can't tell whether the second is maintained after the first is rebuilt whole. It lists: {string.Join("; ", rows)}.");
                var firstFragmentationBefore = await SqlServerFragmentationAsync(connection, SameNameFirstTable);
                var secondFragmentationBefore = await SqlServerFragmentationAsync(connection, SameNameSecondTable);

                var exceptionHelper = new Mock<IExceptionHelper>();
                var service = CreateService(UnitOfWorkPartialCommitDatabaseTests.CreateContext("SQLServer", connectionString), exceptionHelper.Object);
                using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var maintenanceLog = await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, cancellationToken);

                Assert.NotNull(maintenanceLog);
                Assert.True(maintenanceLog.Success, $"The Level 2 run was recorded as failed. Exceptions logged: {LoggedExceptions(exceptionHelper)}");
                var lines = capture.Lines;
                // The first index was rebuilt whole, which is what used to make the run pass over the second.
                Assert.Contains(lines, line => line.StartsWith($"INFO|Rebuilding index {SharedIndex} on table dbo.{SameNameFirstTable} [highly-fragmented partitions:", StringComparison.Ordinal));
                var firstFragmentationAfter = await SqlServerFragmentationAsync(connection, SameNameFirstTable);
                var secondFragmentationAfter = await SqlServerFragmentationAsync(connection, SameNameSecondTable);
                Assert.True(firstFragmentationAfter < firstFragmentationBefore, $"{SharedIndex} on {SameNameFirstTable} was not rebuilt: its fragmentation went from {firstFragmentationBefore}% to {firstFragmentationAfter}%.");
                Assert.True(secondFragmentationAfter < secondFragmentationBefore, $"{SharedIndex} on {SameNameSecondTable} was not rebuilt or reorganized: its fragmentation went from {secondFragmentationBefore}% to {secondFragmentationAfter}%. Lines: {string.Join(" / ", lines)}");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSameNameTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }
    }
}
