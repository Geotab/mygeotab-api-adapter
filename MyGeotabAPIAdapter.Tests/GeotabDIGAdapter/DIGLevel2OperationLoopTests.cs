using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Exceptions;
using NLog;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's Level 2 operations loop, <see cref="DigMaintenanceService.RunLevel2OperationsCoreAsync"/>,
    /// without a database: a stand-in executes each statement, failing the ones a test chooses with the exception it chooses,
    /// wrapped as BaseRepository wraps what a command throws. One index whose statement the database refuses used to fail the
    /// whole run - the operations after it were not run, the online phase was skipped after a failed offline operation, and
    /// the run was recorded as failed. Now such a failure is logged and counted and the loop goes on; a lock timeout passes
    /// over the rest of its table, and a second lock timeout in the run ends it; a failure that isn't the one statement's
    /// ends the run as before. The DIG database tests run the same loop against refusals from a real database.
    /// </summary>
    public class DIGLevel2OperationLoopTests
    {
        static readonly Logger TestLogger = LogManager.GetLogger(typeof(DIGLevel2OperationLoopTests).FullName);

        sealed class TestDbException(string message) : DbException(message)
        {
        }

        static Exception Wrapped(Exception inner) => new DatabaseConnectionException("Exception encountered while attempting database operation.", inner);

        static Exception Refusal() => Wrapped(new PostgresException("maintenance refused by a test function", "ERROR", "ERROR", PostgresErrorCodes.RaiseException));

        static Exception LockTimeout() => Wrapped(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable));

        /// <summary>
        /// A stand-in for the statements, and for the loop's two failure logs: records each statement executed and each
        /// failure logged.
        /// </summary>
        sealed class Run
        {
            readonly Dictionary<string, Func<Exception>> failures;

            public Run(Dictionary<string, Func<Exception>> failures = null)
            {
                this.failures = failures ?? new Dictionary<string, Func<Exception>>();
            }

            public DigMaintenanceService.Level2Batch Batch { get; } = new() { StartTimeUtc = DateTime.UtcNow };
            public List<string> Statements { get; } = new();
            public List<string> IndexOperationFailures { get; } = new();
            public List<Exception> RunEndingFailures { get; } = new();

            public Task PhaseAsync(params DigMaintenanceService.Level2Operation[] operations)
            {
                return DigMaintenanceService.RunLevel2OperationsCoreAsync(Batch, operations.ToList(), "test operation(s)", statement =>
                {
                    Statements.Add(statement);
                    return failures.TryGetValue(statement, out var failure) ? Task.FromException<TimeSpan>(failure()) : Task.FromResult(TimeSpan.FromSeconds(1));
                }, TestLogger, (_, message) => IndexOperationFailures.Add(message), RunEndingFailures.Add, TestContext.Current.CancellationToken);
            }
        }

        static DigMaintenanceService.Level2Operation Operation(string table, string index, bool offline = true) => new()
        {
            Statement = $"REINDEX INDEX \"gda\".\"{index}\";",
            StartMessage = $"Reindexing index gda.{index}.",
            DoneMessage = duration => $"Reindexed index gda.{index} in {duration.TotalSeconds} seconds.",
            RequiresPause = offline,
            TallyKey = "reindexed",
            SchemaName = "gda",
            TableName = table,
            Description = $"reindex index gda.{index} on table gda.{table}"
        };

        static readonly DigMaintenanceService.Level2Operation FirstTablesIndex = Operation("TableA", "IX_A_1");
        static readonly DigMaintenanceService.Level2Operation FirstTablesOtherIndex = Operation("TableA", "IX_A_2");
        static readonly DigMaintenanceService.Level2Operation SecondTablesIndex = Operation("TableB", "IX_B_1");
        static readonly DigMaintenanceService.Level2Operation ThirdTablesIndex = Operation("TableC", "IX_C_1");
        static readonly DigMaintenanceService.Level2Operation OnlineIndex = Operation("TableD", "IX_D_1", offline: false);
        static readonly DigMaintenanceService.Level2Operation OtherOnlineIndex = Operation("TableE", "IX_E_1", offline: false);

        /// <summary>
        /// A refused offline operation is logged and counted, and the phase goes on to the next operation; the run is not
        /// failed.
        /// </summary>
        [Fact]
        public async Task ARefusedOperation_IsCountedAndLogged_AndThePhaseGoesOn()
        {
            var run = new Run(new() { [FirstTablesIndex.Statement] = Refusal });

            await run.PhaseAsync(FirstTablesIndex, SecondTablesIndex);

            Assert.Equal([FirstTablesIndex.Statement, SecondTablesIndex.Statement], run.Statements);
            Assert.False(run.Batch.Failed);
            Assert.Equal(1, run.Batch.FailedOperations);
            Assert.Equal(1, run.Batch.Maintained);
            Assert.Empty(run.RunEndingFailures);
            var logged = Assert.Single(run.IndexOperationFailures);
            Assert.Contains(FirstTablesIndex.Description, logged, StringComparison.Ordinal);
            Assert.Contains("maintenance refused by a test function", logged, StringComparison.Ordinal);
            Assert.Contains("the run goes on to the next index", logged, StringComparison.Ordinal);
        }

        /// <summary>
        /// After a refused offline operation the online phase still runs, and a refused online operation doesn't stop the
        /// online phase either.
        /// </summary>
        [Fact]
        public async Task TheOnlinePhase_RunsAfterARefusedOfflineOperation_AndGoesOnPastARefusedOnlineOperation()
        {
            var run = new Run(new() { [FirstTablesIndex.Statement] = Refusal, [OnlineIndex.Statement] = Refusal });

            await run.PhaseAsync(FirstTablesIndex);
            await run.PhaseAsync(OnlineIndex, OtherOnlineIndex);

            Assert.Equal([FirstTablesIndex.Statement, OnlineIndex.Statement, OtherOnlineIndex.Statement], run.Statements);
            Assert.False(run.Batch.Failed);
            Assert.Equal(2, run.Batch.FailedOperations);
            Assert.Equal(1, run.Batch.Maintained);
            Assert.Empty(run.RunEndingFailures);
        }

        /// <summary>
        /// A lock timeout passes over the rest of its table for the run - in later phases too - with no statement, counts as
        /// one failed operation, and the loop goes on to another table.
        /// </summary>
        [Fact]
        public async Task ALockTimeout_PassesOverItsTablesOtherOperations_AndTheLoopGoesOn()
        {
            var run = new Run(new() { [FirstTablesIndex.Statement] = LockTimeout });
            var firstTablesOnlineIndex = Operation("TableA", "IX_A_3", offline: false);

            await run.PhaseAsync(FirstTablesIndex, FirstTablesOtherIndex, SecondTablesIndex);
            await run.PhaseAsync(firstTablesOnlineIndex, OnlineIndex);

            Assert.Equal([FirstTablesIndex.Statement, SecondTablesIndex.Statement, OnlineIndex.Statement], run.Statements);
            Assert.False(run.Batch.Failed);
            Assert.Equal(1, run.Batch.FailedOperations);
            Assert.Equal([("gda", "TableA")], run.Batch.LockSkippedTables);
            var logged = Assert.Single(run.IndexOperationFailures);
            Assert.Contains("the table's other indexes are passed over for the rest of this run", logged, StringComparison.Ordinal);
            Assert.Empty(run.RunEndingFailures);
        }

        /// <summary>
        /// A second lock timeout in the run ends it: an Error line says so, the failure is logged as one that ends the run,
        /// the run is failed, no later operation runs, and the online phase is skipped.
        /// </summary>
        [Fact]
        public async Task ASecondLockTimeout_EndsTheRun()
        {
            var run = new Run(new() { [FirstTablesIndex.Statement] = LockTimeout, [SecondTablesIndex.Statement] = LockTimeout });
            using var capture = new LogLineCapture(typeof(DIGLevel2OperationLoopTests));

            await run.PhaseAsync(FirstTablesIndex, SecondTablesIndex, ThirdTablesIndex);
            await run.PhaseAsync(OnlineIndex);

            Assert.Equal([FirstTablesIndex.Statement, SecondTablesIndex.Statement], run.Statements);
            Assert.True(run.Batch.Failed);
            Assert.Single(run.RunEndingFailures);
            Assert.Contains(capture.Lines, line => line.StartsWith("ERROR|", StringComparison.Ordinal) && line.Contains(SecondTablesIndex.Description, StringComparison.Ordinal) && line.Contains("second lock timeout in this run, which ends the run", StringComparison.Ordinal));
        }

        /// <summary>
        /// A failure that isn't the one statement's ends the run as it always has: logged as such, the run failed, no later
        /// operation run, and the online phase skipped. A statement timeout, Npgsql's own command timeout, a database-wide
        /// error, a lost connection, a wrapped cancellation and a non-database exception are each such a failure. A timeout
        /// fails only its table in Level 1, but still ends a Level 2 run.
        /// </summary>
        [Theory]
        [InlineData("statement timeout")]
        [InlineData("npgsql command timeout")]
        [InlineData("disk full")]
        [InlineData("transport-level error")]
        [InlineData("wrapped cancellation")]
        [InlineData("non-database exception")]
        public async Task ARunEndingFailure_EndsTheRun_AsBefore(string kind)
        {
            Func<Exception> failure = kind switch
            {
                "statement timeout" => () => Wrapped(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled)),
                "npgsql command timeout" => () => Wrapped(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))),
                "disk full" => () => Wrapped(new PostgresException("could not extend file: No space left on device", "ERROR", "ERROR", PostgresErrorCodes.DiskFull)),
                "transport-level error" => () => Wrapped(new TestDbException("A transport-level error has occurred when receiving results from the server.")),
                "wrapped cancellation" => () => new DatabaseConnectionException("Database operation did not complete within the allowed time of 30 seconds.", new OperationCanceledException()),
                _ => () => new Exception("A failure that is not the database's.")
            };
            var run = new Run(new() { [FirstTablesIndex.Statement] = failure });

            await run.PhaseAsync(FirstTablesIndex, SecondTablesIndex);
            await run.PhaseAsync(OnlineIndex);

            Assert.Equal([FirstTablesIndex.Statement], run.Statements);
            Assert.True(run.Batch.Failed);
            Assert.Single(run.RunEndingFailures);
            Assert.Empty(run.IndexOperationFailures);
            Assert.Equal(0, run.Batch.FailedOperations);
        }

        /// <summary>
        /// A bare cancellation, and the adapter's unreachable-database exception, still propagate out of the loop, as before.
        /// </summary>
        [Fact]
        public async Task ABareCancellation_OrAnUnreachableDatabase_StillPropagates()
        {
            var cancelled = new Run(new() { [FirstTablesIndex.Statement] = () => new OperationCanceledException() });
            await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.PhaseAsync(FirstTablesIndex, SecondTablesIndex));
            Assert.Equal([FirstTablesIndex.Statement], cancelled.Statements);

            var unreachable = new Run(new() { [FirstTablesIndex.Statement] = () => new AdapterDatabaseConnectionException("The adapter database could not be reached.") });
            await Assert.ThrowsAsync<AdapterDatabaseConnectionException>(() => unreachable.PhaseAsync(FirstTablesIndex, SecondTablesIndex));
            Assert.Equal([FirstTablesIndex.Statement], unreachable.Statements);
        }

        /// <summary>
        /// The warning for a run whose maintenance window closed before any index was maintained says how many index
        /// operations failed before then, and says nothing of failures when none did.
        /// </summary>
        [Fact]
        public void TheWindowClosedWarning_SaysHowManyIndexOperationsFailed_OnlyWhenSomeDid()
        {
            var stopTimeUtc = new DateTime(2026, 1, 2, 3, 4, 0, DateTimeKind.Utc);
            var withFailures = new DigMaintenanceService.Level2Batch { StartTimeUtc = stopTimeUtc.AddMinutes(-30), StopTimeUtc = stopTimeUtc, StoppedByWindow = true, FailedOperations = 2 };
            var withoutFailures = new DigMaintenanceService.Level2Batch { StartTimeUtc = stopTimeUtc.AddMinutes(-30), StopTimeUtc = stopTimeUtc, StoppedByWindow = true };

            var messageWithFailures = DigMaintenanceService.Level2StoppedByWindowMessage(withFailures, TimeSpan.FromMinutes(30));
            var messageWithoutFailures = DigMaintenanceService.Level2StoppedByWindowMessage(withoutFailures, TimeSpan.FromMinutes(30));

            // The message formats the window's end in the current culture, as the service always has, so the expected text is built the same way: a
            // culture whose calendar or time separator differs would otherwise fail a hard-coded date.
            var windowEnd = $"{stopTimeUtc:yyyy-MM-dd HH:mm}";
            Assert.Equal($"Level 2 database maintenance stopped before maintaining any index, because its maintenance window ended at {windowEnd} UTC. 2 index operation(s) failed before then; see the errors above. Nothing has been recorded, so it will run in the next window. If this happens in every window, finding the indexes to maintain takes longer than the window: lengthen the window. Duration: 00:30:00", messageWithFailures);
            Assert.Equal($"Level 2 database maintenance stopped before maintaining any index, because its maintenance window ended at {windowEnd} UTC. Nothing has been recorded, so it will run in the next window. If this happens in every window, finding the indexes to maintain takes longer than the window: lengthen the window. Duration: 00:30:00", messageWithoutFailures);
        }
    }
}
