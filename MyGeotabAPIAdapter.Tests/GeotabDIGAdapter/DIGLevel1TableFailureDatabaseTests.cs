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
    /// Runs the Geotab DIG Adapter's <see cref="DigMaintenanceService"/> Level 1 maintenance against a real database, on each
    /// engine, with two test tables in the gda schema that both need maintenance, one of which the database refuses to
    /// maintain: on SQL Server, a database DDL trigger that raises an error and rolls back an UPDATE STATISTICS of that table;
    /// on PostgreSQL, an expression index on a function that raises an error once a row is in a switch table (ANALYZE
    /// evaluates an index's expressions), or a lock that another connection holds on the table under a database-wide
    /// lock_timeout. One such table used to fail the whole run, on every run: the tables after it were not maintained, and the
    /// run was recorded as failed. The run must now maintain the other table and be recorded as successful, an Error line
    /// must name the refused table, and the run's completion line must be the warning that counts one failed table, with a
    /// summary that counts only the tables maintained. The same goes for a table whose statement times out: on PostgreSQL,
    /// a statement_timeout set for the service's sessions, or Npgsql's own command timeout, while another connection holds a
    /// lock on the table; on SQL Server, SqlClient's command timeout while a database DDL trigger makes that table's UPDATE
    /// STATISTICS wait. The command timeout tests give the service's maintenance statements a timeout of seconds through
    /// its <see cref="DigMaintenanceService.MaintenanceStatementCommandTimeoutSeconds"/>: its own is an hour. The service's
    /// unit tests check the loop with a stand-in; only a real database shows how each refusal and timeout arrives.
    /// <para>
    /// Every test here is a reproduction: it fails until the run goes on past a refused or timed-out table. Level 1 is driven through the
    /// service's own Level 1 step, called directly (it is internal), with the service's real unit of work context and a
    /// maintenance log persister that records the rows the run would write instead of writing them; so Level 1 is due on
    /// every run (an interval of 0 minutes), and the run's outcome is the row it records. The Error line is looked for in what
    /// the service logs at Error, through its own logger or its exception helper.
    /// </para>
    /// <para>
    /// Each test creates its tables in gda, named with Maint42377 or Maint42636 (it first drops any that an earlier run left), makes both
    /// tables need Level 1 maintenance, checks that the view lists both as needing it, the refused one first, before it
    /// refuses one and runs Level 1, so that a pass means the run went on past the refused table, and drops everything it
    /// created at the end. SQL Server: rows inserted after the clustered index was built, with automatic statistics updates
    /// off for it, leave modifications since the last statistics update; the refused table gets more, so that the view, which
    /// numbers its rows by modifications, lists it first; maintained means the other table's statistics' last update moved.
    /// PostgreSQL: rows inserted into tables never analyzed, with autovacuum off, leave modifications since the last analyze,
    /// and a tenth of the refused table's rows deleted gives it dead tuples, so that the view, which orders by the ratio of
    /// dead tuples, lists it first - both tables are analyzed only; maintained means the other table's last_analyze was set.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to
    /// the connection string of a scratch database holding the current gda schema; without one, a test is skipped. The login
    /// must be able to create tables in gda and, on SQL Server, a database DDL trigger, and on PostgreSQL a function in gda,
    /// and be able to set the database's lock_timeout (the lock test resets it at its start and first thing in its cleanup).
    /// A test refuses a database the adapter has used. Level 1 maintains every gda table the view lists, not only the test's.
    /// Don't point them at a database an adapter is writing to. The tests run in the partition tests' collection, alone, so
    /// that no other test changes gda tables or logs through the service meanwhile.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGLevel1TableFailureDatabaseTests
    {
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
        /// What one Level 1 run did: the maintenance log rows it recorded, the service's log lines, and what it handed to its
        /// exception helper.
        /// </summary>
        sealed record Level1RunResult(IReadOnlyList<DbGdaDigMaintenanceLog> RecordedRuns, IReadOnlyList<string> Lines, IReadOnlyList<(string Level, string Prefix, string Message)> LoggedExceptions)
        {
            public string Describe() => $"Lines: {string.Join(" / ", Lines)}. Exceptions logged: {(LoggedExceptions.Count == 0 ? "none" : string.Join(" ", LoggedExceptions.Select(logged => $"[{logged.Level} {logged.Prefix}: {logged.Message}]")))}";
        }

        /// <summary>
        /// Runs the service's Level 1 step once, with Level 1 enabled and due (an interval of 0 minutes), on the database given;
        /// <paramref name="configure"/>, if given, sets the service up first.
        /// </summary>
        static async Task<Level1RunResult> RunLevel1Async(string provider, string connectionString, Action<DigMaintenanceService> configure = null)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel1DigMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level1DigMaintenanceIntervalMinutes).Returns(0);
            var exceptionHelper = new Mock<IExceptionHelper>();
            var persister = new Mock<IGenericEntityPersister<DbGdaDigMaintenanceLog>>();
            var service = new DigMaintenanceService(configuration.Object, Mock.Of<IAdapterStopTokens>(), Mock.Of<global::GeotabDIGAdapter.IAdapterEnvironment<DbGdaOServiceTracking>>(),
                null, new DIGAdapterDatabaseObjectNames(), exceptionHelper.Object, persister.Object, Mock.Of<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>(),
                new global::GeotabDIGAdapter.StateMachine<DbGdaMiddlewareVersionInfo>(configuration.Object, []), new StringHelper(), UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString));
            configure?.Invoke(service);
            using var capture = new LogLineCapture(typeof(DigMaintenanceService));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            await service.ExecuteLevel1DatabaseMaintenanceIfDueAsync(cancellationTokenSource);

            var recordedRuns = persister.Invocations
                .SelectMany(invocation => invocation.Arguments.OfType<IEnumerable<DbGdaDigMaintenanceLog>>())
                .SelectMany(rows => rows)
                .Where(row => row.MaintenanceTypeId == (short)DigMaintenanceType.Level1.Id)
                .ToList();
            var loggedExceptions = exceptionHelper.Invocations
                .Where(invocation => invocation.Method.Name == nameof(IExceptionHelper.LogException))
                .Select(invocation => (invocation.Arguments[1]?.ToString(), invocation.Arguments[2] as string, $"{(invocation.Arguments[0] as Exception)?.Message} (the database's message: {(invocation.Arguments[0] as Exception)?.GetBaseException().Message})"))
                .ToList();
            return new Level1RunResult(recordedRuns, capture.Lines, loggedExceptions);
        }

        /// <summary>
        /// Asserts that the run recorded one Level 1 row, a successful one.
        /// </summary>
        static void AssertRunRecordedSuccessful(Level1RunResult result)
        {
            var recorded = result.RecordedRuns;
            Assert.True(recorded.Count == 1 && recorded[0].Success == true, $"Expected one successful Level 1 row; the run recorded {recorded.Count}, successful: {string.Join(", ", recorded.Select(row => row.Success))}. {result.Describe()}");
        }

        /// <summary>
        /// Asserts that the service logged at Error, through its own logger or its exception helper's prefix, a line saying
        /// that Level 1 could not maintain <paramref name="failedQualifiedTable"/>, naming it with its schema.
        /// </summary>
        static void AssertAnErrorNames(Level1RunResult result, string failedQualifiedTable)
        {
            var named = result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(RefusedTableErrorText, StringComparison.Ordinal) && line.Contains(failedQualifiedTable, StringComparison.Ordinal))
                || result.LoggedExceptions.Any(logged => logged.Level == nameof(NLogLogLevelName.Error) && logged.Prefix != null && logged.Prefix.Contains(RefusedTableErrorText, StringComparison.Ordinal) && logged.Prefix.Contains(failedQualifiedTable, StringComparison.Ordinal));
            Assert.True(named, $"Expected an Error line saying '{RefusedTableErrorText}' and naming the table {failedQualifiedTable}. {result.Describe()}");
        }

        /// <summary>
        /// Asserts that the run's one completion line is the warning that counts one failed table and says the run is
        /// recorded as successful.
        /// </summary>
        static void AssertCompletedWithOneFailure(Level1RunResult result)
        {
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && completionLines[0].Contains(RecordedAsSuccessfulSentence, StringComparison.Ordinal),
                $"Expected one completion line, the warning starting '{OneFailureCompletionLineStart}' and saying '{RecordedAsSuccessfulSentence}'; found {completionLines.Count}. {result.Describe()}");
        }

        /// <summary>
        /// The start of the completion warning of a run in which tables failed, however many.
        /// </summary>
        const string FailuresCompletionLineStart = "WARN|Level 1 database maintenance completed with ";

        /// <summary>
        /// Asserts that the run completed with failed tables, however many - every Level 1 statement of a timeout test's run
        /// has its short timeout, so another table the view lists may time out too - and that the test's other table, which
        /// must be maintained, did not fail: the run's one completion line is the warning that counts failed tables and says the
        /// run is recorded as successful, and no Error line names <paramref name="otherQualifiedTable"/>.
        /// </summary>
        static void AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(Level1RunResult result, string otherQualifiedTable)
        {
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(FailuresCompletionLineStart, StringComparison.Ordinal) && completionLines[0].Contains(RecordedAsSuccessfulSentence, StringComparison.Ordinal),
                $"Expected one completion line, the warning starting '{FailuresCompletionLineStart}' and saying '{RecordedAsSuccessfulSentence}'; found {completionLines.Count}. {result.Describe()}");
            bool NamesTheOtherTable(string text) => text != null && text.Contains(RefusedTableErrorText, StringComparison.Ordinal)
                && (text.Contains($"{otherQualifiedTable}.", StringComparison.Ordinal) || text.Contains($"{otherQualifiedTable},", StringComparison.Ordinal));
            Assert.False(result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && NamesTheOtherTable(line)) || result.LoggedExceptions.Any(logged => NamesTheOtherTable(logged.Prefix)),
                $"The test's other table, {otherQualifiedTable}, failed too. {result.Describe()}");
        }

        /// <summary>
        /// Asserts that the completion warning's summary counts only the tables the run maintained: no Info line says that
        /// <paramref name="failedQualifiedTable"/> was maintained, the summary's counts of maintained tables are the numbers of
        /// the service's Info lines saying a table was maintained, which leave out at least the failed table, and its count of
        /// candidates is the number of tables the service's "Found" line says the view listed. The view lists every gda table
        /// that needs maintenance, which on a scratch database may include tables other than the test's, so the counts are
        /// taken from the run's own lines rather than fixed. The completion warning must start with
        /// <paramref name="completionLineStart"/>: by default the one that counts one failed table.
        /// </summary>
        static void AssertTheSummaryCountsOnlyTheMaintainedTables(Level1RunResult result, string provider, string failedQualifiedTable, string completionLineStart = OneFailureCompletionLineStart)
        {
            const string FoundLineStart = "INFO|Found ";
            var foundLines = result.Lines.Where(line => line.StartsWith(FoundLineStart, StringComparison.Ordinal) && line.Contains(" table(s) that may need Level 1 maintenance.", StringComparison.Ordinal)).ToList();
            Assert.True(foundLines.Count == 1, $"Expected one line saying how many tables the view listed; found {foundLines.Count}. {result.Describe()}");
            var candidates = int.Parse(foundLines[0][FoundLineStart.Length..foundLines[0].IndexOf(' ', FoundLineStart.Length)], System.Globalization.CultureInfo.InvariantCulture);
            string[] maintainedLineStarts = provider == "SQLServer"
                ? ["INFO|Updated statistics on table "]
                : ["INFO|Vacuumed and analyzed table ", "INFO|Analyzed table "];
            Assert.DoesNotContain(result.Lines, line => maintainedLineStarts.Any(start => line.StartsWith($"{start}{failedQualifiedTable} ", StringComparison.Ordinal)));
            var maintained = maintainedLineStarts.Select(start => result.Lines.Count(line => line.StartsWith(start, StringComparison.Ordinal))).ToArray();
            Assert.True(maintained.Sum() >= 1 && maintained.Sum() <= candidates - 1,
                $"Expected between 1 and {candidates - 1} tables maintained of {candidates} candidate(s), the failed one left out; the lines say {maintained.Sum()}. {result.Describe()}");
            var summary = provider == "SQLServer"
                ? $"Statistics updated on {maintained[0]} table(s), of {candidates} candidate(s)."
                : $"{maintained[0]} table(s) vacuumed and analyzed and {maintained[1]} analyzed, of {candidates} candidate(s).";
            Assert.True(result.Lines.Any(line => line.StartsWith(completionLineStart, StringComparison.Ordinal) && line.Contains($" {summary} ", StringComparison.Ordinal)),
                $"Expected the completion warning to summarize '{summary}'. {result.Describe()}");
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

        // ---- SQL Server ----

        const string RefusedTable = "Maint42377A_Refused";
        const string PlainTable = "Maint42377B_Plain";

        const string SqlServerDropSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42377RefuseUpdateStatistics') DROP TRIGGER [trgMaint42377RefuseUpdateStatistics] ON DATABASE;
DROP TABLE IF EXISTS [gda].[Maint42377A_Refused];
DROP TABLE IF EXISTS [gda].[Maint42377B_Plain];";

        // Each clustered index is built over 100 rows, so that its statistics exist with a last update, and with
        // STATISTICS_NORECOMPUTE, so that no automatic update resets the modifications the rows inserted after it leave.
        // The refused table gets 6,000 of them and the other 3,000: the view numbers its rows by modifications, most first.
        const string SqlServerCreateTablesSql = @"
CREATE TABLE [gda].[Maint42377A_Refused] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [gda].[Maint42377A_Refused] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42377A_Refused_Key] ON [gda].[Maint42377A_Refused] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);
CREATE TABLE [gda].[Maint42377B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [gda].[Maint42377B_Plain] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42377B_Plain_Key] ON [gda].[Maint42377B_Plain] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);";

        const string SqlServerModifyTablesSql = @"
