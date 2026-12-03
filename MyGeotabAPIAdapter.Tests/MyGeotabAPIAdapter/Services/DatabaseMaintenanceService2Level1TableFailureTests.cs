using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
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
    /// Level 1 database maintenance meeting a table whose maintenance statement the database refuses. One such table - a
    /// missing permission on SQL Server, an error raised by an index expression that ANALYZE evaluates, a trigger refusing
    /// UPDATE STATISTICS - used to fail the whole run, on every run, so every table after it in the view's order went unmaintained
    /// until someone fixed it. A failure that belongs to the one statement is now logged with the table, the run goes on to
    /// the next table, and the run is recorded as successful with a warning completion line that counts the failed tables.
    /// On PostgreSQL, a table needing a vacuum and an analyze is one unit: if its VACUUM is refused, its ANALYZE is not
    /// attempted, and the table counts once. A lock timeout fails its table the same way, and a second lock timeout in the
    /// same run ends it. A statement that times out - PostgreSQL's statement_timeout or transaction_timeout, Npgsql's or
    /// SqlClient's command timeout - fails its table the same way: it used to end the run, on every run, so a timeout set
    /// for the adapter's login shorter than one table's maintenance left every table after it unmaintained. Once the
    /// statements that timed out in a run have taken two hours between them, the timeout that brings them there ends the
    /// run; only a timed-out statement's own time counts, measured on the service's clock, which the tests replace with
    /// one that moves only when a statement runs. A failure that
    /// isn't the one statement's - a lost connection, a database-wide error, a cancellation, a non-database exception -
    /// still ends the run, recorded as failed, as it always has.
    /// <para>
    /// Each test's documentation says whether it is a reproduction, which fails until the run goes on past a failed table, or
    /// a guard, which passes before and after and pins what must not change.
    /// </para>
    /// <para>
    /// The service is given the real <see cref="StringHelper"/>, and its maintenance view repositories and statement
    /// repository are swapped for mocks: each Level 1 view returns the rows a test gives, and the statement repository
    /// records each statement and throws, for the statements a test chooses, the exception it chooses, wrapped as
    /// <see cref="BaseRepository{T}"/> wraps what a command throws. The log lines are read through
    /// <see cref="LogLineCapture"/>; the class runs alone in <see cref="DatabaseMaintenanceService2ObjectNameTestCollection"/>,
    /// so that the completion line read is this run's.
    /// </para>
    /// </summary>
    [Collection(nameof(DatabaseMaintenanceService2ObjectNameTestCollection))]
    public class DatabaseMaintenanceService2Level1TableFailureTests
    {
        /// <summary>
        /// The Level 1 statements a refusal can meet: a SQL Server UPDATE STATISTICS, and a PostgreSQL ANALYZE refused with an
        /// error raised by an index expression (P0001) or for a missing permission (42501). The 42501 stands for a function in
        /// an index expression that the table's owner may not execute: VACUUM and ANALYZE don't refuse a table the login may
        /// not maintain, but skip it with a server warning.
        /// </summary>
        public enum RefusedStatement
        {
            SqlServerUpdateStatistics,
            PostgreSqlAnalyzeRaisedError,
            PostgreSqlAnalyzePermissionDenied
        }

        /// <summary>
        /// The database engines whose Level 1 path a test runs.
        /// </summary>
        public enum Engine
        {
            SqlServer,
            PostgreSql
        }

        /// <summary>
        /// The timeouts a Level 1 statement can meet: PostgreSQL's statement_timeout or a cancel (57014, a bare
        /// PostgresException), PostgreSQL 17's transaction_timeout (25P04), Npgsql's own command timeout (an NpgsqlException
        /// whose inner exception is a TimeoutException; Npgsql drops the 57014 its cancel request brings), and SqlClient's
        /// command timeout, whose SqlException can't be constructed: a provider's exception with its English message stands
        /// in for it, as in the classifier's unit tests. Npgsql's command timeout arrives here as Npgsql throws it; through
        /// the service's real statement repository it arrives without its NpgsqlException, which the database tests and the
        /// classifier's tests cover.
        /// </summary>
        public enum TimedOutStatement
        {
            PostgreSqlStatementTimeout,
            PostgreSqlTransactionTimeout,
            PostgreSqlNpgsqlCommandTimeout,
            SqlServerCommandTimeout
        }

        /// <summary>
        /// The failures that must still end a run: SqlClient's transport-level error (a lost connection), a PostgreSQL
        /// disk full (53100, a database-wide resource error), the server ending the session (57P01) and Npgsql's lost
        /// connection (an inner IOException), a cancellation as <see cref="BaseRepository{T}"/> wraps it, and a non-database
        /// exception, bare and wrapped, each on the engine named.
        /// </summary>
        public enum RunEndingFailure
        {
            SqlServerTransportLevelError,
            PostgreSqlDiskFull,
            PostgreSqlAdminShutdown,
            PostgreSqlLostConnection,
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

        /// <summary>
        /// A clock whose timestamps move only when a test moves them, so that a statement can take an hour in no time.
        /// </summary>
        sealed class SteppedTimeProvider : TimeProvider
        {
            long timestamp;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => timestamp;

            public void Advance(TimeSpan time) => timestamp += time.Ticks;
        }

        const string FirstTable = "MaintFailFirst";
        const string SecondTable = "MaintFailSecond";
        const string ThirdTable = "MaintFailThird";
        const string CompletionLinePrefix = "Level 1 database maintenance completed";
        const string SuccessfulCompletionLineStart = "INFO|Level 1 database maintenance completed successfully";
        const string OneFailureCompletionLineStart = "WARN|Level 1 database maintenance completed with 1 table(s) failed; see the errors above.";
        const string RecordedAsSuccessfulSentence = "The run is recorded as successful, and the failed tables will be attempted again in the next run.";
        const string RefusedTableErrorText = "Level 1 database maintenance could not";
        const string SecondLockTimeoutErrorText = "second lock timeout in this run, which ends the run";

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

        static Exception SqlServerRefusal() => AsBaseRepositoryThrowsIt(new TestDbException("Maintenance refused by a test trigger. The transaction ended in the trigger. The batch has been aborted."));

        static Exception PostgreSqlRaisedError() => AsBaseRepositoryThrowsIt(new PostgresException("maintenance refused by a test function", "ERROR", "ERROR", PostgresErrorCodes.RaiseException));

        static Exception PostgreSqlPermissionDenied() => AsBaseRepositoryThrowsIt(new PostgresException("permission denied for function fnIndexExpression", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege));

        static Exception PostgreSqlLockTimeout() => AsBaseRepositoryThrowsIt(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable));

        static Exception PostgreSqlStatementTimeout() => AsBaseRepositoryThrowsIt(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled));

        /// <summary>
        /// A new exception for the timeout given, wrapped as <see cref="BaseRepository{T}"/> wraps what a command throws.
        /// </summary>
        static Exception TimeoutFailure(TimedOutStatement timedOut) => timedOut switch
        {
            TimedOutStatement.PostgreSqlStatementTimeout => PostgreSqlStatementTimeout(),
            TimedOutStatement.PostgreSqlTransactionTimeout => AsBaseRepositoryThrowsIt(new PostgresException("terminating connection due to transaction timeout", "FATAL", "FATAL", "25P04")),
            TimedOutStatement.PostgreSqlNpgsqlCommandTimeout => AsBaseRepositoryThrowsIt(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))),
            TimedOutStatement.SqlServerCommandTimeout => AsBaseRepositoryThrowsIt(new TestDbException("Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding.")),
            _ => throw new ArgumentOutOfRangeException(nameof(timedOut))
        };

        static string UpdateStatisticsStatement(string tableName) => $"UPDATE STATISTICS [dbo].[{tableName}];";

        static string AnalyzeStatement(string tableName) => $"ANALYZE \"public\".\"{tableName}\";";

        static string VacuumStatement(string tableName) => $"VACUUM \"public\".\"{tableName}\";";

        /// <summary>
        /// The table as the service names it in its log lines: schema and table, on the engine given.
        /// </summary>
        static string QualifiedTable(bool postgreSql, string tableName) => $"{(postgreSql ? "public" : "dbo")}.{tableName}";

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

        /// <summary>
        /// A SQL Server row whose modifications since the last statistics update are 50% of its rows, over the 10% threshold:
        /// its statistics are updated.
        /// </summary>
        static DbvwStatForLevel1DBMaintenance_MSSQL SqlServerRow(string tableName) =>
            new() { SchemaName = "dbo", TableName = tableName, RecordCount = 10_000, ModsSinceLastStatsUpdate = 5_000, PctModsSinceLastStatsUpdate = 50, LastStatsUpdate = DateTime.UtcNow.AddDays(-1) };

        /// <summary>
        /// A PostgreSQL row with no dead tuples and modifications since the last analyze of half its live tuples, over the
        /// 0.1 ratio: it is analyzed only.
        /// </summary>
        static DbvwStatForLevel1DBMaintenance_PG PostgreSqlAnalyzeRow(string tableName) =>
            new() { SchemaName = "public", TableName = tableName, LiveTuples = 10_000, DeadTuples = 0, PctDeadTuples = 0, ModsSinceLastAnalyze = 5_000, PctModsSinceLastAnalyze = 0.5 };

        /// <summary>
        /// A PostgreSQL row whose dead tuples are half its live tuples, over the 0.2 ratio: it is vacuumed, then analyzed.
        /// </summary>
        static DbvwStatForLevel1DBMaintenance_PG PostgreSqlVacuumRow(string tableName) =>
            new() { SchemaName = "public", TableName = tableName, LiveTuples = 10_000, DeadTuples = 5_000, PctDeadTuples = 0.5, ModsSinceLastAnalyze = 5_000, PctModsSinceLastAnalyze = 0.5 };

        /// <summary>
        /// A service on the engine given, with Level 1 enabled and due (it has never run), the real <see cref="StringHelper"/>,
        /// and its view and statement repositories swapped for mocks. Each Level 1 view returns the rows given, and the Level 2
        /// views none; every statement is added to <paramref name="statements"/>, takes the time <paramref name="statementTimes"/>
        /// gives it (none if not listed) on the service's Level 1 clock, which moves only then, and one named in
        /// <paramref name="failures"/> then fails with a new exception from its factory, on every attempt.
        /// </summary>
        static DatabaseMaintenanceService2 CreateService(bool postgreSql, Mock<IExceptionHelper> exceptionHelper, ConcurrentQueue<string> statements, IReadOnlyDictionary<string, Func<Exception>> failures,
            DbvwStatForLevel1DBMaintenance_PG[] postgreSqlRows, DbvwStatForLevel1DBMaintenance_MSSQL[] sqlServerRows, IReadOnlyDictionary<string, TimeSpan> statementTimes = null)
        {
            var clock = new SteppedTimeProvider();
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
                PauseCheckInterval = TimeSpan.FromMilliseconds(10),
                Level1TimeProvider = clock
            };

            SetField(service, "dbvwStatForLevel1DBMaintenance_PGRepo", ViewRepository(postgreSqlRows ?? []).Object);
            SetField(service, "dbvwStatForLevel1DBMaintenance_MSSQLRepo", ViewRepository(sqlServerRows ?? []).Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_PGRepo", ViewRepository<DbvwStatForLevel2DBMaintenance_PG>().Object);
            SetField(service, "dbvwStatForLevel2DBMaintenance_MSSQLRepo", ViewRepository<DbvwStatForLevel2DBMaintenance_MSSQL>().Object);

            var statementRepository = new Mock<IBaseRepository<DbDBMaintenanceLog2>>(MockBehavior.Strict);
            statementRepository
                .Setup(repo => repo.ExecuteAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns((string sql, object[] _, CancellationTokenSource _, bool _, IDatabaseUnitOfWorkContext _) =>
                {
                    statements.Enqueue(sql);
                    if (statementTimes != null && statementTimes.TryGetValue(sql, out var statementTime))
                    {
                        clock.Advance(statementTime);
                    }
                    return failures.TryGetValue(sql, out var failure) ? Task.FromException<bool>(failure()) : Task.FromResult(true);
                });
            SetField(service, "maintenanceStatementRepo", statementRepository.Object);
            return service;
        }

        static async Task<RunResult> RunAsync(IReadOnlyDictionary<string, Func<Exception>> failures, CancellationToken cancellationToken, DbvwStatForLevel1DBMaintenance_PG[] postgreSqlRows = null, DbvwStatForLevel1DBMaintenance_MSSQL[] sqlServerRows = null,
            IReadOnlyDictionary<string, TimeSpan> statementTimes = null)
        {
            var exceptionHelper = new Mock<IExceptionHelper>();
            var statements = new ConcurrentQueue<string>();
            var service = CreateService(postgreSqlRows != null, exceptionHelper, statements, failures, postgreSqlRows, sqlServerRows, statementTimes);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var maintenanceLog = await service.ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, cancellationToken);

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
        /// Asserts that the run completed with one failed table: exactly one completion line, the warning that counts one
        /// failed table and says the run is recorded as successful, and an Error line saying that Level 1 could not maintain
        /// the table, naming it with its schema.
        /// </summary>
        static void AssertCompletedWithOneFailure(RunResult result, string failedQualifiedTable)
        {
            var completionLines = result.LogLines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(OneFailureCompletionLineStart, StringComparison.Ordinal) && completionLines[0].Contains(RecordedAsSuccessfulSentence, StringComparison.Ordinal),
                $"Expected one completion line, starting '{OneFailureCompletionLineStart}' and saying '{RecordedAsSuccessfulSentence}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.LogLines)}");
            Assert.True(result.LogLines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(RefusedTableErrorText, StringComparison.Ordinal) && line.Contains(failedQualifiedTable, StringComparison.Ordinal)),
                $"Expected an Error line saying '{RefusedTableErrorText}' and naming the table {failedQualifiedTable}. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// Reproduction. A statement refused for one table - a SQL Server UPDATE STATISTICS, or a PostgreSQL ANALYZE refused
        /// with an error raised by an index expression or for a missing permission on its function - fails only that table: the next table's
        /// statement is still executed, the run is recorded as successful, its one completion line is the warning that counts
        /// one failed table, and an Error line names the failed table.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(RefusedStatement.SqlServerUpdateStatistics)]
        [InlineData(RefusedStatement.PostgreSqlAnalyzeRaisedError)]
        [InlineData(RefusedStatement.PostgreSqlAnalyzePermissionDenied)]
        public async Task Level1_StatementRefusedForOneTable_TheNextTableIsStillMaintained_AndTheRunCompletesWithAWarning(RefusedStatement refused)
        {
            var postgreSql = refused != RefusedStatement.SqlServerUpdateStatistics;
            var refusedStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var nextStatement = postgreSql ? AnalyzeStatement(SecondTable) : UpdateStatisticsStatement(SecondTable);
            Func<Exception> failure = refused switch
            {
                RefusedStatement.PostgreSqlAnalyzeRaisedError => PostgreSqlRaisedError,
                RefusedStatement.PostgreSqlAnalyzePermissionDenied => PostgreSqlPermissionDenied,
                _ => SqlServerRefusal
            };
            var failures = new Dictionary<string, Func<Exception>> { [refusedStatement] = failure };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);

            Assert.Equal([refusedStatement, nextStatement], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(postgreSql, FirstTable));
        }

        /// <summary>
        /// Reproduction. On PostgreSQL, a table needing a vacuum and an analyze is one unit: when its VACUUM is refused, its
        /// ANALYZE is not attempted, the next table is still analyzed, and the run is recorded as successful, its completion
        /// line counting the table once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_VacuumRefusedForATableNeedingVacuumAndAnalyze_ItsAnalyzeIsNotAttempted_AndTheNextTableIsStillMaintained()
        {
            var refusedStatement = VacuumStatement(FirstTable);

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [refusedStatement] = PostgreSqlRaisedError }, TestContext.Current.CancellationToken,
                postgreSqlRows: [PostgreSqlVacuumRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)]);

            Assert.Equal([refusedStatement, AnalyzeStatement(SecondTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(true, FirstTable));
        }

        /// <summary>
        /// Reproduction. On PostgreSQL, when a table needing a vacuum and an analyze is vacuumed but its ANALYZE is refused,
        /// the unit fails once: the next table is still analyzed, the run is recorded as successful, its completion line counts
        /// one failed table, and the Error line names the operation as the vacuum and analyze of that table.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_AnalyzeRefusedAfterTheVacuumSucceeded_TheTableCountsOnce_AndTheNextTableIsStillMaintained()
        {
            var refusedStatement = AnalyzeStatement(FirstTable);

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [refusedStatement] = PostgreSqlRaisedError }, TestContext.Current.CancellationToken,
                postgreSqlRows: [PostgreSqlVacuumRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)]);

            Assert.Equal([VacuumStatement(FirstTable), refusedStatement, AnalyzeStatement(SecondTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(true, FirstTable));
            var operation = $"{RefusedTableErrorText} vacuum and analyze table {QualifiedTable(true, FirstTable)}.";
            Assert.True(result.LogLines.Count(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(operation, StringComparison.Ordinal)) == 1,
                $"Expected one Error line saying '{operation}'. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// Reproduction. The first lock timeout in a run fails only its table: the next table's statement is still executed,
        /// and the run is recorded as successful, its completion line counting the locked table as one failed table. On SQL
        /// Server the failure thrown is PostgreSQL's 55P03: the classifier doesn't look at the engine, only at the error, and
        /// a SqlException numbered 1222 can't be constructed. The classifier's database test checks a real 1222.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_FirstLockTimeoutInARun_FailsOnlyItsTable_AndTheNextTableIsStillMaintained(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            var lockedStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var nextStatement = postgreSql ? AnalyzeStatement(SecondTable) : UpdateStatisticsStatement(SecondTable);
            var failures = new Dictionary<string, Func<Exception>> { [lockedStatement] = PostgreSqlLockTimeout };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);

            Assert.Equal([lockedStatement, nextStatement], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(postgreSql, FirstTable));
        }

        /// <summary>
        /// Reproduction. A second lock timeout in the same run, on another table, ends the run: both locked statements were
        /// attempted, no later table's statement is executed, the run is recorded as failed, an Error line naming the second
        /// table says that a second lock timeout ended it, and there is no completion line. As above, PostgreSQL's 55P03
        /// stands in for SQL Server's 1222.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_SecondLockTimeoutInARun_EndsTheRun(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            var firstLockedStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var secondLockedStatement = postgreSql ? AnalyzeStatement(SecondTable) : UpdateStatisticsStatement(SecondTable);
            var failures = new Dictionary<string, Func<Exception>> { [firstLockedStatement] = PostgreSqlLockTimeout, [secondLockedStatement] = PostgreSqlLockTimeout };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable), PostgreSqlAnalyzeRow(ThirdTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable), SqlServerRow(ThirdTable)]);

            Assert.Equal([firstLockedStatement, secondLockedStatement], result.Statements);
            AssertRunRecordedFailed(result);
            var secondQualifiedTable = QualifiedTable(postgreSql, SecondTable);
            Assert.True(result.LogLines.Any(line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(secondQualifiedTable, StringComparison.Ordinal) && line.Contains(SecondLockTimeoutErrorText, StringComparison.Ordinal)),
                $"Expected an Error line naming {secondQualifiedTable} and saying '{SecondLockTimeoutErrorText}'. Lines: {string.Join(" / ", result.LogLines)}");
            Assert.DoesNotContain(result.LogLines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal));
        }

        /// <summary>
        /// Reproduction. A statement that times out fails only its table: the next table's statement is still executed, the
        /// run is recorded as successful, its one completion line is the warning that counts one failed table, and an Error
        /// line names the table, says how long the statement's call took (cut down to the second, as the running total beside it
        /// is: 00:30:00 for both), and quotes the provider's message - the SqlException's or
        /// the PostgresException's or NpgsqlException's, not the innermost exception's. The timeout is attempted once: the
        /// maintenance statements' retry policy doesn't retry one.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(TimedOutStatement.PostgreSqlStatementTimeout)]
        [InlineData(TimedOutStatement.PostgreSqlTransactionTimeout)]
        [InlineData(TimedOutStatement.PostgreSqlNpgsqlCommandTimeout)]
        [InlineData(TimedOutStatement.SqlServerCommandTimeout)]
        public async Task Level1_StatementTimeoutOnOneTable_FailsOnlyItsTable_AndTheNextTableIsStillMaintained(TimedOutStatement timedOut)
        {
            var postgreSql = timedOut != TimedOutStatement.SqlServerCommandTimeout;
            var timedOutStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var nextStatement = postgreSql ? AnalyzeStatement(SecondTable) : UpdateStatisticsStatement(SecondTable);
            var failures = new Dictionary<string, Func<Exception>> { [timedOutStatement] = () => TimeoutFailure(timedOut) };
            var statementTimes = new Dictionary<string, TimeSpan> { [timedOutStatement] = TimeSpan.FromSeconds(1800.6) };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)], statementTimes: statementTimes)
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)], statementTimes: statementTimes);

            Assert.Equal([timedOutStatement, nextStatement], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(postgreSql, FirstTable));
            var operation = postgreSql ? $"analyze table {QualifiedTable(true, FirstTable)}" : $"update statistics on table {QualifiedTable(false, FirstTable)}";
            AssertATimeoutErrorLine(result, operation, "00:30:00", ProviderMessage(timedOut), "00:30:00");
        }

        /// <summary>
        /// Reproduction. On PostgreSQL, when the VACUUM of a table needing a vacuum and an analyze times out, its ANALYZE is
        /// not attempted, as when its VACUUM is refused: the next table is still analyzed, and the run is recorded as
        /// successful, its completion line counting the table once.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_VacuumTimesOutForATableNeedingVacuumAndAnalyze_ItsAnalyzeIsNotAttempted_AndTheNextTableIsStillMaintained()
        {
            var timedOutStatement = VacuumStatement(FirstTable);

            var result = await RunAsync(new Dictionary<string, Func<Exception>> { [timedOutStatement] = PostgreSqlStatementTimeout }, TestContext.Current.CancellationToken,
                postgreSqlRows: [PostgreSqlVacuumRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)]);

            Assert.Equal([timedOutStatement, AnalyzeStatement(SecondTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertCompletedWithOneFailure(result, QualifiedTable(true, FirstTable));
        }

        /// <summary>
        /// Reproduction. A lock timeout and a statement timeout are counted apart: a lock timeout on the first table and a
        /// statement timeout on the second each fail only their table, the third table's statement is still executed, and the
        /// run is recorded as successful, its completion line counting two failed tables. A statement timeout is not a second
        /// lock timeout. As above, PostgreSQL's 55P03 stands in for SQL Server's 1222.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_ALockTimeoutAndAStatementTimeout_EachFailOnlyTheirTable(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            string Statement(string table) => postgreSql ? AnalyzeStatement(table) : UpdateStatisticsStatement(table);
            var failures = new Dictionary<string, Func<Exception>>
            {
                [Statement(FirstTable)] = PostgreSqlLockTimeout,
                [Statement(SecondTable)] = () => TimeoutFailure(postgreSql ? TimedOutStatement.PostgreSqlStatementTimeout : TimedOutStatement.SqlServerCommandTimeout)
            };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable), PostgreSqlAnalyzeRow(ThirdTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable), SqlServerRow(ThirdTable)]);

            Assert.Equal([Statement(FirstTable), Statement(SecondTable), Statement(ThirdTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            var completionLines = result.LogLines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            const string twoFailuresCompletionLineStart = "WARN|Level 1 database maintenance completed with 2 table(s) failed; see the errors above.";
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(twoFailuresCompletionLineStart, StringComparison.Ordinal),
                $"Expected one completion line, starting '{twoFailuresCompletionLineStart}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// Asserts that an Error line names the table that timed out, says the statement timed out and its call took
        /// <paramref name="timedOutAfter"/> (cut down to the second), quotes <paramref name="providerMessage"/>, and says the
        /// table is counted and the run goes on, with the time the run's timed-out statements have taken so far,
        /// <paramref name="totalSoFar"/> (cut down to the second).
        /// </summary>
        static void AssertATimeoutErrorLine(RunResult result, string operation, string timedOutAfter, string providerMessage, string totalSoFar)
        {
            var expectedStart = $"ERROR|Level 1 database maintenance could not {operation}, because the statement timed out; it took {timedOutAfter} in all, retries included. The database's message: {providerMessage}";
            var expectedEnd = $"This table is counted as failed, and the run goes on to the next table. The statements that timed out in this run have taken {totalSoFar} in all; a timeout that brings that to 02:00:00 ends the run.";
            Assert.True(result.LogLines.Any(line => line.StartsWith(expectedStart, StringComparison.Ordinal) && line.EndsWith(expectedEnd, StringComparison.Ordinal)),
                $"Expected an Error line starting '{expectedStart}' and ending '{expectedEnd}'. Lines: {string.Join(" / ", result.LogLines)}");
        }

        /// <summary>
        /// The message the timeout line quotes for each timeout: the provider exception's, not the innermost exception's.
        /// </summary>
        static string ProviderMessage(TimedOutStatement timedOut) => timedOut switch
        {
            TimedOutStatement.PostgreSqlStatementTimeout => "57014: canceling statement due to statement timeout",
            TimedOutStatement.PostgreSqlTransactionTimeout => "25P04: terminating connection due to transaction timeout",
            TimedOutStatement.PostgreSqlNpgsqlCommandTimeout => "Exception while reading from stream",
            _ => "Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding."
        };

        /// <summary>
        /// The timeout that brings the time the run's timed-out statements have taken to two hours ends the run: after a first
        /// statement that timed out after an hour, a second does. No later table's statement is executed, the run is recorded
        /// as failed, an Error line naming the second table says why, and there is no completion line.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_TheTimeoutThatBringsTheTimedOutStatementsToTwoHours_EndsTheRun(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            string Statement(string table) => postgreSql ? AnalyzeStatement(table) : UpdateStatisticsStatement(table);
            var timedOut = postgreSql ? TimedOutStatement.PostgreSqlStatementTimeout : TimedOutStatement.SqlServerCommandTimeout;
            var failures = new Dictionary<string, Func<Exception>> { [Statement(FirstTable)] = () => TimeoutFailure(timedOut), [Statement(SecondTable)] = () => TimeoutFailure(timedOut) };
            var statementTimes = new Dictionary<string, TimeSpan> { [Statement(FirstTable)] = TimeSpan.FromHours(1), [Statement(SecondTable)] = TimeSpan.FromHours(1) };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable), PostgreSqlAnalyzeRow(ThirdTable)], statementTimes: statementTimes)
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable), SqlServerRow(ThirdTable)], statementTimes: statementTimes);

            Assert.Equal([Statement(FirstTable), Statement(SecondTable)], result.Statements);
            AssertRunRecordedFailed(result);
            var operation = postgreSql ? $"analyze table {QualifiedTable(true, SecondTable)}" : $"update statistics on table {QualifiedTable(false, SecondTable)}";
            var expected = $"ERROR|Level 1 database maintenance could not {operation}, because the statement timed out; it took 01:00:00 in all, retries included. The database's message: {ProviderMessage(timedOut)} The statements that timed out in this run have taken 02:00:00 in all, which reaches the limit of 02:00:00; this ends the run, and it is recorded as a failed run.";
            Assert.True(result.LogLines.Contains(expected), $"Expected the Error line '{expected}'. Lines: {string.Join(" / ", result.LogLines)}");
            Assert.DoesNotContain(result.LogLines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal));
        }

        /// <summary>
        /// Timeouts whose time stays under two hours in all don't end the run: four statements that each timed out after a
        /// minute each fail only their table, the fifth table is still maintained, and the run is recorded as successful, its
        /// completion line counting four failed tables.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_ManyShortTimeouts_EachFailOnlyTheirTable(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            string Statement(string table) => postgreSql ? AnalyzeStatement(table) : UpdateStatisticsStatement(table);
            var timedOutTables = new[] { "MaintFailT1", "MaintFailT2", "MaintFailT3", "MaintFailT4" };
            var timedOut = postgreSql ? TimedOutStatement.PostgreSqlNpgsqlCommandTimeout : TimedOutStatement.SqlServerCommandTimeout;
            var failures = timedOutTables.ToDictionary(table => Statement(table), _ => (Func<Exception>)(() => TimeoutFailure(timedOut)));
            var statementTimes = timedOutTables.ToDictionary(table => Statement(table), _ => TimeSpan.FromMinutes(1));
            var tables = timedOutTables.Append("MaintFailT5").ToArray();

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: tables.Select(PostgreSqlAnalyzeRow).ToArray(), statementTimes: statementTimes)
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: tables.Select(SqlServerRow).ToArray(), statementTimes: statementTimes);

            Assert.Equal(tables.Select(Statement), result.Statements);
            AssertRunRecordedSuccessful(result);
            const string fourFailuresCompletionLineStart = "WARN|Level 1 database maintenance completed with 4 table(s) failed; see the errors above.";
            Assert.Contains(result.LogLines, line => line.StartsWith(fourFailuresCompletionLineStart, StringComparison.Ordinal));
            var operation = postgreSql ? $"analyze table {QualifiedTable(true, "MaintFailT4")}" : $"update statistics on table {QualifiedTable(false, "MaintFailT4")}";
            AssertATimeoutErrorLine(result, operation, "00:01:00", ProviderMessage(timedOut), "00:04:00");
        }

        /// <summary>
        /// The running total of the timed-out statements' time is cut down to the second, not rounded, so that a total just under
        /// two hours never shows as the limit: an hour and then 59:59.6 leave the run going, the second table's line says
        /// 01:59:59 in all (its own 59:59.6 shows as 00:59:59), and the third table is still maintained.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1_ARunningTotalJustUnderTwoHours_ShowsUnderTheLimit()
        {
            var failures = new Dictionary<string, Func<Exception>> { [UpdateStatisticsStatement(FirstTable)] = () => TimeoutFailure(TimedOutStatement.SqlServerCommandTimeout), [UpdateStatisticsStatement(SecondTable)] = () => TimeoutFailure(TimedOutStatement.SqlServerCommandTimeout) };
            var statementTimes = new Dictionary<string, TimeSpan> { [UpdateStatisticsStatement(FirstTable)] = TimeSpan.FromHours(1), [UpdateStatisticsStatement(SecondTable)] = TimeSpan.FromSeconds(3599.6) };

            var result = await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable), SqlServerRow(ThirdTable)], statementTimes: statementTimes);

            Assert.Equal([UpdateStatisticsStatement(FirstTable), UpdateStatisticsStatement(SecondTable), UpdateStatisticsStatement(ThirdTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertATimeoutErrorLine(result, $"update statistics on table {QualifiedTable(false, SecondTable)}", "00:59:59", ProviderMessage(TimedOutStatement.SqlServerCommandTimeout), "01:59:59");
        }

        /// <summary>
        /// On PostgreSQL, only the timed-out statement's own time counts towards the two hours, not that of the VACUUM before
        /// it: a table whose VACUUM succeeded after an hour and whose ANALYZE then timed out after an hour fails alone, an hour
        /// counted, and a second table's ANALYZE that times out after just under an hour still leaves the third table
        /// maintained. Counting the unit's time would have ended the run at the first table.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task Level1PostgreSql_OnlyTheTimedOutStatementsTimeCounts_NotTheVacuumBeforeIt()
        {
            var failures = new Dictionary<string, Func<Exception>> { [AnalyzeStatement(FirstTable)] = PostgreSqlStatementTimeout, [AnalyzeStatement(SecondTable)] = PostgreSqlStatementTimeout };
            var statementTimes = new Dictionary<string, TimeSpan>
            {
                [VacuumStatement(FirstTable)] = TimeSpan.FromHours(1),
                [AnalyzeStatement(FirstTable)] = TimeSpan.FromHours(1),
                [AnalyzeStatement(SecondTable)] = TimeSpan.FromHours(1) - TimeSpan.FromSeconds(1)
            };

            var result = await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlVacuumRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable), PostgreSqlAnalyzeRow(ThirdTable)], statementTimes: statementTimes);

            Assert.Equal([VacuumStatement(FirstTable), AnalyzeStatement(FirstTable), AnalyzeStatement(SecondTable), AnalyzeStatement(ThirdTable)], result.Statements);
            AssertRunRecordedSuccessful(result);
            AssertATimeoutErrorLine(result, $"vacuum and analyze table {QualifiedTable(true, FirstTable)}", "01:00:00", ProviderMessage(TimedOutStatement.PostgreSqlStatementTimeout), "01:00:00");
            AssertATimeoutErrorLine(result, $"analyze table {QualifiedTable(true, SecondTable)}", "00:59:59", ProviderMessage(TimedOutStatement.PostgreSqlStatementTimeout), "01:59:59");
        }

        /// <summary>
        /// Guard. A failure that isn't the one statement's still ends the run: no later table's statement is executed, and
        /// the run is recorded as failed. SqlClient's transport-level error and PostgreSQL's lost connections may be retried
        /// by the maintenance statements' retry policy before they end the run, so their statement may be attempted more than
        /// once; the rest are attempted once.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData(RunEndingFailure.SqlServerTransportLevelError)]
        [InlineData(RunEndingFailure.PostgreSqlDiskFull)]
        [InlineData(RunEndingFailure.PostgreSqlAdminShutdown)]
        [InlineData(RunEndingFailure.PostgreSqlLostConnection)]
        [InlineData(RunEndingFailure.SqlServerCancellation)]
        [InlineData(RunEndingFailure.PostgreSqlCancellation)]
        [InlineData(RunEndingFailure.SqlServerNonDatabaseException)]
        [InlineData(RunEndingFailure.PostgreSqlNonDatabaseException)]
        [InlineData(RunEndingFailure.SqlServerNonDatabaseExceptionWrapped)]
        [InlineData(RunEndingFailure.PostgreSqlNonDatabaseExceptionWrapped)]
        public async Task Level1_RunEndingFailure_StillEndsTheRun_AndIsRecordedAsFailed(RunEndingFailure runEndingFailure)
        {
            Func<Exception> failure = runEndingFailure switch
            {
                RunEndingFailure.SqlServerTransportLevelError => () => AsBaseRepositoryThrowsIt(new TestDbException("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - An existing connection was forcibly closed by the remote host.)")),
                RunEndingFailure.PostgreSqlDiskFull => () => AsBaseRepositoryThrowsIt(new PostgresException("could not extend file: No space left on device", "ERROR", "ERROR", PostgresErrorCodes.DiskFull)),
                RunEndingFailure.PostgreSqlAdminShutdown => () => AsBaseRepositoryThrowsIt(new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown)),
                RunEndingFailure.PostgreSqlLostConnection => () => AsBaseRepositoryThrowsIt(new NpgsqlException("Exception while reading from stream", new System.IO.IOException("Unable to read data from the transport connection."))),
                RunEndingFailure.SqlServerCancellation or RunEndingFailure.PostgreSqlCancellation => () => AsBaseRepositoryThrowsIt(new OperationCanceledException()),
                RunEndingFailure.SqlServerNonDatabaseException or RunEndingFailure.PostgreSqlNonDatabaseException => () => new Exception("A failure that is not the database's."),
                RunEndingFailure.SqlServerNonDatabaseExceptionWrapped or RunEndingFailure.PostgreSqlNonDatabaseExceptionWrapped => () => AsBaseRepositoryThrowsIt(new Exception("A failure that is not the database's.")),
                _ => throw new ArgumentOutOfRangeException(nameof(runEndingFailure))
            };
            var postgreSql = runEndingFailure.ToString().StartsWith("PostgreSql", StringComparison.Ordinal);
            var failingStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var failures = new Dictionary<string, Func<Exception>> { [failingStatement] = failure };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);

            Assert.NotEmpty(result.Statements);
            Assert.All(result.Statements, statement => Assert.Equal(failingStatement, statement));
            if (runEndingFailure is not (RunEndingFailure.SqlServerTransportLevelError or RunEndingFailure.PostgreSqlAdminShutdown or RunEndingFailure.PostgreSqlLostConnection))
            {
                Assert.Single(result.Statements);
            }
            AssertRunRecordedFailed(result);
        }

        /// <summary>
        /// Guard. A cancellation of a statement the database had begun - an <see cref="OperationCanceledException"/> whose
        /// inner exception is a provider's exception, wrapped as <see cref="BaseRepository{T}"/> wraps a cancellation - still
        /// ends the run: no later table's statement is executed, and the run is recorded as failed. Only the classifier's
        /// cancellation rule ends it: the chain holds a <see cref="DbException"/>, no message reports a timeout or a connection
        /// problem, and there is no SQLSTATE or SqlError, so without that rule it would be a refusal of the one statement. (The
        /// cancellations in <see cref="Level1_RunEndingFailure_StillEndsTheRun_AndIsRecordedAsFailed"/> have no
        /// <see cref="DbException"/> in their chain, so the classifier's first rule ends them anyway.)
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_CancellationOfADatabaseStatement_StillEndsTheRun_AndIsRecordedAsFailed(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            var failingStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            var failures = new Dictionary<string, Func<Exception>>
            {
                [failingStatement] = () => AsBaseRepositoryThrowsIt(new OperationCanceledException("The operation was canceled.", new TestDbException("Operation cancelled by user.")))
            };

            var result = postgreSql
                ? await RunAsync(failures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)])
                : await RunAsync(failures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);

            Assert.Equal([failingStatement], result.Statements);
            AssertRunRecordedFailed(result);
            Assert.DoesNotContain(result.LogLines, line => line.Contains(RefusedTableErrorText, StringComparison.Ordinal));
        }

        /// <summary>
        /// The failures that the Level 1 step lets through to the service's iteration handler: a bare
        /// <see cref="OperationCanceledException"/>, as a stop of the adapter surfaces, and the adapter's unreachable-database
        /// exception.
        /// </summary>
        public enum PropagatedFailure
        {
            BareCancellation,
            UnreachableDatabase
        }

        /// <summary>
        /// Guard. A bare cancellation, as a stop surfaces, and the adapter's unreachable-database exception, thrown by a table's
        /// statement, propagate out of the Level 1 step unchanged: no later table's statement is executed, no maintenance
        /// record is returned, the step doesn't log that Level 1 failed, and there is no completion line. The service's
        /// iteration handler deals with them: a stop ends the service, and the unreachable database goes to the state machine.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer, PropagatedFailure.BareCancellation)]
        [InlineData(Engine.PostgreSql, PropagatedFailure.BareCancellation)]
        [InlineData(Engine.SqlServer, PropagatedFailure.UnreachableDatabase)]
        [InlineData(Engine.PostgreSql, PropagatedFailure.UnreachableDatabase)]
        public async Task Level1_BareCancellationOrUnreachableDatabase_PropagatesUnrecorded(Engine engine, PropagatedFailure propagatedFailure)
        {
            var postgreSql = engine == Engine.PostgreSql;
            var failingStatement = postgreSql ? AnalyzeStatement(FirstTable) : UpdateStatisticsStatement(FirstTable);
            Exception failure = propagatedFailure == PropagatedFailure.BareCancellation
                ? new OperationCanceledException()
                : new AdapterDatabaseConnectionException("The adapter database could not be reached.");
            var failures = new Dictionary<string, Func<Exception>> { [failingStatement] = () => failure };
            var exceptionHelper = new Mock<IExceptionHelper>();
            var statements = new ConcurrentQueue<string>();
            var service = postgreSql
                ? CreateService(true, exceptionHelper, statements, failures, [PostgreSqlAnalyzeRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)], null)
                : CreateService(false, exceptionHelper, statements, failures, null, [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);
            using var capture = new LogLineCapture(typeof(DatabaseMaintenanceService2));
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            DbDBMaintenanceLog2 maintenanceLog = null;

            var thrown = await Assert.ThrowsAnyAsync<Exception>(async () => { maintenanceLog = await service.ExecuteLevel1DatabaseMaintenanceIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken); });

            Assert.Same(failure, thrown);
            Assert.Null(maintenanceLog);
            Assert.Equal([failingStatement], statements.ToArray());
            var loggedExceptions = LoggedExceptions(exceptionHelper);
            Assert.DoesNotContain("Level 1 database maintenance failed", loggedExceptions, StringComparison.Ordinal);
            Assert.DoesNotContain(capture.Lines, line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal) || line.Contains(RefusedTableErrorText, StringComparison.Ordinal));
        }

        /// <summary>
        /// Guard. A run in which no statement fails maintains every table that needs it - on PostgreSQL, a table needing a
        /// vacuum and an analyze is vacuumed and then analyzed - is recorded as successful, and its one completion line is the
        /// Info line that says it completed successfully.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(Engine.SqlServer)]
        [InlineData(Engine.PostgreSql)]
        public async Task Level1_NoStatementFails_EveryTableIsMaintained_AndTheRunCompletesSuccessfully(Engine engine)
        {
            var postgreSql = engine == Engine.PostgreSql;
            var noFailures = new Dictionary<string, Func<Exception>>();

            var result = postgreSql
                ? await RunAsync(noFailures, TestContext.Current.CancellationToken, postgreSqlRows: [PostgreSqlVacuumRow(FirstTable), PostgreSqlAnalyzeRow(SecondTable)])
                : await RunAsync(noFailures, TestContext.Current.CancellationToken, sqlServerRows: [SqlServerRow(FirstTable), SqlServerRow(SecondTable)]);

            string[] expectedStatements = postgreSql
                ? [VacuumStatement(FirstTable), AnalyzeStatement(FirstTable), AnalyzeStatement(SecondTable)]
                : [UpdateStatisticsStatement(FirstTable), UpdateStatisticsStatement(SecondTable)];
            Assert.Equal(expectedStatements, result.Statements);
            AssertRunRecordedSuccessful(result);
            var completionLines = result.LogLines.Where(line => line.Contains($"|{CompletionLinePrefix}", StringComparison.Ordinal)).ToList();
            Assert.True(completionLines.Count == 1 && completionLines[0].StartsWith(SuccessfulCompletionLineStart, StringComparison.Ordinal),
                $"Expected one completion line, starting '{SuccessfulCompletionLineStart}'; found {completionLines.Count}. Lines: {string.Join(" / ", result.LogLines)}");
            Assert.DoesNotContain(result.LogLines, line => line.StartsWith("ERROR|", StringComparison.Ordinal));
        }
    }
}
