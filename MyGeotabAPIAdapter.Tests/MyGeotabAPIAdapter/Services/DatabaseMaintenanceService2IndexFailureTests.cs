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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Level 2 database maintenance meeting an index whose maintenance statement the database refuses. One such index - a
    /// paused resumable rebuild, a partition on a read-only filegroup, a missing permission, an error raised by an index
    /// expression - used to fail the whole run, on every run, so every index after it in the view's order went unmaintained
    /// until someone fixed it. A failure that belongs to the one statement is now logged with the index and its table, the
    /// run goes on to the next index, and the run is recorded as successful with a warning completion line that counts the
    /// failed operations. A lock timeout passes over the rest of its table for the run, and a second lock timeout in the
    /// same run ends it. A failure that isn't the one statement's - a lost connection, a statement timeout, a database-wide
    /// error, a cancellation, a non-database exception - still ends the run, recorded as failed, as it always has.
    /// <para>
    /// Each test's documentation says whether it is a reproduction, which fails until the run goes on past a failed index,
    /// or a guard, which passes before and after and pins what must not change.
    /// </para>
    /// <para>
    /// The service is given the real <see cref="StringHelper"/>, and its maintenance view repositories and statement
    /// repository are swapped for mocks: each view returns the rows a test gives, and the statement repository records each
    /// statement and throws, for the statements a test chooses, the exception it chooses, wrapped as
    /// <see cref="BaseRepository{T}"/> wraps what a command throws. The log lines are read through
    /// <see cref="LogLineCapture"/>; the class runs alone in <see cref="DatabaseMaintenanceService2ObjectNameTestCollection"/>,
    /// so that the completion line read is this run's.
    /// </para>
    /// </summary>
    [Collection(nameof(DatabaseMaintenanceService2ObjectNameTestCollection))]
    public class DatabaseMaintenanceService2IndexFailureTests
    {
        /// <summary>
        /// The Level 2 operations a refused statement can be: a SQL Server whole-index rebuild, partition rebuild or
        /// reorganize, and a PostgreSQL reindex refused with an error raised by the index (P0001) or for a missing
        /// permission (42501).
        /// </summary>
        public enum RefusedOperation
        {
            SqlServerWholeIndexRebuild,
            SqlServerPartitionRebuild,
            SqlServerPartitionReorganize,
            PostgreSqlReindexRaisedError,
            PostgreSqlReindexPermissionDenied
        }

        /// <summary>
        /// The failures that must still end a run: SqlClient's transport-level error (a lost connection), a PostgreSQL
        /// statement timeout (57014), Npgsql's own command timeout (an NpgsqlException whose inner exception is a
        /// TimeoutException), a PostgreSQL disk full (53100, a database-wide resource error), a cancellation as
        /// <see cref="BaseRepository{T}"/> wraps it, and a non-database exception, bare and wrapped, each on the engine named.
        /// A timeout fails only its table in Level 1, but still ends a Level 2 run.
        /// </summary>
        public enum RunEndingFailure
        {
            SqlServerTransportLevelError,
            PostgreSqlStatementTimeout,
            PostgreSqlNpgsqlCommandTimeout,
            PostgreSqlDiskFull,
            SqlServerCancellation,
            PostgreSqlCancellation,
            SqlServerNonDatabaseException,
            PostgreSqlNonDatabaseException,
            SqlServerNonDatabaseExceptionWrapped,
            PostgreSqlNonDatabaseExceptionWrapped
        }

        /// <summary>
        /// A provider's exception for a statement the database refused, as SqlClient's <c>SqlException</c> is one; this
        /// stands in for it, since a <c>SqlException</c> can't be constructed.
        /// </summary>
        sealed class TestDbException(string message) : DbException(message)
        {
        }

        const string FirstTable = "MaintFailFirst";
        const string SecondTable = "MaintFailSecond";
        const string ThirdTable = "MaintFailThird";
        const string FirstIndex = "IX_MaintFailFirst_Key";
        const string FirstTablesOtherIndex = "IX_MaintFailFirst_Other";
        const string SecondIndex = "IX_MaintFailSecond_Key";
        const string ThirdIndex = "IX_MaintFailThird_Key";
        const string CompletionLinePrefix = "Level 2 database maintenance completed";
        const string OneFailureCompletionLineStart = "WARN|Level 2 database maintenance completed with 1 index operation(s) failed";
        const string OneTablePassedOverAfterALockTimeout = "; 1 table(s) passed over for the rest of this run after a lock timeout";

        /// <summary>
        /// What one run did: its maintenance log, the statements it executed (each attempt), its log lines, and the
        /// exceptions it logged.
        /// </summary>
        sealed record RunResult(DbDBMaintenanceLog2 MaintenanceLog, IReadOnlyList<string> Statements, IReadOnlyList<string> LogLines, string LoggedExceptions);

        /// <summary>
        /// <paramref name="inner"/> as <see cref="BaseRepository{T}"/> rethrows what a command throws: a cancellation, and
        /// anything else, each wrapped in a <see cref="DatabaseConnectionException"/> with the message it gives.
        /// </summary>
        static Exception AsBaseRepositoryThrowsIt(Exception inner) => inner is OperationCanceledException
            ? new DatabaseConnectionException("Database operation did not complete within the allowed time of 30 seconds.", inner)
            : new DatabaseConnectionException("Exception encountered while attempting database operation.", inner);

        static Exception SqlServerRefusal() => AsBaseRepositoryThrowsIt(new TestDbException("The operation can't be performed because a resumable index operation is paused on this index."));

        static Exception PostgreSqlRaisedError() => AsBaseRepositoryThrowsIt(new PostgresException("maintenance refused by a test function", "ERROR", "ERROR", PostgresErrorCodes.RaiseException));

        static Exception PostgreSqlPermissionDenied() => AsBaseRepositoryThrowsIt(new PostgresException("must be owner of the index", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege));

        static Exception PostgreSqlLockTimeout() => AsBaseRepositoryThrowsIt(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable));

        static string SqlServerStatement(string tableName, string indexName, string ending) => $"ALTER INDEX [{indexName}] ON [dbo].[{tableName}]{ending}";

        static string PostgreSqlStatement(string indexName) => $"REINDEX INDEX \"public\".\"{indexName}\";";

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

        static Mock<IBaseRepository<T>> ViewRepository<T>(params T[] rows) where T : class
        {
            var repository = new Mock<IBaseRepository<T>>(MockBehavior.Strict);
            // A List: the service casts what the read returns to one, as a real read's result is.
            repository
                .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() => Task.FromResult<IEnumerable<T>>(new List<T>(rows)));
            return repository;
        }

        static void SetField(DatabaseMaintenanceService2 service, string fieldName, object value)
        {
            typeof(DatabaseMaintenanceService2).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, value);
        }

        static DbvwStatForLevel2DBMaintenance_PG PostgreSqlRow(string tableName, string indexName) =>
            new() { SchemaName = "public", TableName = tableName, IndexName = indexName, IndexSize = 1_000_000, IndexSizeText = "977 kB", IndexBloatRatio = 0.9, IndexBloatRatioMeasured = true };

        static DbvwStatForLevel2DBMaintenance_MSSQL SqlServerRow(string tableName, string indexName, double fragmentationPct, long partitionNumber, long totalPartitions, double pctHighFragPartitions) =>
            new()
            {
                SchemaName = "dbo",
                TableName = tableName,
                IndexName = indexName,
                PartitionNumber = partitionNumber,
                FragmentationPct = fragmentationPct,
                IndexSizeKB = 1000,
                TotalPartitions = totalPartitions,
                HighFragPartitions = (long)Math.Round(totalPartitions * pctHighFragPartitions / 100),
                PctHighFragPartitions = pctHighFragPartitions
            };

        /// <summary>
        /// A service on the engine given, with Level 2 enabled and due, no maintenance window, the real
        /// <see cref="StringHelper"/>, and its view and statement repositories swapped for mocks. Each view returns the rows
        /// given; every statement is added to <paramref name="statements"/>, and one named in <paramref name="failures"/>
        /// then fails with a new exception from its factory, on every attempt.
        /// </summary>
        static DatabaseMaintenanceService2 CreateService(bool postgreSql, Mock<IExceptionHelper> exceptionHelper, ConcurrentQueue<string> statements, IReadOnlyDictionary<string, Func<Exception>> failures,
            DbvwStatForLevel2DBMaintenance_PG[] postgreSqlRows, DbvwStatForLevel2DBMaintenance_MSSQL[] sqlServerRows)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel1DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level1DatabaseMaintenanceIntervalMinutes).Returns(60);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenance).Returns(true);
            configuration.Setup(adapterConfiguration => adapterConfiguration.Level2DatabaseMaintenanceIntervalMinutes).Returns(1440);
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableLevel2DatabaseMaintenanceWindow).Returns(false);
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(postgreSql ? DataAccessProviderType.PostgreSQL : DataAccessProviderType.SQLServer);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            var service = new DatabaseMaintenanceService2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), exceptionHelper.Object, Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), new StringHelper(), context.Object, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>())
            {
                WaitTimeoutForPausingOtherServices = TimeSpan.FromSeconds(10),
                PauseCheckInterval = TimeSpan.FromMilliseconds(10)
            };

            SetField(service, "dbvwStatForLevel1DBMaintenance_PGRepo", ViewRepository<DbvwStatForLevel1DBMaintenance_PG>().Object);
            SetField(service, "dbvwStatForLevel1DBMaintenance_MSSQLRepo", ViewRepository<DbvwStatForLevel1DBMaintenance_MSSQL>().Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_PGRepo", ViewRepository(postgreSqlRows ?? []).Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_MSSQLRepo", ViewRepository(sqlServerRows ?? []).Object);

            var statementRepository = new Mock<IBaseRepository<DbDBMaintenanceLog2>>(MockBehavior.Strict);
            statementRepository
                .Setup(repo => repo.ExecuteAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns((string sql, object[] _, CancellationTokenSource _, bool _, IDatabaseUnitOfWorkContext _) =>
                {
                    statements.Enqueue(sql);
                    return failures.TryGetValue(sql, out var failure) ? Task.FromException<bool>(failure()) : Task.FromResult(true);
                });
            SetField(service, "maintenanceStatementRepo", statementRepository.Object);
            return service;
        }

        static async Task<RunResult> RunAsync(IReadOnlyDictionary<string, Func<Exception>> failures, CancellationToken cancellationToken, DbvwStatForLevel2DBMaintenance_PG[] postgreSqlRows = null, DbvwStatForLevel2DBMaintenance_MSSQL[] sqlServerRows = null)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var statements = new ConcurrentQueue<string>();
            var service = CreateService(postgreSqlRows != null, exceptionHelper, statements, failures, postgreSqlRows, sqlServerRows);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var maintenanceLog = await service.ExecuteLevel2DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, cancellationToken);

            return new RunResult(maintenanceLog, statements.ToArray(), capture.Lines, LoggedExceptions(exceptionHelper));
        }

        static void AssertRunRecordedSuccessful(RunResult result)
        {
            Assert.NotNull(result.MaintenanceLog);
            Assert.True(result.MaintenanceLog.Success, $"The run was recorded as failed. Exceptions logged: {result.LoggedExceptions}");
        }

        static void AssertRunRecordedFailed(RunResult result)
        {
            Assert.NotNull(result.MaintenanceLog);
            Assert.False(result.MaintenanceLog.Success, $"The run was recorded as successful. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// Asserts that the run completed with one failed index operation: exactly one completion line, the warning that
        /// counts one failed operation, and an Error line naming the index and its table.
        /// </summary>
        static void AssertCompletedWithOneFailure(RunResult result, string failedIndex, string failedTable)
        {
            var completionLines = result.LogLines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal),
                $"Expected one completion line, starting '{OneFailureCompletionLineStart}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.LogLines)}");
            Assert.True(result.LogLines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(failedIndex, StringComparison.Ordinal) && line.Contains(failedTable, StringComparison.Ordinal)),
                $"Expected an Error line naming the index {failedIndex} and the table {failedTable}. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// Reproduction. A statement refused for one index - on each Level 2 path - fails only that index: the next index's
        /// statement is still executed, the run is recorded as successful, its one completion line is the warning that
        /// counts one failed index operation, and an Error line names the failed index and its table.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(RefusedOperation.SqlServerWholeIndexRebuild)]
        [InlineData(RefusedOperation.SqlServerPartitionRebuild)]
        [InlineData(RefusedOperation.SqlServerPartitionReorganize)]
        [InlineData(RefusedOperation.PostgreSqlReindexRaisedError)]
        [InlineData(RefusedOperation.PostgreSqlReindexPermissionDenied)]
        public async Task Level2_StatementRefusedForOneIndex_TheNextIndexIsStillMaintained_AndTheRunCompletesWithAWarning(RefusedOperation operation)
        {
            var postgreSql = operation is RefusedOperation.PostgreSqlReindexRaisedError or RefusedOperation.PostgreSqlReindexPermissionDenied;
            var refusedStatement = operation switch
            {
                RefusedOperation.SqlServerWholeIndexRebuild => SqlServerStatement(FirstTable, FirstIndex, " REBUILD;"),
                RefusedOperation.SqlServerPartitionRebuild => SqlServerStatement(FirstTable, FirstIndex, " REBUILD PARTITION = 2;"),
                RefusedOperation.SqlServerPartitionReorganize => SqlServerStatement(FirstTable, FirstIndex, " REORGANIZE PARTITION = 1;"),
                _ => PostgreSqlStatement(FirstIndex)
            };
            var nextStatement = postgreSql ? PostgreSqlStatement(SecondIndex) : SqlServerStatement(SecondTable, SecondIndex, " REBUILD;");
            var refusedSqlServerRow = operation switch
            {
                // More than half of the index's partitions highly fragmented: the whole index is rebuilt.
                RefusedOperation.SqlServerWholeIndexRebuild => SqlServerRow(FirstTable, FirstIndex, 50, 1, 1, 100),
                // A partition over the rebuild threshold, with no more than half of the partitions highly fragmented.
                RefusedOperation.SqlServerPartitionRebuild => SqlServerRow(FirstTable, FirstIndex, 50, 2, 2, 50),
                // A partition over the reorganize threshold and up to the rebuild threshold.
                RefusedOperation.SqlServerPartitionReorganize => SqlServerRow(FirstTable, FirstIndex, 20, 1, 2, 0),
                _ => null
            };
            Func<Exception> failure = operation switch
            {
                RefusedOperation.PostgreSqlReindexRaisedError => PostgreSqlRaisedError,
                RefusedOperation.PostgreSqlReindexPermissionDenied => PostgreSqlPermissionDenied,
                _ => SqlServerRefusal
            };
            var failures = new Dictionary<string, Func<Exception>> { [refusedStatement] = failure };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlRow(FirstTable, FirstIndex), PostgreSqlRow(SecondTable, SecondIndex)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [refusedSqlServerRow, SqlServerRow(SecondTable, SecondIndex, 50, 1, 1, 100)]);

            Assert.Equal([refusedStatement, nextStatement], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, FirstIndex, FirstTable);
        }

        /// <summary>
        /// Reproduction. A PostgreSQL lock timeout on one table's index passes over that table's other indexes for the rest
        /// of the run, with no statement for them, maintains another table's index, and the run is recorded as successful.
        /// The lock timeout's own statement counts as one failed index operation, and the completion line says that one
        /// table was passed over.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2PostgreSql_LockTimeoutOnOneTablesIndex_PassesOverThatTable_AndMaintainsAnotherTablesIndex()
        {
            var lockedStatement = PostgreSqlStatement(FirstIndex);

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [lockedStatement] = PostgreSqlLockTimeout }, TestContext.Current.CancellationToken,
                postgreSqlRows: [PostgreSqlRow(FirstTable, FirstIndex), PostgreSqlRow(FirstTable, FirstTablesOtherIndex), PostgreSqlRow(SecondTable, SecondIndex)]);

            Assert.Equal([lockedStatement, PostgreSqlStatement(SecondIndex)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, FirstIndex, FirstTable);
            Assert.Contains(result.LogLines, line => line.StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && line.Contains(OneTablePassedOverAfterALockTimeout, StringComparison.Ordinal));
        }

        /// <summary>
        /// Reproduction. A second PostgreSQL lock timeout in the same run, on another table, ends the run: both locked
        /// statements were attempted, no later index's statement is executed, the run is recorded as failed, and an Error
        /// line says that a second lock timeout ended it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2PostgreSql_SecondLockTimeoutInARun_EndsTheRun()
        {
            var firstLockedStatement = PostgreSqlStatement(FirstIndex);
            var secondLockedStatement = PostgreSqlStatement(SecondIndex);

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [firstLockedStatement] = PostgreSqlLockTimeout, [secondLockedStatement] = PostgreSqlLockTimeout }, TestContext.Current.CancellationToken,
                postgreSqlRows: [PostgreSqlRow(FirstTable, FirstIndex), PostgreSqlRow(SecondTable, SecondIndex), PostgreSqlRow(ThirdTable, ThirdIndex)]);

            Assert.Equal([firstLockedStatement, secondLockedStatement], result.Statements);
            AssertRunRecordedFailed(result);
            Assert.Contains(result.LogLines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(SecondIndex, StringComparison.Ordinal) && line.Contains("second lock timeout in this run, which ends the run", StringComparison.Ordinal));
            Assert.DoesNotContain(result.LogLines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal));
        }

        /// <summary>
        /// Guard. A lock timeout on the SQL Server path passes over the rest of its table for the run, with no statement for
        /// the table's other indexes, maintains another table's index, and the run is recorded as successful, its completion
        /// line counting one failed index operation and one table passed over. The failure thrown is PostgreSQL's 55P03: the
        /// classifier doesn't look at the engine, only at the error, and a SqlException numbered 1222 can't be constructed.
        /// The classifier's database test checks a real 1222.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_LockTimeoutOnOneTablesIndex_PassesOverThatTable_AndMaintainsAnotherTablesIndex()
        {
            var lockedStatement = SqlServerStatement(FirstTable, FirstIndex, " REBUILD;");

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [lockedStatement] = PostgreSqlLockTimeout }, TestContext.Current.CancellationToken, sqlServerRows:
            [
                SqlServerRow(FirstTable, FirstIndex, 50, 1, 1, 100),
                SqlServerRow(FirstTable, FirstTablesOtherIndex, 20, 1, 2, 0),
                SqlServerRow(SecondTable, SecondIndex, 50, 1, 1, 100)
            ]);

            Assert.Equal([lockedStatement, SqlServerStatement(SecondTable, SecondIndex, " REBUILD;")], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, FirstIndex, FirstTable);
            Assert.Contains(result.LogLines, line => line.StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && line.Contains(OneTablePassedOverAfterALockTimeout, StringComparison.Ordinal));
        }

        /// <summary>
        /// Guard. A second lock timeout in the same run, on another table, ends the run on the SQL Server path too: both locked
        /// statements were attempted, no later index's statement is executed, the run is recorded as failed, and an Error line
        /// says that a second lock timeout ended it. As above, PostgreSQL's 55P03 stands in for SQL Server's 1222.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_SecondLockTimeoutInARun_EndsTheRun()
        {
            var firstLockedStatement = SqlServerStatement(FirstTable, FirstIndex, " REBUILD;");
            var secondLockedStatement = SqlServerStatement(SecondTable, SecondIndex, " REBUILD;");

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [firstLockedStatement] = PostgreSqlLockTimeout, [secondLockedStatement] = PostgreSqlLockTimeout }, TestContext.Current.CancellationToken, sqlServerRows:
            [
                SqlServerRow(FirstTable, FirstIndex, 50, 1, 1, 100),
                SqlServerRow(SecondTable, SecondIndex, 50, 1, 1, 100),
                SqlServerRow(ThirdTable, ThirdIndex, 50, 1, 1, 100)
            ]);

            Assert.Equal([firstLockedStatement, secondLockedStatement], result.Statements);
            AssertRunRecordedFailed(result);
            Assert.Contains(result.LogLines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(SecondIndex, StringComparison.Ordinal) && line.Contains("second lock timeout in this run, which ends the run", StringComparison.Ordinal));
            Assert.DoesNotContain(result.LogLines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal));
        }

        /// <summary>
        /// Reproduction, with a guard. A failed whole rebuild of a SQL Server index with two partitions doesn't stop the run:
        /// the next index on the same table is still maintained (the reproduction). And the rebuild is attempted once - the
        /// view's row for the index's second partition doesn't repeat it (the guard).
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level2SqlServer_FailedWholeRebuildOfAnIndexWithTwoPartitions_IsAttemptedOnce_AndTheNextIndexIsStillMaintained()
        {
            var refusedStatement = SqlServerStatement(FirstTable, FirstIndex, " REBUILD;");

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [refusedStatement] = SqlServerRefusal }, TestContext.Current.CancellationToken, sqlServerRows:
            [
                SqlServerRow(FirstTable, FirstIndex, 50, 1, 2, 100),
                SqlServerRow(FirstTable, FirstIndex, 50, 2, 2, 100),
                SqlServerRow(FirstTable, FirstTablesOtherIndex, 20, 1, 2, 0)
            ]);

            Assert.Equal([refusedStatement, SqlServerStatement(FirstTable, FirstTablesOtherIndex, " REORGANIZE PARTITION = 1;")], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, FirstIndex, FirstTable);
        }

        /// <summary>
        /// Guard. A failure that isn't the one statement's still ends the run: no later index's statement is executed, and
        /// the run is recorded as failed. SqlClient's transport-level error is retried by the maintenance statements' retry
        /// policy before it ends the run, so its statement is attempted more than once; the rest are attempted once.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData(RunEndingFailure.SqlServerTransportLevelError)]
        [InlineData(RunEndingFailure.PostgreSqlStatementTimeout)]
        [InlineData(RunEndingFailure.PostgreSqlNpgsqlCommandTimeout)]
        [InlineData(RunEndingFailure.PostgreSqlDiskFull)]
        [InlineData(RunEndingFailure.SqlServerCancellation)]
        [InlineData(RunEndingFailure.PostgreSqlCancellation)]
        [InlineData(RunEndingFailure.SqlServerNonDatabaseException)]
        [InlineData(RunEndingFailure.PostgreSqlNonDatabaseException)]
        [InlineData(RunEndingFailure.SqlServerNonDatabaseExceptionWrapped)]
        [InlineData(RunEndingFailure.PostgreSqlNonDatabaseExceptionWrapped)]
        public async Task Level2_RunEndingFailure_StillEndsTheRun_AndIsRecordedAsFailed(RunEndingFailure runEndingFailure)
        {
            Func<Exception> failure = runEndingFailure switch
            {
                RunEndingFailure.SqlServerTransportLevelError => () => AsBaseRepositoryThrowsIt(new TestDbException("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - An existing connection was forcibly closed by the remote host.)")),
                RunEndingFailure.PostgreSqlStatementTimeout => () => AsBaseRepositoryThrowsIt(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled)),
                RunEndingFailure.PostgreSqlNpgsqlCommandTimeout => () => AsBaseRepositoryThrowsIt(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))),
                RunEndingFailure.PostgreSqlDiskFull => () => AsBaseRepositoryThrowsIt(new PostgresException("could not extend file: No space left on device", "ERROR", "ERROR", PostgresErrorCodes.DiskFull)),
                RunEndingFailure.SqlServerCancellation or RunEndingFailure.PostgreSqlCancellation => () => AsBaseRepositoryThrowsIt(new OperationCanceledException()),
                RunEndingFailure.SqlServerNonDatabaseException or RunEndingFailure.PostgreSqlNonDatabaseException => () => new Exception("A failure that is not the database's."),
                RunEndingFailure.SqlServerNonDatabaseExceptionWrapped or RunEndingFailure.PostgreSqlNonDatabaseExceptionWrapped => () => AsBaseRepositoryThrowsIt(new Exception("A failure that is not the database's.")),
                _ => throw new ArgumentOutOfRangeException(nameof(runEndingFailure))
            };
            var postgreSql = runEndingFailure.ToString().StartsWith("PostgreSql", StringComparison.Ordinal);
            var failingStatement = postgreSql ? PostgreSqlStatement(FirstIndex) : SqlServerStatement(FirstTable, FirstIndex, " REBUILD;");
            var failures = new Dictionary<string, Func<Exception>> { [failingStatement] = failure };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlRow(FirstTable, FirstIndex), PostgreSqlRow(SecondTable, SecondIndex)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable, FirstIndex, 50, 1, 1, 100), SqlServerRow(SecondTable, SecondIndex, 50, 1, 1, 100)]);

            Assert.NotEmpty(result.Statements);
            Assert.All(result.Statements, statement => Assert.Equal(failingStatement, statement));
            if (runEndingFailure != RunEndingFailure.SqlServerTransportLevelError)
            {
                Assert.Single(result.Statements);
            }
            AssertRunRecordedFailed(result);
        }
    }
}
