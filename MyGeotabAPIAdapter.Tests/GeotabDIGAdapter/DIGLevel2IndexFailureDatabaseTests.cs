using Dapper;
using Microsoft.Data.SqlClient;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's <see cref="DigMaintenanceService"/> Level 2 maintenance against a real database, on each
    /// engine, with two test indexes in the gda schema that both need maintenance, one of which the database refuses to
    /// maintain: on SQL Server, a database DDL trigger that raises an error and rolls back an ALTER INDEX of that index; on
    /// PostgreSQL, an expression index on a function that raises an error once a row is in a switch table. One such index used
    /// to fail the whole run, on every run: the operations planned after it were not run, and the run was recorded as failed.
    /// The run must now maintain the other index and be recorded as successful, an Error line must name the refused index, and
    /// the run's completion line must be the warning that counts one failed index operation. On PostgreSQL, two more tests
    /// leave INVALID leftovers of an interrupted concurrent rebuild in gda and hold a lock on their tables under a
    /// database-wide lock_timeout: a leftover's drop that stops at the lock timeout is counted, its table is passed over for
    /// the rest of the run and the run goes on; a second such drop ends the run. The service's unit tests check the loop with
    /// a stand-in; only a real database shows how each refusal arrives.
    /// <para>
    /// The refused-index tests are reproductions: they fail until the run goes on past a refused index. The leftover tests
    /// pin how a failed leftover drop is handled: counted, passing over its table, and ending the run when it is the run's
    /// second lock timeout. Level 2 is driven through the
    /// service's own Level 2 step, the one each iteration ends with, called directly (it is internal), with the service's real unit of
    /// work context, a state machine with no other services to pause, and a maintenance log persister that records the rows
    /// the run would write instead of writing them; so Level 2 is due on every run, and the run's outcome is the row it
    /// records. The Error line is looked for in what the service logs at Error, through its own logger or its exception
    /// helper.
    /// </para>
    /// <para>
    /// Each test creates its tables in gda, named with Maint42366 (it first drops any that an earlier run left), makes both
    /// indexes need maintenance, checks that the view lists both as needing it before it refuses one and runs Level 2, so that
    /// a pass means the refused index would have been maintained, and drops everything it created at the end. SQL Server: rows
    /// with random keys inserted in small batches fragment each clustered index; maintained means its fragmentation fell.
    /// PostgreSQL: 90% of the rows deleted and the tables vacuumed leave the indexes bloated; maintained means the index's
    /// relfilenode changed.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to
    /// the connection string of a scratch database holding the current gda schema; without one, a test is skipped. The login
    /// must be able to create tables in gda and, on SQL Server, a database DDL trigger, and on PostgreSQL a function in gda, and
    /// be able to use pgstattuple and set the database's lock_timeout (each leftover test resets it at its start and first
    /// thing in its cleanup). A test refuses a database the adapter has used. Level 2 maintains every gda index the view
    /// lists, not only the test's. Don't point them at a database an adapter is writing to. The tests run in the partition
    /// tests' collection, alone, so that no other test changes gda indexes or logs through the service meanwhile.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGLevel2IndexFailureDatabaseTests
    {
        /// <summary>
        /// What one Level 2 run did: the maintenance log rows it recorded, the service's log lines, and what it handed to its
        /// exception helper.
        /// </summary>
        sealed record Level2RunResult(IReadOnlyList<DbGdaDigMaintenanceLog> RecordedRuns, IReadOnlyList<string> Lines, IReadOnlyList<(string Level, string Prefix, string Message)> LoggedExceptions)
        {
            public string Describe() => $"Lines: {string.Join(" / ", Lines)}. Exceptions logged: {(LoggedExceptions.Count == 0 ? "none" : string.Join(" ", LoggedExceptions.Select(logged => $"[{logged.Level} {logged.Prefix}: {logged.Message}]")))}";
        }

        /// <summary>
        /// Runs the service's Level 2 step once, with Level 2 enabled and due (an interval of 0 minutes, and no window), on the
        /// database given.
        /// </summary>
        static async Task<Level2RunResult> RunLevel2Async(string provider, string connectionString)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DigMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level2DigMaintenanceIntervalMinutes).Returns(0);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DigMaintenanceWindow).Returns(false);
            var exceptionHelper = new Mock<IExceptionHelper>();
            var persister = new Mock<IGenericEntityPersister<DbGdaDigMaintenanceLog>>();
            var service = new DigMaintenanceService(configuration.Object, Mock.Of<IAdapterStopTokens>(), Mock.Of<global::GeotabDIGAdapter.IAdapterEnvironment<DbGdaOServiceTracking>>(),
                null, new DIGAdapterDatabaseObjectNames(), exceptionHelper.Object, persister.Object, Mock.Of<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>(),
                new global::GeotabDIGAdapter.StateMachine<DbGdaMiddlewareVersionInfo>(configuration.Object, []), new StringHelper(), UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString));
            using var capture = new LogLineCapture(typeof(DigMaintenanceService));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var completed = await service.ExecuteLevel2DatabaseMaintenanceIfDueAsync(cancellationTokenSource);

            Assert.True(completed, "Level 2 reported that the other services did not pause.");
            var recordedRuns = persister.Invocations
                .SelectMany(invocation => invocation.Arguments.OfType<IEnumerable<DbGdaDigMaintenanceLog>>())
                .SelectMany(rows => rows)
                .Where(row => row.MaintenanceTypeId == (short)DigMaintenanceType.Level2.Id)
                .ToList();
            var loggedExceptions = exceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException))
                .Select(invocation => (invocation.Arguments[1]?.ToString(), invocation.Arguments[2] as string, $"{(invocation.Arguments[0] as Exception)?.Message} (the database's message: {(invocation.Arguments[0] as Exception)?.GetBaseException().Message})"))
                .ToList();
            return new Level2RunResult(recordedRuns, capture.Lines, loggedExceptions);
        }

        /// <summary>
        /// Asserts that the run recorded one Level 2 row, a successful one.
        /// </summary>
        static void AssertRunRecordedSuccessful(Level2RunResult result)
        {
            var recorded = result.RecordedRuns;
            Assert.True(recorded.Count == 1 && recorded[0].Success == true,$"Expected one successful Level 2 row; the run recorded {recorded.Count}, successful: {string.Join(", ", recorded.Select(row => row.Success))}. {result.Describe()}");
        }

        /// <summary>
        /// Asserts that the service logged at Error, through its own logger or its exception helper's prefix, a line naming
        /// <paramref name="failedIndex"/>.
        /// </summary>
        static void AssertAnErrorNames(Level2RunResult result, string failedIndex)
        {
            var named = result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(failedIndex, StringComparison.Ordinal))
                || result.LoggedExceptions.Any(logged => logged.Level == nameof(NLogLogLevelName.Error) && logged.Prefix != null && logged.Prefix.Contains(failedIndex, StringComparison.Ordinal));
            Assert.True(named, $"Expected an Error line naming the index {failedIndex}. {result.Describe()}");
        }

        const string CompletionLinePrefix = "Level 2 database maintenance completed";

        /// <summary>
        /// Asserts that the run's one completion line is the warning that counts <paramref name="failedOperations"/> failed
        /// index operation(s), followed by <paramref name="note"/> (the passed-over tables' note, or nothing) and the
        /// sentence that ends the count, as the service writes it.
        /// </summary>
        static void AssertCompletedWithWarning(Level2RunResult result, int failedOperations, string note = "")
        {
            var expectedStart = $"WARN|{CompletionLinePrefix} with {failedOperations} index operation(s) failed; see the errors above{note}. ";
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(expectedStart, StringComparison.Ordinal) && completionLines[0].Contains("The run is recorded as successful, and the failed operations will be attempted again in the next run.", StringComparison.Ordinal),
                $"Expected one completion line, the warning starting '{expectedStart}'; found {completionLines.Count}. {result.Describe()}");
        }

        // ---- SQL Server ----

        const string RefusedTable = "Maint42366A_Refused";
        const string RefusedIndex = "IX_Maint42366A_Refused_Key";
        const string PlainTable = "Maint42366B_Plain";
        const string PlainIndex = "IX_Maint42366B_Plain_Key";

        const string SqlServerDropSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42366RefuseAlterIndex') DROP TRIGGER [trgMaint42366RefuseAlterIndex] ON DATABASE;
