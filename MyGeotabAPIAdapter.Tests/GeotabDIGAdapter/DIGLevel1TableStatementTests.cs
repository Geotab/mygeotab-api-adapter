using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Exceptions;
using NLog;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's Level 1 table statement, <see cref="DigMaintenanceService.RunLevel1TableStatementCoreAsync"/>,
    /// without a database: a stand-in executes each statement, failing the ones a test chooses with the exception it chooses,
    /// wrapped as BaseRepository wraps what a command throws. One table whose statement the database refuses used to fail the
    /// whole run - the tables after it were not maintained, and the run was recorded as failed. Now such a failure is logged
    /// and counted and the run goes on to the next table; a lock timeout fails its table the same way, and a second lock
    /// timeout in the run ends it; a statement that times out fails its table the same way, until the run's timed-out
    /// statements have taken two hours, when the timeout that brings them there ends it; a failure that isn't the one
    /// statement's ends the run as before. Each test runs the
    /// tables in order as the service's Level 1 loops do, going on to the next table only when the statement returns. The
    /// DIG database tests run Level 1 against refusals from a real database.
    /// </summary>
    public class DIGLevel1TableStatementTests
    {
        static readonly Logger TestLogger = LogManager.GetLogger(typeof(DIGLevel1TableStatementTests).FullName);

        /// <summary>
        /// The refusals a Level 1 statement can meet: an error raised by an index expression that ANALYZE evaluates (P0001), a
        /// missing permission (42501) - on PostgreSQL, for a function in an index expression that the table's owner may not
        /// execute, since VACUUM and ANALYZE skip a table the login may not maintain, with a warning, rather than refuse it -
        /// and a provider's exception for a statement the database refused, as SqlClient's is, with no SQLSTATE.
        /// </summary>
        public enum Refusal
        {
            RaisedError,
            PermissionDenied,
            ProviderRefusal
        }

        /// <summary>
        /// The timeouts a Level 1 statement can meet: PostgreSQL's statement_timeout or a cancel (57014), PostgreSQL 17's
        /// transaction_timeout (25P04), Npgsql's own command timeout (an NpgsqlException whose inner exception is a
        /// TimeoutException), and SqlClient's command timeout, whose SqlException can't be constructed: a provider's exception
        /// with its English message stands in for it. Npgsql's command timeout arrives here as Npgsql throws it; through the
        /// service's real statement repository it arrives without its NpgsqlException, which the database tests and the
        /// classifier's tests cover.
        /// </summary>
        public enum TimedOut
        {
            StatementTimeout,
            TransactionTimeout,
            NpgsqlCommandTimeout,
            SqlServerCommandTimeout
        }

        /// <summary>
        /// The failures that must still end a run: SqlClient's transport-level error, a disk full (53100), a connection failure
        /// (08006), the server ending the session (57P01), the database starting up (57P03), a connection Npgsql lost (an inner
        /// IOException), a cancellation as BaseRepository wraps it, and a non-database exception, bare and wrapped.
        /// </summary>
        public enum RunEndingFailure
        {
            TransportLevelError,
            DiskFull,
            AdminShutdown,
            DatabaseStartingUp,
            ConnectionFailure,
            LostConnection,
            WrappedCancellation,
            NonDatabaseException,
            NonDatabaseExceptionWrapped
        }

        /// <summary>
        /// A provider's exception for a statement the database refused, as SqlClient's <c>SqlException</c> is one; this stands
        /// in for it, since a <c>SqlException</c> can't be constructed.
        /// </summary>
        sealed class TestDbException(string message) : DbException(message)
        {
        }

        static Exception Wrapped(Exception inner) => new DatabaseConnectionException("Exception encountered while attempting database operation.", inner);

        static Exception LockTimeout() => Wrapped(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable));

        /// <summary>
        /// A new exception for the timeout given, wrapped as BaseRepository wraps what a command throws, and the message the
        /// Error line quotes for it.
        /// </summary>
        static (Exception Failure, string DatabaseMessage) TimeoutFailure(TimedOut timedOut) => timedOut switch
        {
            TimedOut.StatementTimeout => (Wrapped(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled)), "57014: canceling statement due to statement timeout"),
            TimedOut.TransactionTimeout => (Wrapped(new PostgresException("terminating connection due to transaction timeout", "FATAL", "FATAL", "25P04")), "25P04: terminating connection due to transaction timeout"),
            TimedOut.NpgsqlCommandTimeout => (Wrapped(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))), "Exception while reading from stream"),
            TimedOut.SqlServerCommandTimeout => (Wrapped(new TestDbException("Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding.")), "Execution Timeout Expired."),
            _ => throw new ArgumentOutOfRangeException(nameof(timedOut))
        };

        static readonly TimeSpan StatementDuration = TimeSpan.FromSeconds(1);

        /// <summary>
        /// A clock whose timestamps move only when a test moves them, so that a statement can take an hour in no time.
        /// </summary>
        internal sealed class SteppedTimeProvider : TimeProvider
        {
            long timestamp;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => timestamp;

            public void Advance(TimeSpan time) => timestamp += time.Ticks;
        }

        /// <summary>
        /// One table's Level 1 statement, as the service's loops build it: the statement and the operation's description.
        /// </summary>
        sealed record Table(string Statement, string Description);

        static Table AnalyzeTable(string tableName) => new($"ANALYZE \"gda\".\"{tableName}\";", $"analyze table gda.{tableName}");

        static readonly Table FirstTable = AnalyzeTable("TableA");
        static readonly Table SecondTable = AnalyzeTable("TableB");
        static readonly Table ThirdTable = AnalyzeTable("TableC");
        static readonly Table FourthTable = AnalyzeTable("TableD");
        static readonly Table FifthTable = AnalyzeTable("TableE");

        /// <summary>
        /// A stand-in for the statements and for the table-failure log: records each statement executed, each duration
        /// returned and each failure logged.
        /// </summary>
        sealed class Run
        {
            readonly Dictionary<string, Func<Exception>> failures;
            readonly Dictionary<string, TimeSpan> statementTimes;

            /// <param name="failures">The statements that fail, each with the exception it fails with.</param>
            /// <param name="statementTimes">How long a statement runs before it returns or fails, on <see cref="Clock"/>; a statement not listed takes no time.</param>
            public Run(Dictionary<string, Func<Exception>> failures = null, Dictionary<string, TimeSpan> statementTimes = null)
            {
                this.failures = failures ?? new Dictionary<string, Func<Exception>>();
                this.statementTimes = statementTimes ?? new Dictionary<string, TimeSpan>();
            }

            /// <summary>
            /// The clock the statements run on, which moves only when a statement runs.
            /// </summary>
            public SteppedTimeProvider Clock { get; } = new();
            public DigMaintenanceService.Level1Failures Failures { get; } = new();
            public List<string> Statements { get; } = new();
            public List<TimeSpan?> Durations { get; } = new();
            public List<string> TableFailures { get; } = new();

            /// <summary>
            /// Runs the tables in order, as the service's Level 1 loops do: a table's statement that throws ends the loop.
            /// </summary>
            public async Task TablesAsync(params Table[] tables)
            {
                foreach (var table in tables)
                {
                    Durations.Add(await DigMaintenanceService.RunLevel1TableStatementCoreAsync(Failures, table.Statement, table.Description, statement =>
                    {
                        Statements.Add(statement);
                        Clock.Advance(statementTimes.TryGetValue(statement, out var statementTime) ? statementTime : TimeSpan.Zero);
                        return failures.TryGetValue(statement, out var failure) ? Task.FromException<TimeSpan>(failure()) : Task.FromResult(StatementDuration);
                    }, Clock, TestLogger, (_, message) => TableFailures.Add(message)));
                }
            }
        }

        /// <summary>
        /// A statement that succeeds returns how long it took, and nothing is counted or logged.
        /// </summary>
        [Fact]
        public async Task AStatementThatSucceeds_ReturnsItsDuration()
        {
            var run = new Run();

            await run.TablesAsync(FirstTable, SecondTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal([StatementDuration, StatementDuration], run.Durations);
            Assert.Equal(0, run.Failures.FailedTables);
            Assert.Empty(run.TableFailures);
        }

        /// <summary>
        /// A statement the database refused - an error raised by an index expression, a missing permission, or a provider's
        /// refusal with no SQLSTATE - returns <c>null</c>, is counted as one failed table and logged once through the
        /// table-failure log, naming the table and quoting the database's message, and the run goes on to the next table.
        /// </summary>
        [Theory]
        [InlineData(Refusal.RaisedError)]
        [InlineData(Refusal.PermissionDenied)]
        [InlineData(Refusal.ProviderRefusal)]
        public async Task ARefusedStatement_IsCountedAndLogged_AndTheRunGoesOnToTheNextTable(Refusal refusal)
        {
            var (failure, databaseMessage) = refusal switch
            {
                Refusal.RaisedError => (Wrapped(new PostgresException("maintenance refused by a test function", "ERROR", "ERROR", PostgresErrorCodes.RaiseException)), "maintenance refused by a test function"),
                Refusal.PermissionDenied => (Wrapped(new PostgresException("permission denied for function fnIndexExpression", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege)), "permission denied for function fnIndexExpression"),
                _ => (Wrapped(new TestDbException("Maintenance refused by a test trigger.")), "Maintenance refused by a test trigger.")
            };
            var run = new Run(new() { [FirstTable.Statement] = () => failure });

            await run.TablesAsync(FirstTable, SecondTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal([null, StatementDuration], run.Durations);
            Assert.Equal(1, run.Failures.FailedTables);
            Assert.Equal(0, run.Failures.LockTimeoutCount);
            var logged = Assert.Single(run.TableFailures);
            Assert.StartsWith($"Level 1 database maintenance could not {FirstTable.Description}. The database's message: ", logged, StringComparison.Ordinal);
            Assert.Contains(databaseMessage, logged, StringComparison.Ordinal);
            Assert.EndsWith("This table is counted as failed, and the run goes on to the next table", logged, StringComparison.Ordinal);
        }

        /// <summary>
        /// The first lock timeout in a run fails only its table: <c>null</c>, counted as one failed table, logged once through
        /// the table-failure log with the reason, and the run goes on to the next table.
        /// </summary>
        [Fact]
        public async Task TheFirstLockTimeout_FailsOnlyItsTable_AndTheRunGoesOn()
        {
            var run = new Run(new() { [FirstTable.Statement] = LockTimeout });

            await run.TablesAsync(FirstTable, SecondTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal([null, StatementDuration], run.Durations);
            Assert.Equal(1, run.Failures.FailedTables);
            Assert.Equal(1, run.Failures.LockTimeoutCount);
            var logged = Assert.Single(run.TableFailures);
            Assert.StartsWith($"Level 1 database maintenance could not {FirstTable.Description}, because it waited longer than the lock timeout for a lock on the table. The database's message: ", logged, StringComparison.Ordinal);
            Assert.Contains("canceling statement due to lock timeout", logged, StringComparison.Ordinal);
            Assert.EndsWith("This table is counted as failed, and the run goes on to the next table. A second lock timeout in this run would end it", logged, StringComparison.Ordinal);
        }

        /// <summary>
        /// A second lock timeout in the run ends it: an Error line naming its table says so, the failure is rethrown unchanged,
        /// no later table's statement is executed, it is not counted as a failed table, and it isn't logged through the
        /// table-failure log.
        /// </summary>
        [Fact]
        public async Task ASecondLockTimeout_EndsTheRun()
        {
            var secondFailure = LockTimeout();
            var run = new Run(new() { [FirstTable.Statement] = LockTimeout, [SecondTable.Statement] = () => secondFailure });
            using var capture = new LogLineCapture(typeof(DIGLevel1TableStatementTests));

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => run.TablesAsync(FirstTable, SecondTable, ThirdTable));

            Assert.Same(secondFailure, thrown);
            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal(1, run.Failures.FailedTables);
            Assert.Equal(2, run.Failures.LockTimeoutCount);
            Assert.Single(run.TableFailures);
            Assert.Contains(capture.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(SecondTable.Description, StringComparison.Ordinal) && line.Contains("This is the second lock timeout in this run, which ends the run; it is recorded as a failed run.", StringComparison.Ordinal));
        }

        /// <summary>
        /// A statement that times out fails only its table: <c>null</c>, counted as one failed table and not as a lock
        /// timeout, logged once through the table-failure log naming the table, saying how long the statement's call took and quoting
        /// the provider's message, and the run goes on to the next table. A timeout used to end the run, on every run.
        /// </summary>
        [Theory]
        [InlineData(TimedOut.StatementTimeout)]
        [InlineData(TimedOut.TransactionTimeout)]
        [InlineData(TimedOut.NpgsqlCommandTimeout)]
        [InlineData(TimedOut.SqlServerCommandTimeout)]
        public async Task AStatementTimeout_FailsOnlyItsTable_AndTheRunGoesOn(TimedOut timedOut)
        {
            var (failure, databaseMessage) = TimeoutFailure(timedOut);
            var run = new Run(new() { [FirstTable.Statement] = () => failure }, new() { [FirstTable.Statement] = TimeSpan.FromSeconds(61.4) });

            await run.TablesAsync(FirstTable, SecondTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal([null, StatementDuration], run.Durations);
            Assert.Equal(1, run.Failures.FailedTables);
            Assert.Equal(0, run.Failures.LockTimeoutCount);
            Assert.Equal(TimeSpan.FromSeconds(61.4), run.Failures.TimedOutStatementTime);
            var logged = Assert.Single(run.TableFailures);
            Assert.StartsWith($"Level 1 database maintenance could not {FirstTable.Description}, because the statement timed out; it took 00:01:01 in all, retries included. The database's message: {databaseMessage}", logged, StringComparison.Ordinal);
            Assert.EndsWith("This table is counted as failed, and the run goes on to the next table. The statements that timed out in this run have taken 00:01:01 in all; a timeout that brings that to 02:00:00 ends the run", logged, StringComparison.Ordinal);
        }

        /// <summary>
        /// The timeout that brings the time the run's timed-out statements have taken to two hours ends the run: after a first
        /// statement that timed out after an hour, a second does. An Error line naming its table says so, the failure is
        /// rethrown unchanged, no later table's statement is executed, and the second table is not counted as failed.
        /// </summary>
        [Fact]
        public async Task TheTimeoutThatBringsTheTimedOutStatementsToTwoHours_EndsTheRun()
        {
            var secondFailure = TimeoutFailure(TimedOut.SqlServerCommandTimeout).Failure;
            var run = new Run(
                new() { [FirstTable.Statement] = () => TimeoutFailure(TimedOut.SqlServerCommandTimeout).Failure, [SecondTable.Statement] = () => secondFailure },
                new() { [FirstTable.Statement] = TimeSpan.FromHours(1), [SecondTable.Statement] = TimeSpan.FromHours(1) });
            using var capture = new LogLineCapture(typeof(DIGLevel1TableStatementTests));

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => run.TablesAsync(FirstTable, SecondTable, ThirdTable));

            Assert.Same(secondFailure, thrown);
            Assert.Equal([FirstTable.Statement, SecondTable.Statement], run.Statements);
            Assert.Equal(1, run.Failures.FailedTables);
            Assert.Equal(TimeSpan.FromHours(2), run.Failures.TimedOutStatementTime);
            Assert.Single(run.TableFailures);
            Assert.Contains(capture.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(SecondTable.Description, StringComparison.Ordinal)
                && line.Contains("because the statement timed out; it took 01:00:00 in all, retries included.", StringComparison.Ordinal)
                && line.Contains("The statements that timed out in this run have taken 02:00:00 in all, which reaches the limit of 02:00:00; this ends the run, and it is recorded as a failed run.", StringComparison.Ordinal));
        }

        /// <summary>
        /// Timeouts whose time stays under two hours in all don't end the run: an hour and then just under an hour, or four of
        /// a minute each, each fail only their table, and the table after them still runs.
        /// </summary>
        [Fact]
        public async Task TimeoutsUnderTwoHoursInAll_EachFailOnlyTheirTable()
        {
            var nearly = new Run(
                new() { [FirstTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure, [SecondTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure },
                new() { [FirstTable.Statement] = TimeSpan.FromHours(1), [SecondTable.Statement] = TimeSpan.FromHours(1) - TimeSpan.FromSeconds(1) });

            await nearly.TablesAsync(FirstTable, SecondTable, ThirdTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement, ThirdTable.Statement], nearly.Statements);
            Assert.Equal(2, nearly.Failures.FailedTables);
            Assert.Equal(2, nearly.TableFailures.Count);

            var tables = new[] { FirstTable, SecondTable, ThirdTable, FourthTable };
            var shortTimeouts = new Run(
                tables.ToDictionary(table => table.Statement, _ => (Func<Exception>)(() => TimeoutFailure(TimedOut.NpgsqlCommandTimeout).Failure)),
                tables.ToDictionary(table => table.Statement, _ => TimeSpan.FromMinutes(1)));

            await shortTimeouts.TablesAsync(FirstTable, SecondTable, ThirdTable, FourthTable, FifthTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement, ThirdTable.Statement, FourthTable.Statement, FifthTable.Statement], shortTimeouts.Statements);
            Assert.Equal([null, null, null, null, StatementDuration], shortTimeouts.Durations);
            Assert.Equal(4, shortTimeouts.Failures.FailedTables);
            Assert.Equal(TimeSpan.FromMinutes(4), shortTimeouts.Failures.TimedOutStatementTime);
        }

        /// <summary>
        /// The running total of the timed-out statements' time is cut down to the second, not rounded, so that a total just under
        /// two hours never shows as the limit: an hour and then 59:59.6 leave the run going, and the second table's line says
        /// 01:59:59 in all (its own 59:59.6 shows as 00:59:59).
        /// </summary>
        [Fact]
        public async Task ARunningTotalJustUnderTwoHours_ShowsUnderTheLimit()
        {
            var run = new Run(
                new() { [FirstTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure, [SecondTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure },
                new() { [FirstTable.Statement] = TimeSpan.FromHours(1), [SecondTable.Statement] = TimeSpan.FromSeconds(3599.6) });

            await run.TablesAsync(FirstTable, SecondTable, ThirdTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement, ThirdTable.Statement], run.Statements);
            Assert.Equal(2, run.TableFailures.Count);
            Assert.StartsWith($"Level 1 database maintenance could not {SecondTable.Description}, because the statement timed out; it took 00:59:59 in all, retries included.", run.TableFailures[1], StringComparison.Ordinal);
            Assert.EndsWith("The statements that timed out in this run have taken 01:59:59 in all; a timeout that brings that to 02:00:00 ends the run", run.TableFailures[1], StringComparison.Ordinal);
        }

        /// <summary>
        /// Only a statement that timed out counts towards the two hours: a statement that succeeded after an hour, and one
        /// refused after an hour, add nothing, so an hour's timeout after them fails only its table.
        /// </summary>
        [Fact]
        public async Task OnlyATimedOutStatementsTime_CountsTowardsTheTwoHours()
        {
            var run = new Run(
                new()
                {
                    [SecondTable.Statement] = () => Wrapped(new PostgresException("maintenance refused by a test function", "ERROR", "ERROR", PostgresErrorCodes.RaiseException)),
                    [ThirdTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure
                },
                new() { [FirstTable.Statement] = TimeSpan.FromHours(1), [SecondTable.Statement] = TimeSpan.FromHours(1), [ThirdTable.Statement] = TimeSpan.FromHours(1) });

            await run.TablesAsync(FirstTable, SecondTable, ThirdTable, FourthTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement, ThirdTable.Statement, FourthTable.Statement], run.Statements);
            Assert.Equal(2, run.Failures.FailedTables);
            Assert.Equal(TimeSpan.FromHours(1), run.Failures.TimedOutStatementTime);
        }

        /// <summary>
        /// A lock timeout and a statement timeout are counted apart: a lock timeout on the first table and a statement timeout
        /// on the second each fail only their table, and the third table's statement still runs. A statement timeout is not a
        /// second lock timeout.
        /// </summary>
        [Fact]
        public async Task ALockTimeoutAndAStatementTimeout_EachFailOnlyTheirTable()
        {
            var run = new Run(new() { [FirstTable.Statement] = LockTimeout, [SecondTable.Statement] = () => TimeoutFailure(TimedOut.StatementTimeout).Failure });

            await run.TablesAsync(FirstTable, SecondTable, ThirdTable);

            Assert.Equal([FirstTable.Statement, SecondTable.Statement, ThirdTable.Statement], run.Statements);
            Assert.Equal([null, null, StatementDuration], run.Durations);
            Assert.Equal(2, run.Failures.FailedTables);
            Assert.Equal(1, run.Failures.LockTimeoutCount);
            Assert.Equal(2, run.TableFailures.Count);
        }

        /// <summary>
        /// A failure that isn't the one statement's is rethrown unchanged, as it always was: no later table's statement is
        /// executed, nothing is counted, and nothing is logged through the table-failure log (the caller logs it and records
        /// a failed run).
        /// </summary>
        [Theory]
        [InlineData(RunEndingFailure.TransportLevelError)]
        [InlineData(RunEndingFailure.DiskFull)]
        [InlineData(RunEndingFailure.AdminShutdown)]
        [InlineData(RunEndingFailure.DatabaseStartingUp)]
        [InlineData(RunEndingFailure.ConnectionFailure)]
        [InlineData(RunEndingFailure.LostConnection)]
        [InlineData(RunEndingFailure.WrappedCancellation)]
        [InlineData(RunEndingFailure.NonDatabaseException)]
        [InlineData(RunEndingFailure.NonDatabaseExceptionWrapped)]
        public async Task ARunEndingFailure_IsRethrown_AndNotCounted(RunEndingFailure runEndingFailure)
        {
            var failure = runEndingFailure switch
            {
                RunEndingFailure.TransportLevelError => Wrapped(new TestDbException("A transport-level error has occurred when receiving results from the server.")),
                RunEndingFailure.DiskFull => Wrapped(new PostgresException("could not extend file: No space left on device", "ERROR", "ERROR", PostgresErrorCodes.DiskFull)),
                RunEndingFailure.AdminShutdown => Wrapped(new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown)),
                RunEndingFailure.DatabaseStartingUp => Wrapped(new PostgresException("the database system is starting up", "FATAL", "FATAL", PostgresErrorCodes.CannotConnectNow)),
                RunEndingFailure.ConnectionFailure => Wrapped(new PostgresException("connection failure", "FATAL", "FATAL", PostgresErrorCodes.ConnectionFailure)),
                RunEndingFailure.LostConnection => Wrapped(new NpgsqlException("Exception while reading from stream", new IOException("Unable to read data from the transport connection."))),
                RunEndingFailure.WrappedCancellation => new DatabaseConnectionException("Database operation did not complete within the allowed time of 30 seconds.", new OperationCanceledException()),
                RunEndingFailure.NonDatabaseException => new Exception("A failure that is not the database's."),
                RunEndingFailure.NonDatabaseExceptionWrapped => Wrapped(new Exception("A failure that is not the database's.")),
                _ => throw new ArgumentOutOfRangeException(nameof(runEndingFailure))
            };
            var run = new Run(new() { [FirstTable.Statement] = () => failure });

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => run.TablesAsync(FirstTable, SecondTable));

            Assert.Same(failure, thrown);
            Assert.Equal([FirstTable.Statement], run.Statements);
            Assert.Equal(0, run.Failures.FailedTables);
            Assert.Equal(0, run.Failures.LockTimeoutCount);
            Assert.Empty(run.TableFailures);
        }

        /// <summary>
        /// A cancellation of a statement the database had begun - an <see cref="OperationCanceledException"/> whose inner
        /// exception is a provider's exception, wrapped as BaseRepository wraps a cancellation - still ends the run: it is
        /// rethrown unchanged, no later table's statement is executed, nothing is counted, and nothing is logged through the
        /// table-failure log. Only the classifier's cancellation rule ends it: the chain holds a <see cref="DbException"/>,
        /// no message reports a timeout or a connection problem, and there is no SQLSTATE or SqlError, so without that rule
        /// it would be a refusal of the one statement. (<see cref="RunEndingFailure.WrappedCancellation"/> has no
        /// <see cref="DbException"/> in its chain, so the classifier's first rule ends it anyway.) It passes with or without
        /// the per-table handling: it pins that a cancellation is never taken for one table's failure.
        /// </summary>
        [Fact]
        public async Task AWrappedCancellationOfADatabaseStatement_IsRethrown_AndNotCounted()
        {
            var failure = new DatabaseConnectionException("Database operation did not complete within the allowed time of 30 seconds.",
                new OperationCanceledException("The operation was canceled.", new TestDbException("Operation cancelled by user.")));
            var run = new Run(new() { [FirstTable.Statement] = () => failure });

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => run.TablesAsync(FirstTable, SecondTable));

            Assert.Same(failure, thrown);
            Assert.Equal([FirstTable.Statement], run.Statements);
            Assert.Equal(0, run.Failures.FailedTables);
            Assert.Equal(0, run.Failures.LockTimeoutCount);
            Assert.Empty(run.TableFailures);
        }

        /// <summary>
        /// A bare cancellation, and the adapter's unreachable-database exception, still propagate unchanged, as before.
        /// </summary>
        [Fact]
        public async Task ABareCancellation_OrAnUnreachableDatabase_StillPropagates()
        {
            var cancelled = new Run(new() { [FirstTable.Statement] = () => new OperationCanceledException() });
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.TablesAsync(FirstTable, SecondTable));
            Assert.Equal([FirstTable.Statement], cancelled.Statements);
            Assert.Empty(cancelled.TableFailures);

            var unreachable = new Run(new() { [FirstTable.Statement] = () => new AdapterDatabaseConnectionException("The adapter database could not be reached.") });
            await Assert.ThrowsAsync<AdapterDatabaseConnectionException>(() => unreachable.TablesAsync(FirstTable, SecondTable));
            Assert.Equal([FirstTable.Statement], unreachable.Statements);
            Assert.Empty(unreachable.TableFailures);
        }
    }
}