INSERT INTO [gda].[Maint42377A_Refused] (KeyValue) SELECT TOP (6000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
INSERT INTO [gda].[Maint42377B_Plain] (KeyValue) SELECT TOP (3000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;";

        // A database DDL trigger that refuses every UPDATE STATISTICS of the refused table alone, with an error of severity
        // 16 (50000, then 3609 for the rollback). The table is looked for in both of the event's object elements, since the
        // element that names an UPDATE STATISTICS's table isn't the same for every event type. Its message names no object, so
        // that an Error naming the table can only come from the service.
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
        /// The latest update of any statistics object on the gda table, or <c>null</c> if none has been built.
        /// </summary>
        static Task<DateTime?> SqlServerLastStatisticsUpdateAsync(SqlConnection connection, string table) =>
            connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                "SELECT MAX(sp.last_updated) FROM sys.stats s CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp WHERE s.object_id = OBJECT_ID(@Name);",
                new { Name = $"[gda].[{table}]" }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        sealed record SqlServerLevel1Row { public long RowId { get; set; } public string TableName { get; set; } public long ModsSinceLastStatsUpdate { get; set; } public double PctModsSinceLastStatsUpdate { get; set; } }

        /// <summary>
        /// Level 1 on SQL Server, with a database DDL trigger refusing every UPDATE STATISTICS of one gda test table: the other
        /// test table's statistics are still updated, the run is recorded as successful with the warning completion line, and
        /// an Error line names the refused table.
        /// </summary>
        [Fact]
        public async Task SQLServer_Level1_ATableADdlTriggerRefuses_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;

            await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(SqlServerModifyTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateTriggerSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

                var rows = (await connection.QueryAsync<SqlServerLevel1Row>(new CommandDefinition(
                    "SELECT RowId, TableName, ModsSinceLastStatsUpdate, PctModsSinceLastStatsUpdate FROM [gda].[vwStatsForLevel1DigMaintenance] WHERE TableName IN (@Refused, @Plain) ORDER BY RowId;",
                    new { Refused = RefusedTable, Plain = PlainTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                bool OverThresholds(SqlServerLevel1Row row) => row.ModsSinceLastStatsUpdate > DigMaintenanceThresholds.MSSQL_UpdateStatisticsThreshold_ModsSinceLastStatsUpdateCount && row.PctModsSinceLastStatsUpdate > DigMaintenanceThresholds.MSSQL_UpdateStatisticsThreshold_PctModsSinceLastStatsUpdate;
                Assert.True(rows.Count == 2 && rows[0].TableName == RefusedTable && rows.All(OverThresholds),
                    $"vwStatsForLevel1DigMaintenance doesn't list both {RefusedTable} and {PlainTable} over the statistics update thresholds, {RefusedTable} first, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
                var plainLastUpdateBefore = await SqlServerLastStatisticsUpdateAsync(connection, PlainTable);

                var result = await RunLevel1Async("SQLServer", connectionString);

                var plainLastUpdateAfter = await SqlServerLastStatisticsUpdateAsync(connection, PlainTable);
                Assert.True(plainLastUpdateAfter > plainLastUpdateBefore, $"The statistics of {PlainTable} were not updated: their last update went from {plainLastUpdateBefore:O} to {plainLastUpdateAfter:O}. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, $"gda.{RefusedTable}");
                AssertCompletedWithOneFailure(result);
                AssertTheSummaryCountsOnlyTheMaintainedTables(result, "SQLServer", $"gda.{RefusedTable}");
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        // ---- PostgreSQL ----

        static Task PgExecuteAsync(NpgsqlConnection connection, string sql, object parameters = null, CancellationToken? cancellationToken = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));

        static string PgQuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

        /// <summary>
        /// Fills each gda table with 5,000 rows, and deletes a tenth of the first's, each committed. Neither has been
        /// analyzed, so each has more modifications since its last analyze than a tenth of its live tuples; the first has dead
        /// tuples of about 0.11 of its live tuples - under the vacuum thresholds, so that both are analyzed only - and the
        /// other none, so that the view, which orders by the ratio of dead tuples, lists the first first.
        /// </summary>
        static async Task PgMakeBothTablesNeedAnAnalyzeAsync(NpgsqlConnection connection, string firstTable, string otherTable)
        {
            foreach (var table in new[] { firstTable, otherTable })
            {
                await PgExecuteAsync(connection, $@"INSERT INTO gda.""{table}"" (""Key"") SELECT n FROM generate_series(1, 5000) AS n;");
            }
            await PgExecuteAsync(connection, $@"DELETE FROM gda.""{firstTable}"" WHERE ""Key"" % 10 = 0;");
        }

        sealed record PgLevel1Row { public long RowId { get; set; } public string TableName { get; set; } public long DeadTuples { get; set; } public double? PctDeadTuples { get; set; } public double? PctModsSinceLastAnalyze { get; set; } }

        /// <summary>
        /// Asserts that the view lists both tables as needing an analyze only (<see cref="DigMaintenancePolicy.DecideLevel1(DbGdavwStatForLevel1DigMaintenance_PG)"/>'s
        /// thresholds), the refused one first in the order the service reads it (by RowId). The cumulative statistics the view
        /// reads lag the statements that changed them, so the view is read until it does, for up to <see cref="StatisticsWait"/>.
        /// </summary>
        static async Task AssertTheViewListsBothTablesRefusedFirstAsync(NpgsqlConnection connection, string refusedTable, string otherTable)
        {
            static bool AnalyzeOnly(PgLevel1Row row) => row != null
                && (row.PctDeadTuples ?? 0) <= DigMaintenanceThresholds.PG_VacuumThreshold_DeadTupleRatio
                && row.DeadTuples <= DigMaintenanceThresholds.PG_VacuumThreshold_DeadTuplesCount
                && row.PctModsSinceLastAnalyze > DigMaintenanceThresholds.PG_AnalyzeThreshold_ModsSinceLastAnalyzeRatio;
            var rows = await PollAsync(
                async () => (await connection.QueryAsync<PgLevel1Row>(new CommandDefinition(
                    @"SELECT ""RowId"", ""TableName"", ""DeadTuples"", ""PctDeadTuples""::double precision AS ""PctDeadTuples"", ""PctModsSinceLastAnalyze""::double precision AS ""PctModsSinceLastAnalyze"" FROM gda.""vwStatsForLevel1DigMaintenance"" WHERE ""TableName"" IN (@Refused, @Other) ORDER BY ""RowId"";",
                    new { Refused = refusedTable, Other = otherTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList(),
                rows => rows.Count == 2 && rows[0].TableName == refusedTable && rows[0].PctDeadTuples > 0 && rows.All(AnalyzeOnly));
            Assert.True(rows.Count == 2 && rows[0].TableName == refusedTable && rows[0].PctDeadTuples > 0 && rows.All(AnalyzeOnly),
                $"vwStatsForLevel1DigMaintenance doesn't list both {refusedTable} and {otherTable} as needing an analyze only, {refusedTable} first, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
        }

        /// <summary>
        /// When the gda table was last analyzed, or <c>null</c> if it never was.
        /// </summary>
        static Task<DateTime?> PgLastAnalyzeAsync(NpgsqlConnection connection, string table) =>
            connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                @"SELECT last_analyze FROM pg_stat_user_tables WHERE schemaname = 'gda' AND relname = @Table;",
                new { Table = table }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

        const string RaisingTable = "Maint42377A_Raising";
        const string RaisingPlainTable = "Maint42377B_Plain";

        const string PgDropRaisingSql = @"
DROP TABLE IF EXISTS gda.""Maint42377A_Raising"";
DROP TABLE IF EXISTS gda.""Maint42377B_Plain"";
DROP TABLE IF EXISTS gda.""Maint42377Switch"";
DROP FUNCTION IF EXISTS gda.""fnMaint42377Raise""(integer);";

        // An expression index on a function that raises an error once a row is in the switch table, so that an ANALYZE of
        // its table, which evaluates the index's expression on the rows it samples, fails (P0001) while the switch is on. The
        // error's message names no object, so that an Error naming the table can only come from the service. Autovacuum off,
        // so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateRaisingSql = @"
CREATE TABLE gda.""Maint42377Switch"" (""On"" boolean NOT NULL);
CREATE FUNCTION gda.""fnMaint42377Raise""(k integer) RETURNS integer LANGUAGE plpgsql IMMUTABLE AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM gda.""Maint42377Switch"") THEN
        RAISE EXCEPTION 'maintenance refused by a test function';
    END IF;
    RETURN k;
END $$;
CREATE TABLE gda.""Maint42377A_Raising"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42377A_Raising_Expr"" ON gda.""Maint42377A_Raising"" (gda.""fnMaint42377Raise""(""Key""));
CREATE TABLE gda.""Maint42377B_Plain"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// Level 1 on PostgreSQL, with a gda expression index whose function raises an error during its table's ANALYZE: the
        /// other test table is still analyzed, the run is recorded as successful with the warning completion line, and an Error
        /// line names the refused table. The switch row goes in after the view has listed both tables.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_Level1_ATableWhoseIndexExpressionRaises_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");

            await PgExecuteAsync(connection, PgDropRaisingSql);
            try
            {
                await PgExecuteAsync(connection, PgCreateRaisingSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, RaisingTable, RaisingPlainTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, RaisingTable, RaisingPlainTable);
                await PgExecuteAsync(connection, @"INSERT INTO gda.""Maint42377Switch"" (""On"") VALUES (true);");

                var result = await RunLevel1Async("PostgreSQL", connectionString);

                var plainLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, RaisingPlainTable), lastAnalyze => lastAnalyze != null);
                Assert.True(plainLastAnalyze != null, $"{RaisingPlainTable} was not analyzed: its last_analyze is still null. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, $"gda.{RaisingTable}");
                AssertCompletedWithOneFailure(result);
                AssertTheSummaryCountsOnlyTheMaintainedTables(result, "PostgreSQL", $"gda.{RaisingTable}");
                var raisingLastAnalyze = await PgLastAnalyzeAsync(connection, RaisingTable);
                Assert.True(raisingLastAnalyze == null, $"{RaisingTable} was analyzed despite its raising index expression: its last_analyze is {raisingLastAnalyze:O}.");
            }
            finally
            {
                await PgExecuteAsync(connection, PgDropRaisingSql, cancellationToken: CancellationToken.None);
            }
        }

        const string LockedTable = "Maint42377A_Locked";
        const string FreeTable = "Maint42377B_Free";

        const string PgDropLockSql = @"
DROP TABLE IF EXISTS gda.""Maint42377A_Locked"";
DROP TABLE IF EXISTS gda.""Maint42377B_Free"";";

        // Autovacuum off, so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateLockSql = @"
CREATE TABLE gda.""Maint42377A_Locked"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE TABLE gda.""Maint42377B_Free"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// Level 1 on PostgreSQL, with the database's lock_timeout set to 2 seconds and another connection holding a lock on
        /// one gda test table that its ANALYZE must wait for (SHARE UPDATE EXCLUSIVE, the lock an ANALYZE takes, which
        /// conflicts with itself): the ANALYZE stops at the lock timeout (55P03), the other test table is still analyzed, and
        /// the run is recorded as successful, its completion line counting the locked table as one failed table. The setting
        /// is applied to new sessions only, so the connection pools are cleared after it is set and after it is reset - at the
        /// start, in case an earlier run left it set, and first in the cleanup.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_Level1_ALockTimeoutOnOneTable_FailsItAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var database = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT current_database();", cancellationToken: TestContext.Current.CancellationToken));

            await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout TO DEFAULT;");
            NpgsqlConnection.ClearAllPools();
            await PgExecuteAsync(connection, PgDropLockSql);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateLockSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, LockedTable, FreeTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, LockedTable, FreeTable);

                await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout = '2s';");
                NpgsqlConnection.ClearAllPools();
                lockHolder = await OpenPostgreSqlAsync(connectionString);
                lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE gda.""{LockedTable}"" IN SHARE UPDATE EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var result = await RunLevel1Async("PostgreSQL", connectionString);

                var freeLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, FreeTable), lastAnalyze => lastAnalyze != null);
                Assert.True(freeLastAnalyze != null, $"{FreeTable} was not analyzed: its last_analyze is still null. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, $"gda.{LockedTable}");
                AssertCompletedWithOneFailure(result);
                AssertTheSummaryCountsOnlyTheMaintainedTables(result, "PostgreSQL", $"gda.{LockedTable}");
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
                    () => PgExecuteAsync(connection, PgDropLockSql, cancellationToken: CancellationToken.None));
            }
        }

        // ---- Timeouts ----

        /// <summary>
        /// The timeout, in seconds, that a timeout test gives the statements it makes time out: long enough that the service's
        /// other statements, and its read of the view, finish within it, and short enough for a test.
        /// </summary>
        const int TestTimeoutSeconds = 12;

        /// <summary>
        /// The text of the line the service logs for a table that failed at a lock timeout, which a timeout test's table must
        /// not get: a lock_timeout left set on the database would fail the table for the wrong reason.
        /// </summary>
        const string LockTimeoutErrorText = "waited longer than the lock timeout";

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

        const string PgDropTimeoutSql = @"
DROP TABLE IF EXISTS gda.""Maint42636A_Locked"";
DROP TABLE IF EXISTS gda.""Maint42636B_Free"";";

        // Autovacuum off, so that nothing but the service vacuums or analyzes the tables.
        const string PgCreateTimeoutSql = @"
CREATE TABLE gda.""Maint42636A_Locked"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE TABLE gda.""Maint42636B_Free"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);";

        /// <summary>
        /// Runs Level 1 on PostgreSQL with another connection holding a lock on one gda test table that its ANALYZE must wait
        /// for (SHARE UPDATE EXCLUSIVE, the lock an ANALYZE takes, which conflicts with itself) and no lock_timeout, so that
        /// the ANALYZE waits until it times out, and asserts that it failed alone: the other test table is still analyzed, the
        /// run is recorded as successful, an Error line names the locked table, which did not fail at a lock timeout, and the
        /// completion line is the warning that counts failed tables (another table the view lists may time out too), the other
        /// test table not among them, its summary counting only the tables maintained.
        /// </summary>
        /// <param name="runLevel1Async">Runs Level 1 on the database whose connection string it is given.</param>
        /// <param name="providerMessageStart">How the provider's message that the Error line quotes for the timeout starts.</param>
        static async Task AssertATimeoutOnTheLockedTableFailsItAloneAsync(Func<string, Task<Level1RunResult>> runLevel1Async, string providerMessageStart)
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");

            await PgExecuteAsync(connection, PgDropTimeoutSql);
            NpgsqlConnection lockHolder = null;
            NpgsqlTransaction lockTransaction = null;
            try
            {
                await PgExecuteAsync(connection, PgCreateTimeoutSql);
                await PgMakeBothTablesNeedAnAnalyzeAsync(connection, TimeoutLockedTable, TimeoutFreeTable);
                await AssertTheViewListsBothTablesRefusedFirstAsync(connection, TimeoutLockedTable, TimeoutFreeTable);

                lockHolder = await OpenPostgreSqlAsync(connectionString);
                lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE gda.""{TimeoutLockedTable}"" IN SHARE UPDATE EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var result = await runLevel1Async(connectionString);

                var freeLastAnalyze = await PollAsync(() => PgLastAnalyzeAsync(connection, TimeoutFreeTable), lastAnalyze => lastAnalyze != null);
                Assert.True(freeLastAnalyze != null, $"{TimeoutFreeTable} was not analyzed: its last_analyze is still null. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, $"gda.{TimeoutLockedTable}");
                AssertATimeoutErrorFor(result, $"analyze table gda.{TimeoutLockedTable}", providerMessageStart);
                Assert.DoesNotContain(result.Lines, line => line.Contains(LockTimeoutErrorText, StringComparison.Ordinal));
                Assert.DoesNotContain(result.LoggedExceptions, logged => logged.Prefix != null && logged.Prefix.Contains(LockTimeoutErrorText, StringComparison.Ordinal));
                AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(result, $"gda.{TimeoutFreeTable}");
                AssertTheSummaryCountsOnlyTheMaintainedTables(result, "PostgreSQL", $"gda.{TimeoutLockedTable}", FailuresCompletionLineStart);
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
                    () => PgExecuteAsync(connection, PgDropTimeoutSql, cancellationToken: CancellationToken.None));
            }
        }

        /// <summary>
        /// Level 1 on PostgreSQL, with a statement_timeout of <see cref="TestTimeoutSeconds"/> seconds set for the service's
        /// sessions through the connection string's Options, and a lock held on one gda test table: its ANALYZE fails with a
        /// bare 57014 and fails alone (<see cref="AssertATimeoutOnTheLockedTableFailsItAloneAsync"/>).
        /// </summary>
        [Fact]
        public Task PostgreSQL_Level1_AStatementTimeoutOnOneTable_FailsItAlone_AndTheOtherTableIsMaintained() =>
            AssertATimeoutOnTheLockedTableFailsItAloneAsync(connectionString => RunLevel1Async("PostgreSQL", WithStatementTimeout(connectionString, TestTimeoutSeconds)), "57014: canceling statement due to statement timeout");

        /// <summary>
        /// Level 1 on PostgreSQL, with the service's maintenance statements given a command timeout of
        /// <see cref="TestTimeoutSeconds"/> seconds, and a lock held on one gda test table: its ANALYZE fails at Npgsql's own
        /// command timeout (an NpgsqlException whose inner exception is a TimeoutException, which reaches the service as that
        /// TimeoutException alone, inside the repository's wrapper) and fails alone
        /// (<see cref="AssertATimeoutOnTheLockedTableFailsItAloneAsync"/>).
        /// </summary>
        [Fact]
        public Task PostgreSQL_Level1_ACommandTimeoutOnOneTable_FailsItAlone_AndTheOtherTableIsMaintained() =>
            AssertATimeoutOnTheLockedTableFailsItAloneAsync(connectionString => RunLevel1Async("PostgreSQL", connectionString, service => service.MaintenanceStatementCommandTimeoutSeconds = TestTimeoutSeconds),
                "Timeout during reading attempt");

        const string SlowTable = "Maint42636A_Slow";
        const string SlowPlainTable = "Maint42636B_Plain";

        const string SqlServerDropSlowSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42636SlowUpdateStatistics') DROP TRIGGER [trgMaint42636SlowUpdateStatistics] ON DATABASE;
DROP TABLE IF EXISTS [gda].[Maint42636A_Slow];
DROP TABLE IF EXISTS [gda].[Maint42636B_Plain];";

        // As for the trigger test's tables: the slow table gets more modifications, so that the view lists it first.
        const string SqlServerCreateSlowTablesSql = @"
CREATE TABLE [gda].[Maint42636A_Slow] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [gda].[Maint42636A_Slow] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42636A_Slow_Key] ON [gda].[Maint42636A_Slow] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);
CREATE TABLE [gda].[Maint42636B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
INSERT INTO [gda].[Maint42636B_Plain] (KeyValue) SELECT TOP (100) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
CREATE CLUSTERED INDEX [IX_Maint42636B_Plain_Key] ON [gda].[Maint42636B_Plain] (KeyValue) WITH (STATISTICS_NORECOMPUTE = ON);";

        const string SqlServerModifySlowTablesSql = @"
INSERT INTO [gda].[Maint42636A_Slow] (KeyValue) SELECT TOP (6000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
INSERT INTO [gda].[Maint42636B_Plain] (KeyValue) SELECT TOP (3000) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns a CROSS JOIN sys.all_columns b;";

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
        /// Level 1 on SQL Server, with a database DDL trigger that makes one gda test table's UPDATE STATISTICS wait a minute
        /// and the service's maintenance statements given a command timeout of <see cref="TestTimeoutSeconds"/> seconds: that
        /// statement fails with SqlClient's command timeout (-2), the other test table's statistics are still updated, the run
        /// is recorded as successful, an Error line names the slow table and says its statement timed out, and the completion
        /// line is the warning that counts failed tables (another table the view lists may time out too), the other test table
        /// not among them, its summary counting only the tables maintained.
        /// </summary>
        [Fact]
        public async Task SQLServer_Level1_ACommandTimeoutOnOneTable_FailsAlone_AndTheOtherTableIsMaintained()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");
            var cancellationToken = TestContext.Current.CancellationToken;

            await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSlowSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateSlowTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(SqlServerModifySlowTablesSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition(SqlServerCreateSlowTriggerSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken));

                var rows = (await connection.QueryAsync<SqlServerLevel1Row>(new CommandDefinition(
                    "SELECT RowId, TableName, ModsSinceLastStatsUpdate, PctModsSinceLastStatsUpdate FROM [gda].[vwStatsForLevel1DigMaintenance] WHERE TableName IN (@Slow, @Plain) ORDER BY RowId;",
                    new { Slow = SlowTable, Plain = SlowPlainTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken))).ToList();
                bool OverThresholds(SqlServerLevel1Row row) => row.ModsSinceLastStatsUpdate > DigMaintenanceThresholds.MSSQL_UpdateStatisticsThreshold_ModsSinceLastStatsUpdateCount && row.PctModsSinceLastStatsUpdate > DigMaintenanceThresholds.MSSQL_UpdateStatisticsThreshold_PctModsSinceLastStatsUpdate;
                Assert.True(rows.Count == 2 && rows[0].TableName == SlowTable && rows.All(OverThresholds),
                    $"vwStatsForLevel1DigMaintenance doesn't list both {SlowTable} and {SlowPlainTable} over the statistics update thresholds, {SlowTable} first, so the test can't tell whether the run goes on past the slow one. It lists: {string.Join("; ", rows)}.");
                var plainLastUpdateBefore = await SqlServerLastStatisticsUpdateAsync(connection, SlowPlainTable);

                var result = await RunLevel1Async("SQLServer", connectionString, service => service.MaintenanceStatementCommandTimeoutSeconds = TestTimeoutSeconds);

                var plainLastUpdateAfter = await SqlServerLastStatisticsUpdateAsync(connection, SlowPlainTable);
                Assert.True(plainLastUpdateAfter > plainLastUpdateBefore, $"The statistics of {SlowPlainTable} were not updated: their last update went from {plainLastUpdateBefore:O} to {plainLastUpdateAfter:O}. {result.Describe()}");
                AssertRunRecordedSuccessful(result);
                AssertAnErrorNames(result, $"gda.{SlowTable}");
                AssertATimeoutErrorFor(result, $"update statistics on table gda.{SlowTable}", "Execution Timeout Expired.");
                AssertCompletedWithFailures_TheOtherTestTableNotAmongThem(result, $"gda.{SlowPlainTable}");
                AssertTheSummaryCountsOnlyTheMaintainedTables(result, "SQLServer", $"gda.{SlowTable}", FailuresCompletionLineStart);
            }
            finally
            {
                await connection.ExecuteAsync(new CommandDefinition(SqlServerDropSlowSql, commandTimeout: CommandTimeoutSeconds, cancellationToken: CancellationToken.None));
            }
        }

        /// <summary>
        /// Asserts that the service logged at Error, through its exception helper, that Level 1 could not perform
        /// <paramref name="operation"/> because the statement timed out, quoting a provider message that starts with
        /// <paramref name="providerMessageStart"/>, and that the run goes on.
        /// </summary>
        static void AssertATimeoutErrorFor(Level1RunResult result, string operation, string providerMessageStart)
        {
            var expectedStart = $"Level 1 database maintenance could not {operation}, because the statement timed out; it took ";
            Assert.True(result.LoggedExceptions.Any(logged => logged.Level == nameof(NLogLogLevelName.Error) && logged.Prefix != null && logged.Prefix.StartsWith(expectedStart, StringComparison.Ordinal)
                    && logged.Prefix.Contains($" in all, retries included. The database's message: {providerMessageStart}", StringComparison.Ordinal) && logged.Prefix.Contains("This table is counted as failed, and the run goes on to the next table.", StringComparison.Ordinal)),
                $"Expected an Error starting '{expectedStart}' and quoting a message starting '{providerMessageStart}'. {result.Describe()}");
        }
    }
}
