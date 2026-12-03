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
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="DatabaseMaintenanceService2"/>'s Level 1 maintenance against a real database, on each engine, with two
    /// test tables that both need maintenance, one of which the database refuses to maintain: on SQL Server, a database DDL
    /// trigger that raises an error and rolls back an UPDATE STATISTICS of that table; on PostgreSQL, an expression index on
    /// a function that raises an error once a row is in a switch table (ANALYZE evaluates an index's expressions), or a lock
    /// that another connection holds on the table under a database-wide lock_timeout. One such table used to fail the whole
    /// run, on every run, and every table after it went unmaintained. The run must now maintain the other table and be
    /// recorded as successful, its completion line must be the warning that counts one failed table, and an Error line must
    /// name the refused table. The same goes for a table whose statement times out: on PostgreSQL, a statement_timeout set
    /// for the service's sessions, or Npgsql's own command timeout, while another connection holds a lock on the table; on
    /// SQL Server, SqlClient's command timeout while a database DDL trigger makes that table's UPDATE STATISTICS wait. The
    /// command timeout tests give the service's maintenance statements a timeout of seconds, by swapping its statement
    /// repository for one built with it, as the unit tests swap it for a mock: the service's own is an hour. The service's
    /// unit tests mock the statements; only a real database shows how each refusal and timeout arrives.
    /// <para>
    /// Every test here is a reproduction: it fails until the run goes on past a refused or timed-out table. Each test creates
    /// its tables, named with Maint42377 or Maint42636 (it first drops any that an earlier run left), makes both tables need Level 1 maintenance,
    /// checks that the view lists both as needing it, the refused one first, before it refuses one and runs the service, so
    /// that a pass means the run went on past the refused table, and drops everything it created at the end. SQL Server:
    /// rows inserted after the clustered index was built, with automatic statistics updates off for it, leave modifications
    /// since the last statistics update; the refused table gets more, so that the view, which numbers its rows by
    /// modifications, lists it first; maintained means the other table's statistics' last update moved. PostgreSQL: rows
    /// inserted into tables never analyzed, with autovacuum off, leave modifications since the last analyze, and a tenth of
    /// the refused table's rows deleted gives it dead tuples, so that the view, which orders by the ratio of dead tuples,
    /// lists it first - both tables are analyzed only; maintained means the other table's last_analyze was set.
    /// </para>
    /// <para>
    /// Opt-in: the scratch adapter database (a cumulative install or one upgraded to 5.3.0.0 or later) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names;
    /// without one, a test is skipped. The login must be able to create tables in the adapter's schema (public or dbo), and
    /// to change the database: on SQL Server to create a database DDL trigger; on PostgreSQL to create a function and set the
    /// database's lock_timeout. The service maintains every table the view lists, not only the test's. Don't point it at a
    /// database an adapter is writing to. The tests run in <see cref="GcapDatabaseTestCollection"/>, alone, so that no other
    /// test logs through the service while a test reads its log lines.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class DatabaseMaintenanceService2Level1TableFailureDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;
        const string CompletionLinePrefix = "Level 1 database maintenance completed";
        const string OneFailureCompletionLineStart = "WARN|Level 1 database maintenance completed with 1 table(s) failed; see the errors above.";
        const string RecordedAsSuccessfulSentence = "The run is recorded as successful, and the failed tables will be attempted again in the next run.";
        const string RefusedTableErrorText = "Level 1 database maintenance could not";

        /// <summary>
        /// How long a test waits for PostgreSQL's cumulative statistics to show a change: they are flushed to shared memory
        /// some time after the statement that changed them.
        /// </summary>
        static readonly TimeSpan StatisticsWait = TimeSpan.FromSeconds(15);

        /// <summary>
        /// What one Level 1 run did: its maintenance log, its log lines, and the exceptions it logged.
        /// </summary>
        sealed record Level1RunResult(DbDBMaintenanceLog2 MaintenanceLog, IReadOnlyList<string> Lines, string LoggedExceptions);

        /// <summary>
        /// The service, on the database the context connects to, with Level 1 enabled and due (it has never run), and the
        /// real <see cref="StringHelper"/>.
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
        /// The exceptions handed to the exception helper, each with the prefix it was logged with and its innermost exception's message.
        /// </summary>
        static string LoggedExceptions(Mock<IExceptionHelper> exceptionHelper)
        {
            var logged = exceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException))
                .Select(invocation => $"[{invocation.Arguments[2]}: {(invocation.Arguments[0] as Exception)?.Message} (the database's message: {(invocation.Arguments[0] as Exception)?.GetBaseException().Message})]")
                .ToList();
            return logged.Count == 0 ? "none" : string.Join(" ", logged);
        }

        /// <summary>
        /// Runs Level 1 once on the database given; with <paramref name="maintenanceStatementTimeoutSeconds"/>, its maintenance
        /// statements get that command timeout instead of the service's hour, through a statement repository swapped in by
        /// reflection.
        /// </summary>
        static async Task<Level1RunResult> RunLevel1Async(string provider, string connectionString, int? maintenanceStatementTimeoutSeconds = null)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString);
            var service = CreateService(context, exceptionHelper.Object);
            if (maintenanceStatementTimeoutSeconds != null)
            {
                typeof(DatabaseMaintenanceService2).GetField("maintenanceStatementRepo", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(service, new BaseRepository<DbDBMaintenanceLog2>(context, maintenanceStatementTimeoutSeconds.Value));
            }
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            return new Level1RunResult(maintenanceLog, capture.Lines, LoggedExceptions(exceptionHelper));
        }

        static void AssertRunRecordedSuccessful(Level1RunResult result)
        {
            Assert.NotNull(result.MaintenanceLog);
            Assert.True(result.MaintenanceLog.Success, $"The Level 1 run was recorded as failed. Exceptions logged: {result.LoggedExceptions}");
        }

        /// <summary>
        /// Asserts that the run completed with one failed table: exactly one completion line, the warning that counts one
        /// failed table and says the run is recorded as successful, and an Error line saying that Level 1 could not maintain
        /// the table, naming it with its schema.
        /// </summary>
        static void AssertCompletedWithOneFailure(Level1RunResult result, string failedQualifiedTable)
        {
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && completionLines[0].Contains(RecordedAsSuccessfulSentence, StringComparison.Ordinal),
                $"Expected one completion line, starting '{OneFailureCompletionLineStart}' and saying '{RecordedAsSuccessfulSentence}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.Lines)}");
            Assert.True(result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(RefusedTableErrorText, StringComparison.Ordinal) && line.Contains(failedQualifiedTable, StringComparison.Ordinal)),
                $"Expected an Error line saying '{RefusedTableErrorText}' and naming the table {failedQualifiedTable}. Lines: {string.Join(" / ", result.Lines)}");
        }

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
        /// Reads <paramref name="read"/> until <paramref name="isDone"/> holds or <see cref="StatisticsWait"/> has passed, and
        /// returns the last value read.
        /// </summary>
        static async Task<T> PollAsync<T>(Func<Task<T>> read, Func<T, bool> isDone)
        {
            var deadline = DateTime.UtcNow + StatisticsWait;
            var value = await read();
            while (!isDone(value) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, TestContext.Current.CancellationToken);
                value = await read();
            }
            return value;
        }

        // ---- SQL Server ----

        static async Task SqlServerExecuteAsync(string connectionString, string sql, object parameters = null, CancellationToken? cancellationToken = null)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken ?? TestContext.Current.CancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// The latest update of any statistics object on the dbo table, or <c>null</c> if none has been built.
        /// </summary>
        static async Task<DateTime?> SqlServerLastStatisticsUpdateAsync(string connectionString, string table)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                "SELECT MAX(sp.last_updated) FROM sys.stats s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp WHERE s.object_id = OBJECT_ID(@Name);",
                new { Name = $"[dbo].[{table}]" }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
        }

        sealed record SqlServerLevel1Row { public long RowId { get; set; } public string TableName { get; set; } public long ModsSinceLastStatsUpdate { get; set; } public double PctModsSinceLastStatsUpdate { get; set; } }

        /// <summary>
        /// Asserts that the view lists both tables over the statistics update thresholds, the refused one first in the order
        /// the service reads it (by RowId).
        /// </summary>
        static async Task AssertTheViewListsBothTablesRefusedFirstAsync(string connectionString, string refusedTable, string otherTable)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            var rows = (await connection.QueryAsync<SqlServerLevel1Row>(new CommandDefinition(
                "SELECT RowId, TableName, ModsSinceLastStatsUpdate, PctModsSinceLastStatsUpdate FROM [dbo].[vwStatsForLevel1DBMaintenance] ORDER BY RowId;",
                commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList();
            const double updateStatisticsThresholdPct = 10;
            var refused = rows.FirstOrDefault(row => row.TableName == refusedTable);
            var other = rows.FirstOrDefault(row => row.TableName == otherTable);
            Assert.True(refused != null && other != null && refused.PctModsSinceLastStatsUpdate > updateStatisticsThresholdPct && other.PctModsSinceLastStatsUpdate > updateStatisticsThresholdPct && refused.RowId < other.RowId,
                $"vwStatsForLevel1DBMaintenance doesn't list both {refusedTable} and {otherTable} over the statistics update threshold of {updateStatisticsThresholdPct}%, {refusedTable} first, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows.Where(row => row.TableName == refusedTable || row.TableName == otherTable))}.");
        }

        const string TriggerRefusedTable = "Maint42377A_Refused";
        const string TriggerPlainTable = "Maint42377B_Plain";

        const string SqlServerDropTriggerTestSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42377RefuseUpdateStatistics') DROP TRIGGER [trgMaint42377RefuseUpdateStatistics] ON DATABASE;
DROP TABLE IF EXISTS [dbo].[Maint42377A_Refused];
DROP TABLE IF EXISTS [dbo].[Maint42377B_Plain];";

        // Each clustered index is built over 100 rows, so that its statistics exist with a last update, and with
        // STATISTICS_NORECOMPUTE, so that no automatic update resets the modifications the rows inserted after it leave.
        // The refused table gets 6,000 of them and the other 3,000: the view numbers its rows by modifications, most first.
        const string SqlServerCreateTriggerTestTablesSql = @"
CREATE TABLE [dbo].[Maint42377A_Refused] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [dbo].[Maint42377A_Refused] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42377A_Refused_Key] ON [dbo].[Maint42377A_Refused] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);
CREATE TABLE [dbo].[Maint42377B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [dbo].[Maint42377B_Plain] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42377B_Plain_Key] ON [dbo].[Maint42377B_Plain] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);";

        const string SqlServerModifyTriggerTestTablesSql = @"
