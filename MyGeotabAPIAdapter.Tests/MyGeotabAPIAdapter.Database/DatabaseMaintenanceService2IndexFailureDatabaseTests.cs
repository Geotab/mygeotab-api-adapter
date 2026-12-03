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
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="DatabaseMaintenanceService2"/>'s Level 2 maintenance against a real database, on each engine, with two
    /// test indexes that both need maintenance, one of which the database refuses to maintain: on SQL Server, a database DDL
    /// trigger that raises an error and rolls back an ALTER INDEX of that index, or the index's table on a read-only
    /// filegroup; on PostgreSQL, an expression index on a function that raises an error once a row is in a switch table, or
    /// a lock that another connection holds on the index's table under a database-wide lock_timeout. One such index used to
    /// fail the whole run, on every run, and every index after it went unmaintained. The run must now maintain the other
    /// index and be recorded as successful; where a statement was refused, its completion line must be the warning that
    /// counts one failed index operation, and an Error line must name the refused index and its table. The service's unit
    /// tests mock the statements; only a real database shows how each refusal arrives.
    /// <para>
    /// Every test here is a reproduction: it fails until the run goes on past a refused index. Each test creates its tables,
    /// named with Maint42366 (it first drops any that an earlier run left), makes both indexes need maintenance, checks
    /// that the view lists both as needing it before it refuses one and runs the service, so that a pass means the refused
    /// index would have been maintained, and drops everything it created at the end. SQL Server: rows with random keys
    /// inserted in small batches fragment each clustered index; maintained means its fragmentation fell. PostgreSQL: 90% of
    /// the rows deleted and the tables vacuumed leave the indexes bloated; maintained means the index's relfilenode changed.
    /// </para>
    /// <para>
    /// Opt-in: the scratch adapter database (a cumulative install or one upgraded to 5.3.0.0 or later) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names;
    /// without one, a test is skipped. The login must be able to create tables in the adapter's schema (public or dbo), and
    /// to change the database: on SQL Server to create a database DDL trigger, add and remove a filegroup and a file, and set
    /// the database to single-user while it makes the filegroup read-only and back (which ends every other connection to the
    /// database); on PostgreSQL to call pgstattuple, create a function and set the database's lock_timeout. The service
    /// maintains every index the view lists, not only the test's. Don't point it at a database an adapter is writing to. The
    /// tests run in <see cref="GcapDatabaseTestCollection"/>, alone, so that no other test logs through the service while a
    /// test reads its log lines.
    /// </para>
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class DatabaseMaintenanceService2IndexFailureDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;
        const string CompletionLinePrefix = "Level 2 database maintenance completed";
        const string OneFailureCompletionLineStart = "WARN|Level 2 database maintenance completed with 1 index operation(s) failed";
        const string OneTablePassedOverAfterALockTimeout = "; 1 table(s) passed over for the rest of this run after a lock timeout";

        /// <summary>
        /// What one Level 2 run did: its maintenance log, its log lines, and the exceptions it logged.
        /// </summary>
        sealed record Level2RunResult(DbDBMaintenanceLog2 MaintenanceLog, IReadOnlyList<string> Lines, string LoggedExceptions);

        /// <summary>
        /// The service, on the database the context connects to, with Level 2 enabled and due, no maintenance window, and the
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
        /// Runs Level 2 once on the database given.
        /// </summary>
        static async Task<Level2RunResult> RunLevel2Async(string provider, string connectionString)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var service = CreateService(UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString), exceptionHelper.Object);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var maintenanceLog = await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

            return new Level2RunResult(maintenanceLog, capture.Lines, LoggedExceptions(exceptionHelper));
        }

        static void AssertRunRecordedSuccessful(Level2RunResult result)
        {
            Assert.NotNull(result.MaintenanceLog);
            Assert.True(result.MaintenanceLog.Success, $"The Level 2 run was recorded as failed. Exceptions logged: {result.LoggedExceptions}");
        }

        /// <summary>
        /// Asserts that the run completed with one failed index operation: exactly one completion line, the warning that
        /// counts one failed operation, and an Error line naming the index and its table.
        /// </summary>
        static void AssertCompletedWithOneFailure(Level2RunResult result, string failedIndex, string failedTable)
        {
            var completionLines = result.Lines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal),
                $"Expected one completion line, starting '{OneFailureCompletionLineStart}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.Lines)}");
            Assert.True(result.Lines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(failedIndex, StringComparison.Ordinal) && line.Contains(failedTable, StringComparison.Ordinal)),
                $"Expected an Error line naming the index {failedIndex} and the table {failedTable}. Lines: {string.Join(" / ", result.Lines)}");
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

        static async Task<SqlConnection> OpenSqlServerAsync(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        /// <summary>
        /// Executes <paramref name="sql"/> on a connection of its own, so that no connection is held open across a change to
        /// single-user, which ends every other connection to the database.
        /// </summary>
        static async Task SqlServerExecuteAsync(string connectionString, string sql, object parameters = null, CancellationToken? cancellationToken = null)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken ?? TestContext.Current.CancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));
        }

        static async Task<T> SqlServerScalarAsync<T>(string connectionString, string sql, object parameters = null, CancellationToken? cancellationToken = null)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken ?? TestContext.Current.CancellationToken);
            return await connection.ExecuteScalarAsync<T>(new CommandDefinition(sql, parameters, commandTimeout: CommandTimeoutSeconds, cancellationToken: cancellationToken ?? TestContext.Current.CancellationToken));
        }

        static string SqlServerQuoteName(string name) => $"[{name.Replace("]", "]]")}]";

        /// <summary>
        /// Fragments the clustered index of each table given: keys in random order, inserted in 100 committed batches of 50,
        /// split pages throughout it (SQL Server sorts one INSERT's rows by the index key, so a single INSERT would fill pages
        /// in order).
        /// </summary>
        static async Task SqlServerFragmentAsync(string connectionString, params string[] tables)
        {
            foreach (var table in tables)
            {
                await SqlServerExecuteAsync(connectionString, $@"
DECLARE @batch int = 0;
WHILE @batch < 100
BEGIN
    INSERT INTO [dbo].[{table}] (KeyValue) SELECT TOP (50) CONVERT(nvarchar(100), NEWID()) FROM sys.all_columns;
    SET @batch += 1;
END;");
            }
        }

        /// <summary>
        /// The fragmentation of the leaf level of the table's clustered index, as the view reads it.
        /// </summary>
        static Task<double?> SqlServerFragmentationAsync(string connectionString, string table) =>
            SqlServerScalarAsync<double?>(connectionString,
                "SELECT MAX(ps.avg_fragmentation_in_percent) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@Name), NULL, NULL, 'LIMITED') ps WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = N'IN_ROW_DATA';",
                new { Name = $"[dbo].[{table}]" });

        sealed record SqlServerLevel2Row { public string TableName { get; set; } public string IndexName { get; set; } public long PartitionNumber { get; set; } public double FragmentationPct { get; set; } }

        /// <summary>
        /// Asserts that the view lists both indexes as fragmented over the reorganize threshold.
        /// </summary>
        static async Task AssertTheViewListsBothIndexesAsync(string connectionString, string firstTable, string firstIndex, string secondTable, string secondIndex)
        {
            await using var connection = await OpenSqlServerAsync(connectionString);
            var rows = (await connection.QueryAsync<SqlServerLevel2Row>(new CommandDefinition(
                "SELECT TableName, IndexName, PartitionNumber, FragmentationPct FROM [dbo].[vwStatsForLevel2DBMaintenance] WHERE TableName IN (@First, @Second);",
                new { First = firstTable, Second = secondTable }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList();
            const double reorganizeThresholdPct = 10;
            Assert.True(rows.Any(row => row.IndexName == firstIndex && row.FragmentationPct > reorganizeThresholdPct) && rows.Any(row => row.IndexName == secondIndex && row.FragmentationPct > reorganizeThresholdPct),
                $"vwStatsForLevel2DBMaintenance doesn't list both {firstIndex} and {secondIndex} as fragmented over the reorganize threshold of {reorganizeThresholdPct}%, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
        }

        const string TriggerRefusedTable = "Maint42366A_Refused";
        const string TriggerRefusedIndex = "IX_Maint42366A_Refused_Key";
        const string TriggerPlainTable = "Maint42366B_Plain";
        const string TriggerPlainIndex = "IX_Maint42366B_Plain_Key";

        const string SqlServerDropTriggerTestSql = @"
IF EXISTS (SELECT 1 FROM sys.triggers WHERE parent_class = 0 AND name = N'trgMaint42366RefuseAlterIndex') DROP TRIGGER [trgMaint42366RefuseAlterIndex] ON DATABASE;
DROP TABLE IF EXISTS [dbo].[Maint42366A_Refused];
DROP TABLE IF EXISTS [dbo].[Maint42366B_Plain];";

        // The refused table's name sorts first, so that the view lists its index before the other.
        const string SqlServerCreateTriggerTestTablesSql = @"
CREATE TABLE [dbo].[Maint42366A_Refused] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_Maint42366A_Refused_Key] ON [dbo].[Maint42366A_Refused] (KeyValue);
CREATE TABLE [dbo].[Maint42366B_Plain] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_Maint42366B_Plain_Key] ON [dbo].[Maint42366B_Plain] (KeyValue);";

        // A database DDL trigger that refuses every ALTER INDEX - a REBUILD or a REORGANIZE - of the refused index alone, with
        // an error of severity 16 (50000, then 3609 for the rollback). Its message names no object, so that a line naming the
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

        /// <summary>
        /// Level 2 on SQL Server, with a database DDL trigger refusing every ALTER INDEX of one test index: the other test
        /// index is still maintained, the run is recorded as successful with the warning completion line, and an Error line
        /// names the refused index and its table.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level2_AnIndexADdlTriggerRefuses_FailsAlone_AndTheOtherIndexIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");

            await SqlServerExecuteAsync(connectionString, SqlServerDropTriggerTestSql);
            try
            {
                await SqlServerExecuteAsync(connectionString, SqlServerCreateTriggerTestTablesSql);
                await SqlServerFragmentAsync(connectionString, TriggerRefusedTable, TriggerPlainTable);
                await SqlServerExecuteAsync(connectionString, SqlServerCreateTriggerSql);
                await AssertTheViewListsBothIndexesAsync(connectionString, TriggerRefusedTable, TriggerRefusedIndex, TriggerPlainTable, TriggerPlainIndex);
                var refusedFragmentationBefore = await SqlServerFragmentationAsync(connectionString, TriggerRefusedTable);
                var plainFragmentationBefore = await SqlServerFragmentationAsync(connectionString, TriggerPlainTable);

                var result = await RunLevel2Async("SQLServer", connectionString);

                var plainFragmentationAfter = await SqlServerFragmentationAsync(connectionString, TriggerPlainTable);
                Assert.True(plainFragmentationAfter < plainFragmentationBefore, $"{TriggerPlainIndex} was not rebuilt or reorganized: its fragmentation went from {plainFragmentationBefore}% to {plainFragmentationAfter}%. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, TriggerRefusedIndex, TriggerRefusedTable);
                var refusedFragmentationAfter = await SqlServerFragmentationAsync(connectionString, TriggerRefusedTable);
                Assert.True(refusedFragmentationAfter == refusedFragmentationBefore, $"{TriggerRefusedIndex} was maintained despite the trigger: its fragmentation went from {refusedFragmentationBefore}% to {refusedFragmentationAfter}%.");
            }
            finally
            {
                await SqlServerExecuteAsync(connectionString, SqlServerDropTriggerTestSql, cancellationToken: CancellationToken.None);
            }
        }

        const string ReadOnlyFilegroup = "FG_Maint42366";
        const string ReadOnlyFileLogicalName = "Maint42366ReadOnlyFile";
        const string ReadOnlyTable = "Maint42366A_ReadOnly";
        const string ReadOnlyIndex = "IX_Maint42366A_ReadOnly_Key";
        const string WritableTable = "Maint42366B_Writable";
        const string WritableIndex = "IX_Maint42366B_Writable_Key";

        const string SqlServerDropReadOnlyTestTablesSql = @"
DROP TABLE IF EXISTS [dbo].[Maint42366A_ReadOnly];
DROP TABLE IF EXISTS [dbo].[Maint42366B_Writable];";

        // The read-only table's name sorts first, so that the view lists its index before the other.
        const string SqlServerCreateReadOnlyTestTablesSql = @"
CREATE TABLE [dbo].[Maint42366A_ReadOnly] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL) ON [FG_Maint42366];
CREATE CLUSTERED INDEX [IX_Maint42366A_ReadOnly_Key] ON [dbo].[Maint42366A_ReadOnly] (KeyValue) ON [FG_Maint42366];
CREATE TABLE [dbo].[Maint42366B_Writable] (Id int IDENTITY(1, 1) NOT NULL, KeyValue nvarchar(100) NOT NULL);
CREATE CLUSTERED INDEX [IX_Maint42366B_Writable_Key] ON [dbo].[Maint42366B_Writable] (KeyValue);";

        static string MasterConnectionString(string connectionString) => new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;

        /// <summary>
        /// Makes the test filegroup read-only or read-write. That needs the database to itself, so it is set to single-user
        /// first, from master, which ends every other connection to it, and back to multi-user after, whatever happens. The
        /// connection pools are cleared after each change, since the connections they hold to the database were ended.
        /// </summary>
        static async Task SetReadOnlyFilegroupModeAsync(string connectionString, string database, string mode, CancellationToken cancellationToken)
        {
            var master = MasterConnectionString(connectionString);
            try
            {
                await SqlServerExecuteAsync(master, $"ALTER DATABASE {SqlServerQuoteName(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;", cancellationToken: cancellationToken);
                SqlConnection.ClearAllPools();
                await SqlServerExecuteAsync(master, $"ALTER DATABASE {SqlServerQuoteName(database)} MODIFY FILEGROUP [{ReadOnlyFilegroup}] {mode};", cancellationToken: cancellationToken);
            }
            finally
            {
                await SqlServerExecuteAsync(master, $"ALTER DATABASE {SqlServerQuoteName(database)} SET MULTI_USER;", cancellationToken: CancellationToken.None);
                SqlConnection.ClearAllPools();
            }
        }

        /// <summary>
        /// Removes what the read-only filegroup test creates, whatever state a run left it in, each step whatever happened to
        /// the ones before it: the filegroup set back to read-write first, then the tables dropped, and the file and the
        /// filegroup removed.
        /// </summary>
        static Task CleanUpReadOnlyFilegroupTestAsync(string connectionString, string database, CancellationToken cancellationToken) => CleanUpAsync(
            async () =>
            {
                if (await SqlServerScalarAsync<bool?>(connectionString, "SELECT is_read_only FROM sys.filegroups WHERE name = @Name;", new { Name = ReadOnlyFilegroup }, cancellationToken) == true)
                {
                    await SetReadOnlyFilegroupModeAsync(connectionString, database, "READ_WRITE", cancellationToken);
                }
            },
            () => SqlServerExecuteAsync(connectionString, SqlServerDropReadOnlyTestTablesSql, cancellationToken: cancellationToken),
            async () =>
            {
                if (await SqlServerScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM sys.database_files WHERE name = @Name;", new { Name = ReadOnlyFileLogicalName }, cancellationToken) > 0)
                {
                    await SqlServerExecuteAsync(connectionString, $"ALTER DATABASE {SqlServerQuoteName(database)} REMOVE FILE [{ReadOnlyFileLogicalName}];", cancellationToken: cancellationToken);
                }
            },
            async () =>
            {
                if (await SqlServerScalarAsync<int>(connectionString, "SELECT COUNT(*) FROM sys.filegroups WHERE name = @Name;", new { Name = ReadOnlyFilegroup }, cancellationToken) > 0)
                {
                    await SqlServerExecuteAsync(connectionString, $"ALTER DATABASE {SqlServerQuoteName(database)} REMOVE FILEGROUP [{ReadOnlyFilegroup}];", cancellationToken: cancellationToken);
                }
            });

        /// <summary>
        /// Level 2 on SQL Server, with one test index's table on a read-only filegroup, which refuses a REBUILD (1924) and a
        /// REORGANIZE (2554), each of severity 16: the other test index is still maintained, the run is recorded as successful
        /// with the warning completion line, and an Error line names the refused index and its table. The filegroup's file is
        /// put in the directory of the database's primary data file.
        /// </summary>
        [Fact]
        public async Task SqlServer_Level2_AnIndexOnAReadOnlyFilegroup_FailsAlone_AndTheOtherIndexIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            string database;
            string primaryDataFile;
            await using (var connection = await OpenSqlServerAsync(connectionString))
            {
                database = connection.Database;
                primaryDataFile = await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT physical_name FROM sys.database_files WHERE file_id = 1;", cancellationToken: TestContext.Current.CancellationToken));
            }
            var readOnlyFilePath = $"{primaryDataFile[..(primaryDataFile.LastIndexOfAny(['\\', '/']) + 1)]}{database}_Maint42366.ndf";

            await CleanUpReadOnlyFilegroupTestAsync(connectionString, database, TestContext.Current.CancellationToken);
            try
            {
                await SqlServerExecuteAsync(connectionString, $"ALTER DATABASE {SqlServerQuoteName(database)} ADD FILEGROUP [{ReadOnlyFilegroup}];");
                await SqlServerExecuteAsync(connectionString, $"ALTER DATABASE {SqlServerQuoteName(database)} ADD FILE (NAME = N'{ReadOnlyFileLogicalName}', FILENAME = N'{readOnlyFilePath.Replace("'", "''")}', SIZE = 8MB, FILEGROWTH = 8MB) TO FILEGROUP [{ReadOnlyFilegroup}];");
                await SqlServerExecuteAsync(connectionString, SqlServerCreateReadOnlyTestTablesSql);
                await SqlServerFragmentAsync(connectionString, ReadOnlyTable, WritableTable);
                await SetReadOnlyFilegroupModeAsync(connectionString, database, "READ_ONLY", TestContext.Current.CancellationToken);
                await AssertTheViewListsBothIndexesAsync(connectionString, ReadOnlyTable, ReadOnlyIndex, WritableTable, WritableIndex);
                var writableFragmentationBefore = await SqlServerFragmentationAsync(connectionString, WritableTable);

                var result = await RunLevel2Async("SQLServer", connectionString);

                var writableFragmentationAfter = await SqlServerFragmentationAsync(connectionString, WritableTable);
                Assert.True(writableFragmentationAfter < writableFragmentationBefore, $"{WritableIndex} was not rebuilt or reorganized: its fragmentation went from {writableFragmentationBefore}% to {writableFragmentationAfter}%. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, ReadOnlyIndex, ReadOnlyTable);
            }
            finally
            {
                await CleanUpReadOnlyFilegroupTestAsync(connectionString, database, CancellationToken.None);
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
        /// Fills the table with <paramref name="rows"/> rows keyed 1 to <paramref name="rows"/>, deletes 90% of them and
        /// vacuums the table, each committed: every index page keeps a tenth of its entries, so the table's indexes are
        /// bloated. VACUUM can't run in a transaction, nor in a command of more than one statement.
        /// </summary>
        static async Task PgBloatAsync(NpgsqlConnection connection, string table, int rows, bool withPayload)
        {
            var columns = withPayload ? @"(""Key"", ""Payload"") SELECT n, repeat('x', 40)" : @"(""Key"") SELECT n";
            await PgExecuteAsync(connection, $@"INSERT INTO public.""{table}"" {columns} FROM generate_series(1, @Rows) AS n;", new { Rows = rows });
            await PgExecuteAsync(connection, $@"DELETE FROM public.""{table}"" WHERE ""Key"" % 10 <> 0;");
            await PgExecuteAsync(connection, $@"VACUUM public.""{table}"";");
        }

        sealed record PgLevel2Row { public string IndexName { get; set; } public long IndexSize { get; set; } public double IndexBloatRatio { get; set; } public bool IndexBloatRatioMeasured { get; set; } }

        /// <summary>
        /// Asserts that the view lists both indexes as measured and bloated over the rebuild threshold.
        /// </summary>
        static async Task AssertTheViewListsBothIndexesAsync(NpgsqlConnection connection, string firstIndex, string secondIndex)
        {
            var rows = (await connection.QueryAsync<PgLevel2Row>(new CommandDefinition(
                @"SELECT ""IndexName"", ""IndexSize"", ""IndexBloatRatio"", ""IndexBloatRatioMeasured"" FROM public.""vwStatsForLevel2DBMaintenance"" WHERE ""IndexName"" IN (@First, @Second);",
                new { First = firstIndex, Second = secondIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken))).ToList();
            var reindexable = rows.Where(row => row.IndexBloatRatioMeasured && row.IndexBloatRatio > DatabaseMaintenanceService2.PG_ReindexThreshold_BloatRatio && row.IndexSize > DatabaseMaintenanceService2.PG_ReindexThreshold_IndexSizeBytes).ToList();
            Assert.True(reindexable.Count == 2,
                $"vwStatsForLevel2DBMaintenance doesn't list both {firstIndex} and {secondIndex} as measured and bloated over the rebuild threshold, so the test can't tell whether the run goes on past the refused one. It lists: {string.Join("; ", rows)}.");
        }

        static async Task<Dictionary<string, long>> PgIndexFileNodesAsync(NpgsqlConnection connection, string firstIndex, string secondIndex)
        {
            var rows = await connection.QueryAsync<(string IndexName, long FileNode)>(new CommandDefinition(
                @"SELECT c.relname, c.relfilenode::text::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relname IN (@First, @Second);",
                new { First = firstIndex, Second = secondIndex }, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));
            return rows.ToDictionary(row => row.IndexName, row => row.FileNode);
        }

        const string RaisingTable = "Maint42366A_Raising";
        const string RaisingIndex = "IX_Maint42366A_Raising_Expr";
        const string RaisingPlainTable = "Maint42366B_Plain";
        const string RaisingPlainIndex = "IX_Maint42366B_Plain_Key";

        const string PgDropRaisingTestSql = @"
DROP TABLE IF EXISTS public.""Maint42366A_Raising"";
DROP TABLE IF EXISTS public.""Maint42366B_Plain"";
DROP TABLE IF EXISTS public.""Maint42366Switch"";
DROP FUNCTION IF EXISTS public.""fnMaint42366Raise""(integer);";

        // An expression B-tree index on a function that raises an error once a row is in the switch table, so that a REINDEX
        // of it fails (P0001) while the switch is on. The error's message names no object, so that a line naming the index can
        // only come from the service. Autovacuum off, so that nothing but the test vacuums or analyzes the tables.
        const string PgCreateRaisingTestSql = @"
CREATE TABLE public.""Maint42366Switch"" (""On"" boolean NOT NULL);
CREATE FUNCTION public.""fnMaint42366Raise""(k integer) RETURNS integer LANGUAGE plpgsql IMMUTABLE AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM public.""Maint42366Switch"") THEN
        RAISE EXCEPTION 'maintenance refused by a test function';
    END IF;
    RETURN k;
END $$;
CREATE TABLE public.""Maint42366A_Raising"" (""Key"" integer NOT NULL) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366A_Raising_Expr"" ON public.""Maint42366A_Raising"" (public.""fnMaint42366Raise""(""Key""));
CREATE TABLE public.""Maint42366B_Plain"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366B_Plain_Key"" ON public.""Maint42366B_Plain"" (""Key"");";

        /// <summary>
        /// Level 2 on PostgreSQL, with an expression index whose function raises an error during its REINDEX: the other test
        /// index is still rebuilt, the run is recorded as successful with the warning completion line, and an Error line names
        /// the refused index and its table. Both tables are bloated, analyzed and listed by the view as measured candidates
        /// before the switch row goes in, since anything that evaluates the expression afterwards fails. The raising table has
        /// twice the rows, so that the view, which orders by index size, lists its index first.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level2_AnIndexWhoseExpressionRaises_FailsAlone_AndTheOtherIndexIsMaintained()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);

            await PgExecuteAsync(connection, PgDropRaisingTestSql);
            try
            {
                await PgExecuteAsync(connection, PgCreateRaisingTestSql);
                await PgBloatAsync(connection, RaisingTable, 40000, withPayload: false);
                await PgBloatAsync(connection, RaisingPlainTable, 20000, withPayload: true);
                await PgExecuteAsync(connection, $@"ANALYZE public.""{RaisingTable}"";");
                await PgExecuteAsync(connection, $@"ANALYZE public.""{RaisingPlainTable}"";");
                await AssertTheViewListsBothIndexesAsync(connection, RaisingIndex, RaisingPlainIndex);
                await PgExecuteAsync(connection, @"INSERT INTO public.""Maint42366Switch"" (""On"") VALUES (true);");
                var fileNodesBefore = await PgIndexFileNodesAsync(connection, RaisingIndex, RaisingPlainIndex);

                var result = await RunLevel2Async("PostgreSQL", connectionString);

                var fileNodesAfter = await PgIndexFileNodesAsync(connection, RaisingIndex, RaisingPlainIndex);
                Assert.True(fileNodesAfter[RaisingPlainIndex] != fileNodesBefore[RaisingPlainIndex], $"{RaisingPlainIndex} was not rebuilt: its relfilenode is still {fileNodesBefore[RaisingPlainIndex]}. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, RaisingIndex, RaisingTable);
                Assert.True(fileNodesAfter[RaisingIndex] == fileNodesBefore[RaisingIndex], $"{RaisingIndex} was rebuilt despite its raising expression: its relfilenode changed from {fileNodesBefore[RaisingIndex]} to {fileNodesAfter[RaisingIndex]}.");
            }
            finally
            {
                await PgExecuteAsync(connection, PgDropRaisingTestSql, cancellationToken: CancellationToken.None);
            }
        }

        const string LockedTable = "Maint42366A_Locked";
        const string LockedIndex = "IX_Maint42366A_Locked_Key";
        const string FreeTable = "Maint42366B_Free";
        const string FreeIndex = "IX_Maint42366B_Free_Key";

        const string PgDropLockTestSql = @"
DROP TABLE IF EXISTS public.""Maint42366A_Locked"";
DROP TABLE IF EXISTS public.""Maint42366B_Free"";";

        // Autovacuum off, so that nothing but the test vacuums or analyzes the tables. Never analyzed, so the view measures
        // their indexes.
        const string PgCreateLockTestSql = @"
CREATE TABLE public.""Maint42366A_Locked"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366A_Locked_Key"" ON public.""Maint42366A_Locked"" (""Key"");
CREATE TABLE public.""Maint42366B_Free"" (""Key"" integer NOT NULL, ""Payload"" text) WITH (autovacuum_enabled = false);
CREATE INDEX ""IX_Maint42366B_Free_Key"" ON public.""Maint42366B_Free"" (""Key"");";

        /// <summary>
        /// Level 2 on PostgreSQL, with the database's lock_timeout set to 2 seconds and another connection holding a lock on
        /// one test table that its index's REINDEX must wait for (ROW EXCLUSIVE, which conflicts with the SHARE lock a REINDEX
        /// takes): the REINDEX stops at the lock timeout (55P03), the other test index is still rebuilt, and the run is
        /// recorded as successful, its completion line counting the lock timeout as one failed index operation and saying
        /// that one table was passed over. The setting is applied to new sessions only, so the connection pools are cleared after it
        /// is set and after it is reset - at the start, in case an earlier run left it set, and first in the cleanup. The
        /// locked table has twice the rows, so that the view lists its index first.
        /// </summary>
        [Fact]
        public async Task PostgreSql_Level2_ALockTimeoutOnOneTable_PassesOverIt_AndTheOtherIndexIsMaintained()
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
                await PgBloatAsync(connection, LockedTable, 40000, withPayload: true);
                await PgBloatAsync(connection, FreeTable, 20000, withPayload: true);
                await AssertTheViewListsBothIndexesAsync(connection, LockedIndex, FreeIndex);
                var fileNodesBefore = await PgIndexFileNodesAsync(connection, LockedIndex, FreeIndex);

                await PgExecuteAsync(connection, $"ALTER DATABASE {PgQuoteIdentifier(database)} SET lock_timeout = '2s';");
                NpgsqlConnection.ClearAllPools();
                lockHolder = await OpenPostgreSqlAsync(connectionString);
                lockTransaction = await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await lockHolder.ExecuteAsync(new CommandDefinition($@"LOCK TABLE public.""{LockedTable}"" IN ROW EXCLUSIVE MODE;", transaction: lockTransaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: TestContext.Current.CancellationToken));

                var result = await RunLevel2Async("PostgreSQL", connectionString);

                var fileNodesAfter = await PgIndexFileNodesAsync(connection, LockedIndex, FreeIndex);
                Assert.True(fileNodesAfter[FreeIndex] != fileNodesBefore[FreeIndex], $"{FreeIndex} was not rebuilt: its relfilenode is still {fileNodesBefore[FreeIndex]}. Exceptions logged: {result.LoggedExceptions}");
                AssertRunRecordedSuccessful(result);
                AssertCompletedWithOneFailure(result, LockedIndex, LockedTable);
                Assert.True(result.Lines.Any(line => line.StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && line.Contains(OneTablePassedOverAfterALockTimeout, StringComparison.Ordinal)),
                    $"Expected the completion line to say '{OneTablePassedOverAfterALockTimeout}'. Lines: {string.Join(" / ", result.Lines)}");
                Assert.True(fileNodesAfter[LockedIndex] == fileNodesBefore[LockedIndex], $"{LockedIndex} was rebuilt despite the lock held on its table: its relfilenode changed from {fileNodesBefore[LockedIndex]} to {fileNodesAfter[LockedIndex]}.");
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
    }
}