DROP TABLE IF EXISTS [gda].[Maint42366A_Refused];
DROP TABLE IF EXISTS [gda].[Maint42366B_Plain];";

        // The refused table's name sorts first, so that the view, which orders by table, lists its index first.
        const string SqlServerCreateTablesSql = @"
CREATE TABLE [gda].[Maint42366A_Refused] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_Maint42366A_Refused_Key] ON [gda].[Maint42366A_Refused] (KeyValue);
CREATE TABLE [gda].[Maint42366B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_Maint42366B_Plain_Key] ON [gda].[Maint42366B_Plain] (KeyValue);";

        // A database DDL trigger that refuses every ALTER INDEX - a REBUILD or a REORGANIZE - of the refused index alone, with
        // an error of severity 16 (50000, then 3609 for the rollback). Its message names no object, so that an Error naming the
        // index can only come from the service.
        const string SqlServerCreateTriggerSql = @"
CREATE TRIGGER [trgMaint42366RefuseAlterIndex] ON DATABASE FOR ALTER_INDEX AS
BEGIN
    SET NOCOUNT ON;
    IF EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'IX_Maint42366A_Refused_Key'
    BEGIN
        RAISERROR(N'Maintenance refused by a test trigger.', 16, 1);
        ROLLBACK;
    END