INSERT INTO [dbo].[Maint42377A_Refused] (KeyValue) SELECT TOP (6000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
INSERT INTO [dbo].[Maint42377B_Plain] (KeyValue) SELECT TOP (3000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;";

        // A database DDL trigger that refuses every UPDATE STATISTICS of the refused table alone, with an error of severity
        // 16 (50000, then 3609 for the rollback). The table is looked for in both of the event's object elements, since the
        // element that names an UPDATE STATISTICS's table isn't the same for every event type. Its message names no object, so
        // that a line naming the table can only come from the service.
        const string SqlServerCreateTriggerSql = @"
CREATE TRIGGER [trgMaint42377RefuseUpdateStatistics] ON DATABASE FOR UPDATE_STATISTICS AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @event xml = EVENTDATA();
    IF @event.value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'Maint42377A_Refused'
        OR @event.value('(/EVENT_INSTANCE/TargetObjectName)[1]', 'sysname') = N'Maint42377A_Refused'
    BEGIN
        RAISERROR(N'Maintenance refused by a test trigger.', 16, 1);
        ROLLBACK;
    END
END";

        /// <summary>
        /// Level 1 on SQL Server, with a database DDL trigger refusing every UPDATE STATISTICS of one test table: the other
        /// test table's statistics are still updated, the run is recorded as successful with the warning completion line, and
        /// an Error line names the refused table.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level1_ATableADdlTriggerRefuses_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");

            await SqlServerExecuteAsync(connectionString, SqlServerDropTriggerTestSql);
            try
            {
                await SqlServerExecuteAsync(connectionString, SqlServerCreateTriggerTestTablesSql);
                await SqlServerExecuteAsync(connectionString, SqlServerModifyTriggerTestTablesSql);
                await SqlServerExecuteAsync(connectionString, SqlServerCreateTriggerSql);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connectionString, TriggerRefusedTable, TriggerPlainTable);
                var plainLastUpdateBefore = await SqlServerLastStatisticsUpdateAsync(connectionString, TriggerPlainTable);

                var result = await RunLevel1Async("SQLServer", connectionString);

                var plainLastUpdateAfter = await SqlServerLastStatisticsUpdateAsync(connectionString, TriggerPlainTable);
                Assert.True(plainLastUpdateAfter > plainLastUpdateBefore, $"The statistics of {TriggerPlainTable} were not updated: their last update went from {plainLastUpdateBefore:O} to {plainLastUpdateAfter:O}. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, $"dbo.{TriggerRefusedTable}");
            }
            finally
            {
                await SqlServerExecuteAsync(connectionString, SqlServerDropTriggerTestSql, cancellationToken: CancellationToken.None);
            }
        }

        // ---- PostgreSQL ----

        static async Task<NpgsqlConnection> OpenPostgreSqlAsync(string connectionString)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        static Task PgExecuteAsync(NpgsqlConnection connection, string sql, object parameters = null, CancellationToken? cancellationToken = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));

        static string PgQuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

        /// <summary>
        /// Fills each table with 5,000 rows, and deletes a tenth of the first's, each committed. Neither has been analyzed, so
        /// each has more modifications since its last analyze than a tenth of its live tuples; the first has dead tuples of
        /// about 0.11 of its live tuples - under the vacuum thresholds, so that both are analyzed only - and the other none,
        /// so that the view, which orders by the ratio of dead tuples, lists the first first.
        /// </summary>
        static async Task PgMakeBothTablesNeedAnAnalyzeAsync(NpgsqlConnection connection, string firstTable, string otherTable)
        {
            foreach (var table in new[] { firstTable, otherTable })
            {
                await PgExecuteAsync(connection, $@"INSERT INTO public.""{table}"" (""Key"") SELECT n FROM generate_series(1, 5000) AS n;");
            }
            await PgExecuteAsync(connection, $@"DELETE FROM public.""{firstTable}"" WHERE ""Key"" % 10 = 0;");
        }

        sealed record PgLevel1Row { public long RowId { get; set; } public string TableName { get; set; } public long DeadTuples { get; set; } public double? PctDeadTuples { get; set; } public double? PctModsSinceLastAnalyze { get; set; } }

        /// <summary>
        /// Asserts that the view lists both tables as needing an analyze only, the refused one first in the order the service
        /// reads it (by RowId). The cumulative statistics the view reads lag the statements that changed them, so the view is
        /// read until it does, for up to <see cref="StatisticsWait"/>.
        /// </summary>
        static async Task AssertTheViewListsBothTablesRefusedFirstAsync(NpgsqlConnection connection, string refusedTable, string otherTable)
        {
            const double vacuumThresholdDeadTupleRatio = 0.2;
            const long vacuumThresholdDeadTuples = 1000;
            const double analyzeThresholdRatio = 0.1;
            static bool AnalyzeOnly(PgLevel1Row row) => row != null && (row.PctDeadTuples ?? 0) <= vacuumThresholdDeadTupleRatio && row.DeadTuples <= vacuumThresholdDeadTuples && row.PctModsSinceLastAnalyze > analyzeThresholdRatio;
            var rows = await PollAsync(
                async () => (await connection.QueryAsync<PgLevel1Row>(new CommandDefinition(
                    @"SELECT ""RowId"", ""TableName"", ""DeadTuples"", ""PctDeadTuples""::double precision AS ""PctDeadTuples"", ""PctModsSinceLastAnalyze""::double precision AS ""PctModsSinceLastAnalyze"" FROM public.""vwStatsForLevel1DBMaintenance"" WHERE ""TableName"" IN (@Refused, @Other) ORDER BY ""RowId"";",
                    new { Refused = refusedTable, Other = otherTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList(),
                rows => rows.Count == 2 && rows[0].TableName == refusedTable && rows[0].PctDeadTuples > 0 && rows.All(AnalyzeOnly));
            Assert.True(rows.Count == 2 && rows[0].TableName == refusedTable && rows[0].PctDeadTuples > 0 && rows.All(AnalyzeOnly),
                $"vwStatsForLevel1DBMaintenance doesn't list both {refusedTable} and {otherTable} as needing an analyze only, {refusedTable} first, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
        }

        /// <summary>
        /// When the public table was last analyzed, by ANALYZE or VACUUM (ANALYZE), or <c>null</c> if it never was.
        /// </summary>
        static Task<DateTime?> PgLastAnalyzeAsync(NpgsqlConnection connection, string table) =>
            connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                @"SELECT last_analyze FROM pg_stat_user_tables WHERE schemaname = 'public' AND relname = @Table;",
                new { Table = table }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        const string RaisingTable = "Maint42377A_Raising";
        const string RaisingPlainTable = "Maint42377B_Plain";

        const string PgDropRaisingTestSql = @"
DROP TABLE IF EXISTS public.""Maint42377A_Raising"";
DROP TABLE IF EXISTS public.""Maint42377B_Plain"";
DROP TABLE IF EXISTS public.""Maint42377Switch"";
DROP FUNCTION IF EXISTS public.""fnMaint42377Raise""(integer);";

        // An expression index on a function that raises an error once a row is in the switch table, so that an ANALYZE of
        // its table, which evaluates the index's expression on the rows it samples, fails (P0001) while the switch is on. The
        // error's message names no object, so that a line naming the table can only come from the service. Autovacuum off,
        // so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateRaisingTestSql = @"
CREATE TABLE public.""Maint42377Switch"" (""On"" boolean NOT NULL);
CREATE FUNCTION public.""fnMaint42377Raise""(k integer) RETURNS integer LANGUAGE plpgsql IMMUTABLE AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM public.""Maint42377Switch"") THEN
        RAISE EXCEPTION 'maintenance refused by a test function';
    END IF;
    RETURN k;
END $$;
CREATE TABLE public.""Maint42377A_Raising"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42377A_Raising_Expr"" ON public.""Maint42377A_Raising"" (public.""fnMaint42377Raise""(""Key""));
CREATE TABLE public.""Maint42377B_Plain"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// Level 1 on PostgreSQL, with an expression index whose function raises an error during its table's ANALYZE: the
        /// other test table is still analyzed, the run is recorded as successful with the warning completion line, and an Error
        /// line names the refused table. The switch row goes in after the view has listed both tables.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level1_ATableWhoseIndexExpressionRaises_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);

            await PgExecuteAsync(connection, PgDropRaisingTestSql);
            try
            {
                await PgExecuteAsync(connection, PgCreateRaisingTestSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, RaisingTable, RaisingPlainTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, RaisingTable, RaisingPlainTable);
                await PgExecuteAsync(connection, @"INSERT INTO public.""Maint42377Switch"" (""On"") VALUES (true);");

                var result = await RunLevel1Async("PostgreSQL", connectionString);

                var plainLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, RaisingPlainTable), lastAnalyze => lastAnalyze != null);
                Assert.True(plainLastAnalyze != null, $"{RaisingPlainTable} was not analyzed: its last_analyze is still null. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, $"public.{RaisingTable}");
                var raisingLastAnalyze = await PgLastAnalyzeAsync(connection, RaisingTable);
                Assert.True(raisingLastAnalyze == null, $"{RaisingTable} was analyzed despite its raising index expression: its last_analyze is {raisingLastAnalyze:O}.");
            }
            finally
            {
                await PgExecuteAsync(connection, PgDropRaisingTestSql, cancellationToken: CancellationToken.None);
            }
        }

        const string LockedTable = "Maint42377A_Locked";
        const string FreeTable = "Maint42377B_Free";

        const string PgDropLockTestSql = @"
DROP TABLE IF EXISTS public.""Maint42377A_Locked"";
DROP TABLE IF EXISTS public.""Maint42377B_Free"";";

        // Autovacuum off, so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateLockTestSql = @"
CREATE TABLE public.""Maint42377A_Locked"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE TABLE public.""Maint42377B_Free"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// Level 1 on PostgreSQL, with the database's lock_timeout set to 2 seconds and another connection holding a lock on
        /// one test table that its ANALYZE must wait for (SHARE UPDATE EXCLUSIVE, the lock an ANALYZE takes, which conflicts
        /// with itself): the ANALYZE stops at the lock timeout (55P03), the other test table is still analyzed, and the run is
        /// recorded as successful, its completion line counting the locked table as one failed table. The setting is applied
        /// to new sessions only, so the connection pools are cleared after it is set and after it is reset - at the start, in
        /// case an earlier run left it set, and first in the cleanup.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level1_ALockTimeoutOnOneTable_FailsItAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            var database = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT current_database();", cancellationToken: TestContext.Current.CancellationToken));

            await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout TO DEFAULT;");
            NpgsqlConnection.ClearAllPools();
            await PgExecuteAsync(connection, PgDropLockTestSql);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateLockTestSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, LockedTable, FreeTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, LockedTable, FreeTable);

                await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout = '2s';");
                NpgsqlConnection.ClearAllPools();
                lockHolder = await OpenPostgreSqlAsync(connectionString);
                lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE public.""{LockedTable}"" IN SHARE UPDATE EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var result = await RunLevel1Async("PostgreSQL", connectionString);

                var freeLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, FreeTable), lastAnalyze => lastAnalyze != null);
                Assert.True(freeLastAnalyze != null, $"{FreeTable} was not analyzed: its last_analyze is still null. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, $"public.{LockedTable}");
                var lockedLastAnalyze = await PgLastAnalyzeAsync(connection, LockedTable);
                Assert.True(lockedLastAnalyze == null, $"{LockedTable} was analyzed despite the lock held on it: its last_analyze is {lockedLastAnalyze:O}.");
            }
            finally
            {
                // The setting is reset first, and each step is taken whatever happened to the ones before it: rolling back
                // on a lock holder whose connection was lost throws, and must not leave the database's lock_timeout set.
                await CleanUpAsync(
                    () => PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout TO DEFAULT;", cancellationToken: CancellationToken.None),
                    () => { NpgsqlConnection.ClearAllPools(); return Task.CompletedTask; },
                    () => lockTransaction != null ? lockTransaction.RollbackAsync(CancellationToken.None) : Task.CompletedTask,
                    () => lockTransaction != null ? lockTransaction.DisposeAsync().AsTask() : Task.CompletedTask,
                    () => lockHolder != null ? lockHolder.DisposeAsync().AsTask() : Task.CompletedTask,
                    () => PgExecuteAsync(connection, PgDropLockTestSql, cancellationToken: CancellationToken.None));
            }
        }

        // ---- Timeouts (both engines) ----

        /// <summary>
        /// The timeout, in seconds, that a timeout test gives the statements it makes time out: long enough that the service's
        /// other statements, and its read of the view, finish within it, and short enough for a test.
        /// </summary>
        const int TestTimeoutSeconds = 12;

        /// <summary>
        /// The line the service logs for a table that failed at a lock timeout, which a timeout test's table must not get: a
        /// lock_timeout left set on the database would fail the table for the wrong reason.
        /// </summary>
        const string LockTimeoutErrorText = "waited longer than the lock timeout";

        /// <summary>
        /// Asserts that the run completed with failed tables, however many - every Level 1 statement of a timeout test's run
        /// has its short timeout, so another table the view lists may time out too - and that the test's other table, which
        /// must be maintained, did not fail: exactly one completion line, the warning that counts failed tables and says the
        /// run is recorded as successful, and no Error line saying that Level 1 could not maintain
        /// <paramref name="otherQualifiedTable"/>.
        /// </summary>
        static void AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(Level1RunResult result, string otherQualifiedTable)
        {
            const string failuresCompletionLineStart = "WARN|Level 1 database maintenance completed with ";
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(failuresCompletionLineStart, StringComparison.Ordinal) && completionLines[0].Contains(RecordedAsSuccessfulSentence, StringComparison.Ordinal),
                $"Expected one completion line, starting '{failuresCompletionLineStart}' and saying '{RecordedAsSuccessfulSentence}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.Lines)}");
            Assert.DoesNotContain(result.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(RefusedTableErrorText, StringComparison.Ordinal) && line.Contains($"{otherQualifiedTable}.", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(RefusedTableErrorText, StringComparison.Ordinal) && line.Contains($"{otherQualifiedTable},", StringComparison.Ordinal));
        }

        /// <summary>
        /// Asserts that an Error line says that Level 1 could not perform <paramref name="operation"/> because the statement
        /// timed out, quotes a provider message that starts with <paramref name="providerMessageStart"/>, and says the run
        /// goes on.
        /// </summary>
        static void AssertATimeoutErrorFor(Level1RunResult result, string operation, string providerMessageStart)
        {
            var expectedStart = $"ERROR|Level 1 database maintenance could not {operation}, because the statement timed out; it took ";
            Assert.True(result.Lines.Any(line => line.StartsWith(expectedStart, StringComparison.Ordinal) && line.Contains($" in all, retries included. The database's message: {providerMessageStart}", StringComparison.Ordinal)
                    && line.Contains("This table is counted as failed, and the run goes on to the next table.", StringComparison.Ordinal)),
                $"Expected an Error line starting '{expectedStart}' and quoting a message starting '{providerMessageStart}'. Lines: {string.Join(" / ", result.Lines)}");
        }

        /// <summary>
        /// <paramref name="connectionString"/> with PostgreSQL's statement_timeout set, through its Options, for every session
        /// opened with it: only the service's sessions get it, not those of a test running alongside on the same database.
        /// </summary>
        static string WithStatementTimeout(string connectionString, int seconds)
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            builder.Options = $"{builder.Options} -c statement_timeout={seconds * 1000}".Trim();
            return builder.ConnectionString;
        }

        const string TimeoutLockedTable = "Maint42636A_Locked";
        const string TimeoutFreeTable = "Maint42636B_Free";

        const string PgDropTimeoutTestSql = @"
DROP TABLE IF EXISTS public.""Maint42636A_Locked"";
DROP TABLE IF EXISTS public.""Maint42636B_Free"";";

        // Autovacuum off, so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateTimeoutTestSql = @"
CREATE TABLE public.""Maint42636A_Locked"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE TABLE public.""Maint42636B_Free"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// The ways a PostgreSQL timeout test makes the locked table's ANALYZE time out: PostgreSQL's statement_timeout, set for
        /// the service's sessions (a bare 57014), or Npgsql's own command timeout (an NpgsqlException whose inner exception is
        /// a TimeoutException, which reaches the service as that TimeoutException alone, inside the repository's wrapper).
        /// </summary>
        public enum PostgreSqlTimeout
        {
            StatementTimeout,
            NpgsqlCommandTimeout
        }

        /// <summary>
        /// Level 1 on PostgreSQL, with another connection holding a lock on one test table that its ANALYZE must wait for
        /// (SHARE UPDATE EXCLUSIVE, the lock an ANALYZE takes, which conflicts with itself) and no lock_timeout, so that the
        /// ANALYZE waits until it times out after <see cref="TestTimeoutSeconds"/> seconds: by a statement_timeout set for the
        /// service's sessions through the connection string, or by the command timeout given to its maintenance statements.
        /// The other test table is still analyzed and doesn't fail, the locked table's Error line says its statement timed out,
        /// and the run is recorded as successful, its completion line the warning that counts failed tables (another table the
        /// view lists may time out too).
        /// </summary>
        [Theory]
        [InlineData(PostgreSqlTimeout.StatementTimeout)]
        [InlineData(PostgreSqlTimeout.NpgsqlCommandTimeout)]
        public async Task PostgreSql_Level1_AStatementThatTimesOutOnOneTable_FailsItAlone_AndTheOtherTableIsMaintained(PostgreSqlTimeout timeout)
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);

            await PgExecuteAsync(connection, PgDropTimeoutTestSql);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateTimeoutTestSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, TimeoutLockedTable, TimeoutFreeTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, TimeoutLockedTable, TimeoutFreeTable);

                lockHolder = await OpenPostgreSqlAsync(connectionString);
                lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE public.""{TimeoutLockedTable}"" IN SHARE UPDATE EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var result = timeout == PostgreSqlTimeout.StatementTimeout
                    ? await RunLevel1Async("PostgreSQL", WithStatementTimeout(connectionString, TestTimeoutSeconds))
                    : await RunLevel1Async("PostgreSQL", connectionString, TestTimeoutSeconds);

                var freeLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, TimeoutFreeTable), lastAnalyze => lastAnalyze != null);
                Assert.True(freeLastAnalyze != null, $"{TimeoutFreeTable} was not analyzed: its last_analyze is still null. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(result, $"public.{TimeoutFreeTable}");
                AssertATimeoutErrorFor(result, $"analyze table public.{TimeoutLockedTable}", timeout == PostgreSqlTimeout.StatementTimeout ? "57014: canceling statement due to statement timeout" : "Timeout during reading attempt");
                Assert.DoesNotContain(result.Lines, line => line.Contains(LockTimeoutErrorText, StringComparison.Ordinal));
                var lockedLastAnalyze = await PgLastAnalyzeAsync(connection, TimeoutLockedTable);
                Assert.True(lockedLastAnalyze == null, $"{TimeoutLockedTable} was analyzed despite the lock held on it: its last_analyze is {lockedLastAnalyze:O}.");
            }
            finally
            {
                // Each step is taken whatever happened to the ones before it: rolling back on a lock holder whose connection
                // was lost throws.
                await CleanUpAsync(
                    () => lockTransaction != null ? lockTransaction.RollbackAsync(CancellationToken.None) : Task.CompletedTask,
                    () => lockTransaction != null ? lockTransaction.DisposeAsync().AsTask() : Task.CompletedTask,
                    () => lockHolder != null ? lockHolder.DisposeAsync().AsTask() : Task.CompletedTask,
                    () => PgExecuteAsync(connection, PgDropTimeoutTestSql, cancellationToken: CancellationToken.None));
            }
        }

        const string SlowTable = "Maint42636A_Slow";
        const string SlowPlainTable = "Maint42636B_Plain";

        const string SqlServerDropSlowTestSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42636SlowUpdateStatistics') DROP TRIGGER [trgMaint42636SlowUpdateStatistics] ON DATABASE;