END";

        static async Task<double?> SqlServerFragmentationAsync(SqlConnection connection, string table)
        {
            return await connection.ExecuteScalarAsync<double?>(new CommandDefinition(
                "SELECT MAX(ps.avg_fragmentation_in_percent) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@Name), NULL, NULL, 'LIMITED') ps WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA';",
                new { Name = $"[gda].[{table}]" }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
        }

        sealed record SqlServerLevel2Row { public string TableName { get; set; } public string IndexName { get; set; } public long PartitionNumber { get; set; } public double FragmentationPct { get; set; } }

        /// <summary>
        /// Level 2 on SQL Server, with a database DDL trigger refusing every ALTER INDEX of one gda test index: the other test
        /// index is still maintained, the run is recorded as successful, and an Error line names the refused index.
        /// </summary>
        [Fact]
        public async Task SQLServer_Level2_AnIndexADdlTriggerRefuses_FailsAlone_AndTheOtherIndexIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");

            await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
                // Keys in random order, inserted in 100 committed batches of 50, split pages throughout each clustered index.
                foreach (var table in new[] { RefusedTable, PlainTable })
                {
                    await connection.ExecuteAsync(new CommandDefinition($@"
DECLARE @batch int = 0;
WHILE @batch < 100
BEGIN
    INSERT INTO [gda].[{table}] (KeyValue) SELECT TOP (50) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
    SET @batch += 1;
END;", commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
                }
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateTriggerSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var rows = (await connection.QueryAsync<SqlServerLevel2Row>(new CommandDefinition(
                    "SELECT TableName, IndexName, PartitionNumber, FragmentationPct FROM [gda].[vwStatsForLevel2DigMaintenance] WHERE TableName IN (@Refused, @Plain);",
                    new { Refused = RefusedTable, Plain = PlainTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList();
                var reorganizeThresholdPct = DigMaintenanceThresholds.MSSQL_ReorganizeThreshold_FragmentationPct;
                Assert.True(rows.Any(row => row.IndexName == RefusedIndex && row.FragmentationPct > reorganizeThresholdPct) && rows.Any(row => row.IndexName == PlainIndex && row.FragmentationPct > reorganizeThresholdPct),
                    $"vwStatsForLevel2DigMaintenance doesn't list both {RefusedIndex} and {PlainIndex} as fragmented over the reorganize threshold of {reorganizeThresholdPct}%, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
                var refusedFragmentationBefore = await SqlServerFragmentationAsync(connection, RefusedTable);
                var plainFragmentationBefore = await SqlServerFragmentationAsync(connection, PlainTable);

                var result = await RunLevel2Async("SQLServer", connectionString);

                var plainFragmentationAfter = await SqlServerFragmentationAsync(connection, PlainTable);
                Assert.True(plainFragmentationAfter < plainFragmentationBefore, $"{PlainIndex} was not rebuilt or reorganized: its fragmentation went from {plainFragmentationBefore}% to {plainFragmentationAfter}%. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, RefusedIndex);
                AssertCompletedWithWarning(result, 1);
                var refusedFragmentationAfter = await SqlServerFragmentationAsync(connection, RefusedTable);
                Assert.True(refusedFragmentationAfter == refusedFragmentationBefore, $"{RefusedIndex} was maintained despite the trigger: its fragmentation went from {refusedFragmentationBefore}% to {refusedFragmentationAfter}%.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        // ---- PostgreSQL ----

        const string RaisingTable = "Maint42366A_Raising";
        const string RaisingIndex = "IX_Maint42366A_Raising_Expr";
        const string RaisingPlainTable = "Maint42366B_Plain";
        const string RaisingPlainIndex = "IX_Maint42366B_Plain_Key";

        const string PgDropSql = @"
DROP TABLE IF EXISTS gda.""Maint42366A_Raising"";
DROP TABLE IF EXISTS gda.""Maint42366B_Plain"";
DROP TABLE IF EXISTS gda.""Maint42366Switch"";
DROP FUNCTION IF EXISTS gda.""fnMaint42366Raise""(integer);";

        // An expression B-tree index on a function that raises an error once a row is in the switch table, so that a REINDEX
        // of it fails (P0001) while the switch is on. The error's message names no object, so that an Error naming the index
        // can only come from the service. Neither table is a live queue (Q_*), so both indexes get a plain REINDEX. Autovacuum
        // off, so that nothing but the test vacuums or analyzes the tables.
        const string PgCreateSql = @"
CREATE TABLE gda.""Maint42366Switch"" (""On"" boolean NOT NULL);
CREATE FUNCTION gda.""fnMaint42366Raise""(k integer) RETURNS integer LANGUAGE plpgsql IMMUTABLE AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gda.""Maint42366Switch"") THEN
        RAISE EXCEPTION 'maintenance refused by a test function';
    END IF;
    RETURN k;
END $$;
CREATE TABLE gda.""Maint42366A_Raising"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366A_Raising_Expr"" ON gda.""Maint42366A_Raising"" (gda.""fnMaint42366Raise""(""Key""));
CREATE TABLE gda.""Maint42366B_Plain"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366B_Plain_Key"" ON gda.""Maint42366B_Plain"" (""Key"");";

        sealed record PgLevel2Row { public string IndexName { get; set; } public long IndexSize { get; set; } public double IndexBloatRatio { get; set; } public bool IndexBloatRatioMeasured { get; set; } }

        static async Task<Dictionary<string, long>> PgIndexFileNodesAsync(NpgsqlConnection connection)
        {
            var rows = await connection.QueryAsync<(string IndexName, long FileNode)>(new CommandDefinition(
                @"SELECT c.relname, c.relfilenode::text::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'gda' AND c.relname IN (@Raising, @Plain);",
                new { Raising = RaisingIndex, Plain = RaisingPlainIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            return rows.ToDictionary(row => row.IndexName, row => row.FileNode);
        }

        /// <summary>
        /// Level 2 on PostgreSQL, with a gda expression index whose function raises an error during its REINDEX: the other
        /// test index is still rebuilt, the run is recorded as successful, and an Error line names the refused index. Both
        /// tables are bloated, analyzed and listed by the view as measured candidates before the switch row goes in, since
        /// anything that evaluates the expression afterwards fails. The raising table has twice the rows, so that the view,
        /// which orders by index size, lists its index first.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_Level2_AnIndexWhoseExpressionRaises_FailsAlone_AndTheOtherIndexIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var cancellationToken = TestContext.Current.CancellationToken;

            await connection.ExecuteAsync(new CommandDefinition(PgDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(PgCreateSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                // 90% of the rows deleted and the tables vacuumed: every index page keeps a tenth of its entries. VACUUM can't
                // run in a transaction, nor in a command of more than one statement.
                foreach (var (table, rowCount, columns) in new[] { (RaisingTable, 40000, @"(""Key"") SELECT n"), (RaisingPlainTable, 20000, @"(""Key"", ""Payload"") SELECT n, repeat('x', 40)") })
                {
                    await connection.ExecuteAsync(new CommandDefinition($@"INSERT INTO gda.""{table}"" {columns} FROM generate_series(1, @Rows) AS n;", new { Rows = rowCount }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(new CommandDefinition($@"DELETE FROM gda.""{table}"" WHERE ""Key"" % 10 <> 0;", commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(new CommandDefinition($@"VACUUM gda.""{table}"";", commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(new CommandDefinition($@"ANALYZE gda.""{table}"";", commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                }

                var rows = (await connection.QueryAsync<PgLevel2Row>(new CommandDefinition(
                    @"SELECT ""IndexName"", ""IndexSize"", ""IndexBloatRatio"", ""IndexBloatRatioMeasured"" FROM gda.""vwStatsForLevel2DigMaintenance"" WHERE ""IndexName"" IN (@Raising, @Plain);",
                    new { Raising = RaisingIndex, Plain = RaisingPlainIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                var reindexable = rows.Where(row => row.IndexBloatRatioMeasured && row.IndexBloatRatio > DigMaintenanceThresholds.PG_ReindexThreshold_BloatRatio && row.IndexSize > DigMaintenanceThresholds.PG_ReindexThreshold_IndexSizeBytes).ToList();
                Assert.True(reindexable.Count == 2,
                    $"vwStatsForLevel2DigMaintenance doesn't list both {RaisingIndex} and {RaisingPlainIndex} as measured and bloated over the rebuild threshold, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
                await connection.ExecuteAsync(new CommandDefinition(@"INSERT INTO gda.""Maint42366Switch"" (""On"") VALUES (true);", commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                var fileNodesBefore = await PgIndexFileNodesAsync(connection);

                var result = await RunLevel2Async("PostgreSQL", connectionString);

                var fileNodesAfter = await PgIndexFileNodesAsync(connection);
                Assert.True(fileNodesAfter[RaisingPlainIndex] != fileNodesBefore[RaisingPlainIndex], $"{RaisingPlainIndex} was not rebuilt: its relfilenode is still {fileNodesBefore[RaisingPlainIndex]}. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, RaisingIndex);
                AssertCompletedWithWarning(result, 1);
                Assert.True(fileNodesAfter[RaisingIndex] == fileNodesBefore[RaisingIndex], $"{RaisingIndex} was rebuilt despite its raising expression: its relfilenode changed from {fileNodesBefore[RaisingIndex]} to {fileNodesAfter[RaisingIndex]}.");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(PgDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        // ---- PostgreSQL: a leftover INVALID index whose drop meets a lock timeout ----

        const string LeftoverTable = "Maint42366C_Leftover";
        const string LeftoverTablesIndex = "IX_Maint42366C_Leftover_Key";
        const string Leftover = "IX_Maint42366C_Leftover_Key_ccnew";
        const string LeftoverOnTheSameTable = "IX_Maint42366C_Leftover_Key_ccnew1";
        const string OtherLeftoverTable = "Maint42366D_Leftover";
        const string OtherLeftover = "IX_Maint42366D_Leftover_Key_ccnew";

        const string PgDropLeftoverTestSql = @"
DROP TABLE IF EXISTS gda.""Maint42366C_Leftover"";
DROP TABLE IF EXISTS gda.""Maint42366D_Leftover"";
DROP TABLE IF EXISTS gda.""Maint42366B_Plain"";";

        // Autovacuum off, so that nothing but the test vacuums or analyzes the tables. Neither table is a live queue (Q_*), so
        // their indexes get a plain REINDEX. The Dup column holds one value in every row, so that a unique index built on it
        // concurrently fails and leaves an INVALID index behind, as an interrupted concurrent rebuild does.
        const string PgCreateLeftoverTestSql = @"
CREATE TABLE gda.""Maint42366C_Leftover"" (""Key"" integer NOT NULL, ""Dup"" integer NOT NULL DEFAULT 1, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366C_Leftover_Key"" ON gda.""Maint42366C_Leftover"" (""Key"");
CREATE TABLE gda.""Maint42366D_Leftover"" (""Key"" integer NOT NULL, ""Dup"" integer NOT NULL DEFAULT 1) WITH (autovacuum_enabled = false);
INSERT INTO gda.""Maint42366D_Leftover"" (""Key"") SELECT n FROM generate_series(1, 10) AS n;
CREATE TABLE gda.""Maint42366B_Plain"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366B_Plain_Key"" ON gda.""Maint42366B_Plain"" (""Key"");";

        static string PgQuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

        static Task PgExecuteAsync(NpgsqlConnection connection, string sql, object parameters = null, CancellationToken? cancellationToken = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));

        /// <summary>
        /// Runs every cleanup step, each whatever happened to the ones before it, and then throws what any of them threw.
        /// </summary>
        static async Task CleanUpAsync(params Func<Task>[] steps)
        {
            var failures = new List<Exception>();
            foreach (var step in steps)
            {
                try
                {
                    await step();
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }
            if (failures.Count > 0)
            {
                throw new AggregateException("Cleaning up after the test failed.", failures);
            }
        }

        /// <summary>
        /// Fills the table with <paramref name="rows"/> rows, deletes 90% of them, vacuums it and analyzes it, each committed:
        /// every index page keeps a tenth of its entries, so the table's indexes are bloated.
        /// </summary>
        static async Task PgBloatAsync(NpgsqlConnection connection, string table, int rows)
        {
            await PgExecuteAsync(connection, $@"INSERT INTO gda.""{table}"" (""Key"", ""Payload"") SELECT n, repeat('x', 40) FROM generate_series(1, @Rows) AS n;", new { Rows = rows });
            await PgExecuteAsync(connection, $@"DELETE FROM gda.""{table}"" WHERE ""Key"" % 10 <> 0;");
            await PgExecuteAsync(connection, $@"VACUUM gda.""{table}"";");
            await PgExecuteAsync(connection, $@"ANALYZE gda.""{table}"";");
        }

        /// <summary>
        /// Leaves an INVALID index named <paramref name="leftover"/> on the table, as an interrupted concurrent rebuild leaves
        /// one: a unique index built concurrently on the Dup column fails on its duplicates (23505) and stays behind, INVALID.
        /// </summary>
        static async Task PgCreateLeftoverAsync(NpgsqlConnection connection, string table, string leftover)
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => PgExecuteAsync(connection, $@"CREATE UNIQUE INDEX CONCURRENTLY ""{leftover}"" ON gda.""{table}"" (""Dup"");"));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
            Assert.True(await PgIsInvalidIndexAsync(connection, leftover) == true, $"The failed concurrent build left no INVALID index {leftover} behind.");
        }

        /// <summary>
        /// Whether the gda index is INVALID: <c>true</c> or <c>false</c>, or <c>null</c> if there is no such index.
        /// </summary>
        static Task<bool?> PgIsInvalidIndexAsync(NpgsqlConnection connection, string index) =>
            connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
                @"SELECT NOT i.indisvalid FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'gda' AND c.relname = @Index;",
                new { Index = index }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        static Task<long> PgIndexFileNodeAsync(NpgsqlConnection connection, string index) =>
            connection.ExecuteScalarAsync<long>(new CommandDefinition(
                @"SELECT c.relfilenode::text::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'gda' AND c.relname = @Index;",
                new { Index = index }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        /// <summary>
        /// Sets the database's lock_timeout to 2 seconds, and opens a second connection that holds a SHARE UPDATE EXCLUSIVE lock
        /// on each table given, in a transaction it leaves open: the lock a DROP INDEX CONCURRENTLY takes on its table, and one
        /// a REINDEX's SHARE lock conflicts with, while reads - the view's among them - still go ahead. The setting is applied
        /// to new sessions only, so the connection pools are cleared after it is set.
        /// </summary>
        static async Task<(NpgsqlConnection LockHolder, NpgsqlTransaction LockTransaction)> PgLockTablesUnderALockTimeoutAsync(NpgsqlConnection connection, string connectionString, string database, params string[] tables)
        {
            await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout = '2s';");
            NpgsqlConnection.ClearAllPools();
            var lockHolder = await OpenPostgreSqlAsync(connectionString);
            var lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
            foreach (var table in tables)
            {
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE gda.""{table}"" IN SHARE UPDATE EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            }
            return (lockHolder, lockTransaction);
        }

        /// <summary>
        /// Cleans up after a leftover test, each step whatever happened to the ones before it: the database's lock_timeout
        /// reset first, and the pools cleared, then the lock released and the tables dropped.
        /// </summary>
        static Task CleanUpLeftoverTestAsync(NpgsqlConnection connection, string database, NpgsqlConnection lockHolder, NpgsqlTransaction lockTransaction) => CleanUpAsync(
            () => PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout TO DEFAULT;", cancellationToken: CancellationToken.None),
            () => { NpgsqlConnection.ClearAllPools(); return Task.CompletedTask; },
            () => lockTransaction != null ? lockTransaction.RollbackAsync(CancellationToken.None) : Task.CompletedTask,
            () => lockTransaction != null ? lockTransaction.DisposeAsync().AsTask() : Task.CompletedTask,
            () => lockHolder != null ? lockHolder.DisposeAsync().AsTask() : Task.CompletedTask,
            () => PgExecuteAsync(connection, PgDropLeftoverTestSql, cancellationToken: CancellationToken.None));

        /// <summary>
        /// Level 2 on PostgreSQL, with two INVALID leftovers of an interrupted concurrent rebuild on one gda table, the
        /// database's lock_timeout set to 2 seconds, and another connection holding a lock on that table: the first leftover's
        /// drop stops at the lock timeout (55P03), and is logged and counted as one failed index operation; the table is then
        /// passed over for the rest of the run - the other leftover's drop isn't attempted, which would have been the run's
        /// second lock timeout, and neither is the REINDEX of the table's bloated index, which would have waited for the same
        /// lock; planning goes on, another table's index is rebuilt, and the run is recorded as successful, its completion
        /// warning counting one failed operation and one table passed over.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_Level2_ALockTimeoutOnALeftoversDrop_IsCounted_PassesOverItsTable_AndTheRunGoesOn()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var database = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT current_database();", cancellationToken: TestContext.Current.CancellationToken));

            await CleanUpLeftoverTestAsync(connection, database, null, null);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateLeftoverTestSql);
                await PgBloatAsync(connection, LeftoverTable, 40000);
                await PgBloatAsync(connection, RaisingPlainTable, 20000);
                var rows = (await connection.QueryAsync<PgLevel2Row>(new CommandDefinition(
                    @"SELECT ""IndexName"", ""IndexSize"", ""IndexBloatRatio"", ""IndexBloatRatioMeasured"" FROM gda.""vwStatsForLevel2DigMaintenance"" WHERE ""IndexName"" IN (@Locked, @Plain);",
                    new { Locked = LeftoverTablesIndex, Plain = RaisingPlainIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList();
                var reindexable = rows.Where(row => row.IndexBloatRatioMeasured && row.IndexBloatRatio > DigMaintenanceThresholds.PG_ReindexThreshold_BloatRatio && row.IndexSize > DigMaintenanceThresholds.PG_ReindexThreshold_IndexSizeBytes).ToList();
                Assert.True(reindexable.Count == 2,
                    $"vwStatsForLevel2DigMaintenance doesn't list both {LeftoverTablesIndex} and {RaisingPlainIndex} as measured and bloated over the rebuild threshold, so the test can't tell whether the locked table is passed over. It lists: {string.Join("; ", rows)}.");
                await PgCreateLeftoverAsync(connection, LeftoverTable, Leftover);
                await PgCreateLeftoverAsync(connection, LeftoverTable, LeftoverOnTheSameTable);
                var lockedTablesIndexFileNodeBefore = await PgIndexFileNodeAsync(connection, LeftoverTablesIndex);
                var plainIndexFileNodeBefore = await PgIndexFileNodeAsync(connection, RaisingPlainIndex);
                (lockHolder, lockTransaction) = await PgLockTablesUnderALockTimeoutAsync(connection, connectionString, database, LeftoverTable);

                var result = await RunLevel2Async("PostgreSQL", connectionString);

                Assert.True(await PgIndexFileNodeAsync(connection, RaisingPlainIndex) != plainIndexFileNodeBefore, $"{RaisingPlainIndex} was not rebuilt: its relfilenode is still {plainIndexFileNodeBefore}. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                var dropFailures = result.LoggedExceptions.Where(logged => logged.Level == nameof(NLogLogLevelName.Error) && logged.Prefix != null && logged.Prefix.Contains("could not drop the INVALID index", StringComparison.Ordinal)).ToList();
                Assert.True(dropFailures.Count == 1 && (dropFailures[0].Prefix.Contains($"gda.{Leftover} on table gda.", StringComparison.Ordinal) || dropFailures[0].Prefix.Contains($"gda.{LeftoverOnTheSameTable} on table gda.", StringComparison.Ordinal))
                    && dropFailures[0].Prefix.Contains("the table's other indexes are passed over for the rest of this run", StringComparison.Ordinal),
                    $"Expected one Error line for a leftover's drop, stopped by the lock timeout, passing over its table. {result.Describe()}");
                Assert.DoesNotContain(result.Lines, line => line.Contains("second lock timeout", StringComparison.Ordinal));
                AssertCompletedWithWarning(result, 1, "; 1 table(s) passed over for the rest of this run after a lock timeout");
                Assert.True(await PgIndexFileNodeAsync(connection, LeftoverTablesIndex) == lockedTablesIndexFileNodeBefore, $"{LeftoverTablesIndex} was rebuilt despite the lock held on its table. {result.Describe()}");
                Assert.True(await PgIsInvalidIndexAsync(connection, Leftover) == true && await PgIsInvalidIndexAsync(connection, LeftoverOnTheSameTable) == true, $"A leftover was dropped despite the lock held on its table. {result.Describe()}");
            }
            finally
            {
                await CleanUpLeftoverTestAsync(connection, database, lockHolder, lockTransaction);
            }
        }

        /// <summary>
        /// Level 2 on PostgreSQL, with an INVALID leftover on each of two gda tables, the database's lock_timeout set to 2
        /// seconds, and another connection holding a lock on both tables: the first drop's lock timeout is counted, and the
        /// second's, the run's second lock timeout, ends the run - rethrown from the drop, logged as the failure that ends the
        /// run and recorded as a failed run, with no completion line.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_Level2_ASecondLockTimeoutOnALeftoversDrop_EndsTheRun()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var database = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT current_database();", cancellationToken: TestContext.Current.CancellationToken));

            await CleanUpLeftoverTestAsync(connection, database, null, null);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateLeftoverTestSql);
                await PgExecuteAsync(connection, $@"INSERT INTO gda.""{LeftoverTable}"" (""Key"") SELECT n FROM generate_series(1, 10) AS n;");
                await PgCreateLeftoverAsync(connection, LeftoverTable, Leftover);
                await PgCreateLeftoverAsync(connection, OtherLeftoverTable, OtherLeftover);
                (lockHolder, lockTransaction) = await PgLockTablesUnderALockTimeoutAsync(connection, connectionString, database, LeftoverTable, OtherLeftoverTable);

                var result = await RunLevel2Async("PostgreSQL", connectionString);

                var recorded = result.RecordedRuns;
                Assert.True(recorded.Count == 1 && recorded[0].Success == false, $"Expected one failed Level 2 row; the run recorded {recorded.Count}, successful: {string.Join(", ", recorded.Select(row => row.Success))}. {result.Describe()}");
                Assert.True(result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && (line.Contains($"gda.{Leftover} on table gda.", StringComparison.Ordinal) || line.Contains($"gda.{OtherLeftover} on table gda.", StringComparison.Ordinal))
                    && line.Contains("second lock timeout in this run, which ends the run", StringComparison.Ordinal)), $"Expected an Error line saying that a leftover's drop met the run's second lock timeout. {result.Describe()}");
                Assert.True(result.LoggedExceptions.Count(logged => logged.Prefix != null && logged.Prefix.Contains("could not drop the INVALID index", StringComparison.Ordinal)) == 1, $"Expected the first drop's lock timeout to be logged as a failed index operation. {result.Describe()}");
                Assert.True(result.LoggedExceptions.Any(logged => logged.Level == nameof(NLogLogLevelName.Error) && logged.Prefix != null && logged.Prefix.Contains("Level 2 database maintenance failed", StringComparison.Ordinal)), $"Expected the run-ending failure to be logged as the run's failure. {result.Describe()}");
                Assert.DoesNotContain(result.Lines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal));
                Assert.True(await PgIsInvalidIndexAsync(connection, Leftover) == true && await PgIsInvalidIndexAsync(connection, OtherLeftover) == true, $"A leftover was dropped despite the lock held on its table. {result.Describe()}");
            }
            finally
            {
                await CleanUpLeftoverTestAsync(connection, database, lockHolder, lockTransaction);
            }
        }
    }
}