DROP TABLE IF EXISTS [dbo].[Maint42636A_Slow];
DROP TABLE IF EXISTS [dbo].[Maint42636B_Plain];";

        // As for the trigger test's tables: the slow table gets more modifications, so that the view lists it first.
        const string SqlServerCreateSlowTestTablesSql = @"
CREATE TABLE [dbo].[Maint42636A_Slow] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [dbo].[Maint42636A_Slow] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42636A_Slow_Key] ON [dbo].[Maint42636A_Slow] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);
CREATE TABLE [dbo].[Maint42636B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [dbo].[Maint42636B_Plain] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42636B_Plain_Key] ON [dbo].[Maint42636B_Plain] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);";

        const string SqlServerModifySlowTestTablesSql = @"
INSERT INTO [dbo].[Maint42636A_Slow] (KeyValue) SELECT TOP (6000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
INSERT INTO [dbo].[Maint42636B_Plain] (KeyValue) SELECT TOP (3000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;";

        // A database DDL trigger that makes every UPDATE STATISTICS of the slow table alone wait a minute, far past the test's
        // command timeout, and every other statement it fires for go on at once. A wait in the trigger, rather than a lock on
        // the table, keeps the view's read of the table's statistics free.
        const string SqlServerCreateSlowTriggerSql = @"
CREATE TRIGGER [trgMaint42636SlowUpdateStatistics] ON DATABASE FOR UPDATE_STATISTICS AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @event xml = EVENTDATA();
    IF @event.value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'Maint42636A_Slow'
        OR @event.value('(/EVENT_INSTANCE/TargetObjectName)[1]', 'sysname') = N'Maint42636A_Slow'
    BEGIN
        WAITFOR DELAY '00:01:00';
    END
END";

        /// <summary>
        /// Level 1 on SQL Server, with a database DDL trigger that makes one test table's UPDATE STATISTICS wait a minute and
        /// the service's maintenance statements given a command timeout of <see cref="TestTimeoutSeconds"/> seconds: that
        /// statement fails with SqlClient's command timeout (-2), the other test table's statistics are still updated, the run
        /// is recorded as successful with the warning completion line, and an Error line names the slow table.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level1_AStatementThatTimesOutOnOneTable_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");

            await SqlServerExecuteAsync(connectionString, SqlServerDropSlowTestSql);
            try
            {
                await SqlServerExecuteAsync(connectionString, SqlServerCreateSlowTestTablesSql);
                await SqlServerExecuteAsync(connectionString, SqlServerModifySlowTestTablesSql);
                await SqlServerExecuteAsync(connectionString, SqlServerCreateSlowTriggerSql);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connectionString, SlowTable, SlowPlainTable);
                var plainLastUpdateBefore = await SqlServerLastStatisticsUpdateAsync(connectionString, SlowPlainTable);

                var result = await RunLevel1Async("SQLServer", connectionString, TestTimeoutSeconds);

                var plainLastUpdateAfter = await SqlServerLastStatisticsUpdateAsync(connectionString, SlowPlainTable);
                Assert.True(plainLastUpdateAfter > plainLastUpdateBefore, $"The statistics of {SlowPlainTable} were not updated: their last update went from {plainLastUpdateBefore:O} to {plainLastUpdateAfter:O}. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(result, $"dbo.{SlowPlainTable}");
                AssertATimeoutErrorFor(result, $"update statistics on table dbo.{SlowTable}", "Execution Timeout Expired.");
            }
            finally
            {
                await SqlServerExecuteAsync(connectionString, SqlServerDropSlowTestSql, cancellationToken: CancellationToken.None);
            }
        }
    }
}
