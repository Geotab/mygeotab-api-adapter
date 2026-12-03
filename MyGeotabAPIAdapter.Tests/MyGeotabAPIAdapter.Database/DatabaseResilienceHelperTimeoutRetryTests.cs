using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Npgsql;
using Polly;
using Polly.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// How a command that times out on a unit of work's transaction is retried: not by its command wrap, but by the
    /// transaction policy, which retries the whole unit of work and allows its commands longer on each such retry, up to a
    /// limit; and how a command anywhere else is still retried by its wrap. Each case counts attempts and reads the timeouts
    /// the command wrap allows from its Context; none measures time. So the cases replace Polly's clock with one that doesn't
    /// wait.
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class DatabaseResilienceHelperTimeoutRetryTests : IDisposable
    {
        const int InitialTimeoutSeconds = 30;
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        public DatabaseResilienceHelperTimeoutRetryTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        // BaseRepository wraps every error in an exception whose own message matches nothing.
        static Exception Wrapped(Exception inner) => new DatabaseConnectionException("Exception encountered while attempting database operation.", inner);
        // What SqlClient reports for a command that ran out of time.
        static Exception SqlServerCommandTimeout() => Wrapped(new Exception("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding."));
        // What Npgsql reports for a command that ran out of time.
        static Exception PostgreSQLCommandTimeout() => Wrapped(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")));
        static Exception Deadlock() => Wrapped(new Exception("Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction."));
        // What SqlClient reports for a connection attempt that ran out of time; on its own, its text is that of a command timeout.
        static Exception SqlServerConnectTimeout() => new("Connection Timeout Expired.  The timeout period elapsed while attempting to consume the pre-login handshake acknowledgement.");
        // ConnectionProvider's wrapper around a connection attempt that timed out.
        static Exception ConnectionOpenTimeout() => new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", SqlServerConnectTimeout());

        /// <summary>
        /// A command as BaseRepository and the entity persister run one: through a command wrap, with a Context saying whether
        /// it runs on the unit of work's transaction. Records the timeout each attempt is allowed, and throws what
        /// <paramref name="failure"/> returns for it, if anything.
        /// </summary>
        sealed class Command(bool usesUnitOfWorkTransaction, Func<int, Exception> failure)
        {
            readonly Polly.Wrap.AsyncPolicyWrap wrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(InitialTimeoutSeconds, 10, TestLogger);
            public List<int> TimeoutsSeconds { get; } = new();

            public Task RunAsync() => wrap.ExecuteAsync(async context =>
            {
                TimeoutsSeconds.Add((int)((TimeSpan)context[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan]).TotalSeconds);
                await Task.Yield();
                var exception = failure(TimeoutsSeconds.Count);
                if (exception != null)
                {
                    throw exception;
                }
            }, DatabaseResilienceHelper.CreateDatabaseCommandContext(usesUnitOfWorkTransaction));
        }

        static async Task<(int Attempts, Exception Thrown)> ExecuteAsync(IAsyncPolicy policy, Func<int, Task> attempt, Context context = null)
        {
            var attempts = 0;
            try
            {
                await policy.ExecuteAsync(async _ =>
                {
                    attempts++;
                    await attempt(attempts);
                }, context ?? new Context());
                return (attempts, null);
            }
            catch (Exception ex)
            {
                return (attempts, ex);
            }
        }

        static int Extended(int retries) => Math.Min(InitialTimeoutSeconds + DatabaseResilienceHelper.TimeoutSecondsToAddOnEachCommandRetryAttempt * retries, DatabaseResilienceHelper.MaxTimeoutSeconds);

        [Fact]
        public async Task ACommandOnTheUnitOfWorkTransaction_IsAttemptedOnce_AndTheTransactionIsRetried_WithALongerTimeout()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call <= 2 ? PostgreSQLCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Null(thrown);
            Assert.Equal(3, attempts);
            Assert.Equal(new[] { Extended(0), Extended(1), Extended(2) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task EveryCommandOnTheUnitOfWorkTransaction_IsAllowedTheLongerTimeout()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var fastCommand = new Command(true, _ => null);
            var slowCommand = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, async _ =>
            {
                await fastCommand.RunAsync();
                await slowCommand.RunAsync();
            });

            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0), Extended(1) }, fastCommand.TimeoutsSeconds);
            Assert.Equal(new[] { Extended(0), Extended(1) }, slowCommand.TimeoutsSeconds);
        }

        [Fact]
        public async Task ACommandThatKeepsTimingOut_EndsTheExecutionAfterTheCap_Marked()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, _ => SqlServerCommandTimeout());

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutRetries + 1, attempts);
            Assert.NotNull(thrown);
            Assert.Contains("Execution Timeout Expired", thrown.Message);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
            Assert.Equal(Enumerable.Range(0, DatabaseResilienceHelper.MaxTimeoutRetries + 1).Select(Extended), command.TimeoutsSeconds);
        }

        [Fact]
        public async Task TheTimeoutNeverExceedsTheMaximum()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var wrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(600, 10, TestLogger);
            var timeouts = new List<int>();

            await ExecuteAsync(policy, _ => wrap.ExecuteAsync(async context =>
            {
                timeouts.Add((int)((TimeSpan)context[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan]).TotalSeconds);
                await Task.Yield();
                throw SqlServerCommandTimeout();
            }, DatabaseResilienceHelper.CreateDatabaseCommandContext(true)));

            Assert.Equal(new[] { 600, 900, 1200, 1500, 1800, 2100, 2400, 2700, 3000, 3300, 3600 }, timeouts);
        }

        [Fact]
        public async Task AFailureToOpenAConnection_IsNotACommandTimeout_AndIsRetriedPastTheCap()
        {
            // A database that stays unreachable must still be retried for as long as it takes.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var failingAttempts = DatabaseResilienceHelper.MaxTimeoutRetries + 5;

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                await Task.Yield();
                if (attempt <= failingAttempts)
                {
                    throw ConnectionOpenTimeout();
                }
            });

            Assert.Null(thrown);
            Assert.Equal(failingAttempts + 1, attempts);
        }

        public static TheoryData<string> ConnectionOpenWrappers => new()
        {
            "An exception occurred while attempting to get an open database connection.",
            "An exception occurred while attempting to get an open PostgreSQL database connection.",
            "An exception occurred while attempting to get an open SQL Server database connection."
        };

        [Theory]
        [MemberData(nameof(ConnectionOpenWrappers))]
        public void AConnectionAttemptThatTimedOut_IsNotACommandTimeout_InAnyOfConnectionProvidersWrappers(string wrapperMessage)
        {
            // The connection attempt's own text reports a timeout; only the wrapper says it is not a command's.
            Assert.True(DatabaseResilienceHelper.IsCommandTimeout(SqlServerConnectTimeout()));
            Assert.True(DatabaseResilienceHelper.IsCommandTimeout(new NpgsqlException("Timeout during connection attempt")));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(new DatabaseConnectionException(wrapperMessage, SqlServerConnectTimeout())));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(new DatabaseConnectionException(wrapperMessage, new NpgsqlException("Timeout during connection attempt"))));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(Wrapped(new AggregateException(new DatabaseConnectionException(wrapperMessage, SqlServerConnectTimeout())))));
        }

        public static TheoryData<string> TimeoutsThatAreNotCommandTimeouts => new()
        {
            "PostgreSQL idle session timeout",
            "PostgreSQL idle-in-transaction timeout",
            "SqlClient transport-level error",
            "connection open timeout through Wait()",
            "commit that timed out"
        };

        // UnitOfWork marks a commit's failure; UnitOfWorkTests shows that it does.
        static Exception CommitTimeout()
        {
            var commitTimeout = new Exception("Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding.");
            commitTimeout.Data[UnitOfWork.CommitFailureDataKey] = true;
            return commitTimeout;
        }

        static Exception TimeoutThatIsNotACommandTimeout(string shape) => shape switch
        {
            "PostgreSQL idle session timeout" => Wrapped(new PostgresException("terminating connection due to idle-session timeout", "FATAL", "FATAL", PostgresErrorCodes.IdleSessionTimeout)),
            "PostgreSQL idle-in-transaction timeout" => Wrapped(new PostgresException("terminating connection due to idle-in-transaction timeout", "FATAL", "FATAL", "25P03")),
            "SqlClient transport-level error" => Wrapped(new Exception("A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - The semaphore timeout period has expired.)")),
            "connection open timeout through Wait()" => new AggregateException(ConnectionOpenTimeout()),
            "commit that timed out" => CommitTimeout(),
            // SqlClient's lost connection reports no timeout at all.
            "SqlClient lost connection" => Wrapped(new Exception("A transport-level error has occurred when sending the request to the server. (provider: Session Provider, error: 19 - Physical connection is not usable)")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        [Theory]
        [MemberData(nameof(TimeoutsThatAreNotCommandTimeouts))]
        [InlineData("SqlClient lost connection")]
        public void AFailureThatReportsATimeout_ButIsNotACommandTimeout(string shape)
        {
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(TimeoutThatIsNotACommandTimeout(shape)));
        }

        // The shapes of TimeoutsThatAreNotCommandTimeouts that are neither a command timeout nor a lost connection: the transaction
        // policy counts them against no limit, so it retries them for as long as they last.
        public static TheoryData<string> TimeoutsThatAreNeitherCommandTimeoutsNorLostConnections => new()
        {
            "connection open timeout through Wait()",
            "commit that timed out"
        };

        [Theory]
        [MemberData(nameof(TimeoutsThatAreNeitherCommandTimeoutsNorLostConnections))]
        public async Task AFailureThatReportsATimeout_ButIsNeitherACommandTimeoutNorALostConnection_IsRetriedPastTheCap(string shape)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var failingAttempts = DatabaseResilienceHelper.MaxTimeoutRetries + 5;

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                await Task.Yield();
                if (attempt <= failingAttempts)
                {
                    throw TimeoutThatIsNotACommandTimeout(shape);
                }
            });

            Assert.Null(thrown);
            Assert.Equal(failingAttempts + 1, attempts);
        }

        // The shapes that report a timeout, or a lost connection, but are not command timeouts, and are lost connections: the
        // timeout cap doesn't count them, but the cap on consecutive lost connections does.
        public static TheoryData<string> LostConnectionsThatAreNotCommandTimeouts => new()
        {
            "PostgreSQL idle session timeout",
            "PostgreSQL idle-in-transaction timeout",
            "SqlClient transport-level error",
            "SqlClient lost connection"
        };

        [Theory]
        [MemberData(nameof(LostConnectionsThatAreNotCommandTimeouts))]
        public async Task ALostConnection_IsNotCountedAsACommandTimeout_SoTheTimeoutCapDoesNotStopIt_ButTheLostConnectionCapDoes(string shape)
        {
            // Before there was a cap on lost connections, these were retried for as long as they lasted. They still don't count
            // as command timeouts: what ends them is the cap on consecutive lost connections, and the failure is marked as that.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                await Task.Yield();
                throw TimeoutThatIsNotACommandTimeout(shape);
            });

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
            Assert.False(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        [Theory]
        [MemberData(nameof(LostConnectionsThatAreNotCommandTimeouts))]
        public async Task ALostConnection_IsRetriedPastTheTimeoutCap_WhenFailedConnectionAttemptsComeBetween(string shape)
        {
            // An outage that starts with the connection in flight being lost, and goes on with attempts that fail to open one: each
            // failed open resets the count of lost connections, and none of it counts against the timeout cap.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var failingAttempts = DatabaseResilienceHelper.MaxTimeoutRetries + 5;

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                await Task.Yield();
                if (attempt <= failingAttempts)
                {
                    throw attempt % 2 == 1 ? TimeoutThatIsNotACommandTimeout(shape) : ConnectionOpenTimeout();
                }
            });

            Assert.Null(thrown);
            Assert.Equal(failingAttempts + 1, attempts);
        }

        public static TheoryData<string> CommandTimeouts => new()
        {
            "SqlClient command timeout",
            "Npgsql command timeout",
            "rollback after a COPY timeout broke the connection",
            "SQL Server memory grant timeout",
            "SQL Server lock timeout",
            "PostgreSQL statement timeout",
            "PostgreSQL lock timeout"
        };

        static Exception CommandTimeoutShape(string shape) => shape switch
        {
            "SqlClient command timeout" => SqlServerCommandTimeout(),
            "Npgsql command timeout" => PostgreSQLCommandTimeout(),
            "rollback after a COPY timeout broke the connection" => new ObjectDisposedException("NpgsqlTransaction", new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))),
            "SQL Server memory grant timeout" => Wrapped(new Exception("A timeout occurred while waiting for memory resources to execute the query in resource pool 'default' (2). Rerun the query.")),
            "SQL Server lock timeout" => Wrapped(new Exception("Lock request time out period exceeded.")),
            "PostgreSQL statement timeout" => Wrapped(new Exception("57014: canceling statement due to statement timeout")),
            "PostgreSQL lock timeout" => Wrapped(new Exception("55P03: canceling statement due to lock timeout")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        [Theory]
        [MemberData(nameof(CommandTimeouts))]
        public async Task ACommandTimeout_IsCounted_AndEndsTheExecutionAfterTheCap(string shape)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);

            Assert.True(DatabaseResilienceHelper.IsCommandTimeout(CommandTimeoutShape(shape)));
            var (attempts, thrown) = await ExecuteAsync(policy, async _ =>
            {
                await Task.Yield();
                throw CommandTimeoutShape(shape);
            });

            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        // What SqlClient's rollback throws after a timeout broke the connection: it replaces the timeout, and nests nothing. It
        // reports the transaction as completed, or the lost connection itself.
        static Exception SqlServerRollbackFailure(string kind) => kind switch
        {
            "transaction completed" => new InvalidOperationException("This SqlTransaction has completed; it is no longer usable."),
            "transport-level error" => new Exception("A transport-level error has occurred when sending the request to the server. (provider: Session Provider, error: 19 - Physical connection is not usable)"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        [Theory]
        [InlineData("transaction completed")]
        [InlineData("transport-level error")]
        public async Task ACommandTimeout_ThatTheRollbackReplaces_IsStillCounted_AndExtendsTheTimeout(string rollbackFailure)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, async _ =>
            {
                try
                {
                    await command.RunAsync();
                }
                catch (Exception)
                {
                    // As a service does: it rolls the unit of work back, and the rollback fails.
                    throw SqlServerRollbackFailure(rollbackFailure);
                }
            });

            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(SqlServerRollbackFailure(rollbackFailure)));
            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0), Extended(1) }, command.TimeoutsSeconds);
        }

        [Theory]
        [InlineData("transaction completed")]
        [InlineData("transport-level error")]
        public async Task ACommandTimeout_ThatTheRollbackReplaces_EndsTheExecutionAfterTheCap_Marked(string rollbackFailure)
        {
            // A limit well above the cap, so that a regression fails in 100 attempts rather than a million.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 100);
            var command = new Command(true, _ => SqlServerCommandTimeout());

            var (attempts, thrown) = await ExecuteAsync(policy, async _ =>
            {
                try
                {
                    await command.RunAsync();
                }
                catch (Exception)
                {
                    throw SqlServerRollbackFailure(rollbackFailure);
                }
            });

            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        [Fact]
        public async Task ACommandTimeoutInOneAttempt_IsNotCountedForTheNextAttemptsFailure()
        {
            // The record of a timeout belongs to its attempt: a deadlock in the next one is retried without extending the timeout.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call switch { 1 => SqlServerCommandTimeout(), 2 => Deadlock(), _ => null });

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Null(thrown);
            Assert.Equal(3, attempts);
            Assert.Equal(new[] { Extended(0), Extended(1), Extended(1) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task ACommandTimeoutThatTheActionHandled_IsNotCounted_WhenTheCommitThenFails()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                try
                {
                    await command.RunAsync();
                }
                catch (Exception)
                {
                    // Carries on, as code that treats the command as optional would.
                }
                if (attempt == 1)
                {
                    throw CommitTimeout();
                }
            });

            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0), Extended(0) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task ARecordedTimeoutThatWasNotCounted_DoesNotCarryIntoTheNextAttempt()
        {
            // Attempt 1: a handled timeout, then a commit failure, which is not counted. Attempt 2: a deadlock, which must not be
            // counted on the strength of attempt 1's timeout.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, async attempt =>
            {
                try
                {
                    await command.RunAsync();
                }
                catch (Exception)
                {
                    // Carries on, as code that treats the command as optional would.
                }
                if (attempt == 1)
                {
                    throw CommitTimeout();
                }
                if (attempt == 2)
                {
                    throw Deadlock();
                }
            });

            Assert.Null(thrown);
            Assert.Equal(3, attempts);
            Assert.Equal(new[] { Extended(0), Extended(0), Extended(0) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task ADeadlock_IsRetried_WithoutExtendingTheTimeout()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(true, call => call == 1 ? Deadlock() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0), Extended(0) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task ACommandOnAStandaloneConnection_IsStillRetriedByItsWrap_WithinAnExecution()
        {
            // A standalone command runs in a transaction of its own, which a timeout leaves nothing of: its wrap retries it.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var command = new Command(false, call => call <= 2 ? SqlServerCommandTimeout() : null);

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Null(thrown);
            Assert.Equal(1, attempts);
            Assert.Equal(new[] { Extended(0), Extended(1), Extended(2) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task ACommandOnAStandaloneConnection_DoesNotGetTheExecutionsLongerTimeout()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var transactionalCommand = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);
            var standaloneCommand = new Command(false, _ => null);

            var (attempts, thrown) = await ExecuteAsync(policy, async _ =>
            {
                await standaloneCommand.RunAsync();
                await transactionalCommand.RunAsync();
            });

            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0), Extended(0) }, standaloneCommand.TimeoutsSeconds);
        }

        [Fact]
        public async Task ACommandOnAUnitOfWorkTransaction_OutsideTheTransactionPolicy_IsStillRetriedByItsWrap()
        {
            // Code that runs a unit of work without the transaction policy keeps the wrap's retry: nothing else would retry it.
            var command = new Command(true, call => call <= 2 ? SqlServerCommandTimeout() : null);

            var thrown = await Record.ExceptionAsync(command.RunAsync);

            Assert.Null(thrown);
            Assert.Equal(new[] { Extended(0), Extended(1), Extended(2) }, command.TimeoutsSeconds);
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_ACommandOnTheUnitOfWorkTransaction_IsAttemptedOnce_AndNotCounted()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);
            var command = new Command(true, _ => SqlServerCommandTimeout());

            var (attempts, thrown) = await ExecuteAsync(policy, _ => command.RunAsync());

            Assert.Equal(1, attempts);
            Assert.Equal(new[] { Extended(0) }, command.TimeoutsSeconds);
            Assert.NotNull(thrown);
            Assert.False(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        [Fact]
        public async Task ANestedExecution_StartsItsOwnCount_AndTheEnclosingOneKeepsItsOwn()
        {
            var outerPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var innerPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var outerCommand = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);
            var innerCommand = new Command(true, _ => null);

            var (attempts, thrown) = await ExecuteAsync(outerPolicy, async attempt =>
            {
                if (attempt == 2)
                {
                    await ExecuteAsync(innerPolicy, _ => innerCommand.RunAsync());
                }
                await outerCommand.RunAsync();
            });

            Assert.Null(thrown);
            Assert.Equal(2, attempts);
            Assert.Equal(new[] { Extended(0) }, innerCommand.TimeoutsSeconds);
            Assert.Equal(new[] { Extended(0), Extended(1) }, outerCommand.TimeoutsSeconds);
        }

        [Fact]
        public async Task AnExecutionThatExhaustedItsTimeoutRetries_IsNotRetriedByAnEnclosingOne()
        {
            var outerPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var innerPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var innerCommand = new Command(true, _ => SqlServerCommandTimeout());

            var (attempts, thrown) = await ExecuteAsync(outerPolicy, async _ =>
            {
                var (_, innerThrown) = await ExecuteAsync(innerPolicy, _ => innerCommand.RunAsync());
                // As a caller would, wrapped in an exception of its own.
                throw new Exception($"The inner action failed: {innerThrown.Message}", innerThrown);
            });

            Assert.Equal(1, attempts);
            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutRetries + 1, innerCommand.TimeoutsSeconds.Count);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        [Fact]
        public async Task AContextUsedForTwoExecutions_DoesNotCarryTheCountIntoTheSecond()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var sharedContext = new Context();
            var firstCommand = new Command(true, call => call == 1 ? SqlServerCommandTimeout() : null);
            var secondCommand = new Command(true, _ => null);

            await ExecuteAsync(policy, _ => firstCommand.RunAsync(), sharedContext);
            await ExecuteAsync(policy, _ => secondCommand.RunAsync(), sharedContext);

            Assert.Equal(new[] { Extended(0), Extended(1) }, firstCommand.TimeoutsSeconds);
            Assert.Equal(new[] { Extended(0) }, secondCommand.TimeoutsSeconds);
        }

        [Fact]
        public async Task GetCommandTimeoutSeconds_GivesCodeOutsideAWrapTheSameTimeout()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var seen = new List<(int Transactional, int Standalone)>();

            Assert.Equal(InitialTimeoutSeconds, DatabaseResilienceHelper.GetCommandTimeoutSeconds(InitialTimeoutSeconds, true));
            await ExecuteAsync(policy, async attempt =>
            {
                seen.Add((DatabaseResilienceHelper.GetCommandTimeoutSeconds(InitialTimeoutSeconds, true), DatabaseResilienceHelper.GetCommandTimeoutSeconds(InitialTimeoutSeconds, false)));
                await Task.Yield();
                if (attempt <= 2)
                {
                    throw SqlServerCommandTimeout();
                }
            });

            Assert.Equal(new[] { (Extended(0), Extended(0)), (Extended(1), Extended(0)), (Extended(2), Extended(0)) }, seen);
            Assert.Equal(DatabaseResilienceHelper.MaxTimeoutSeconds, DatabaseResilienceHelper.GetCommandTimeoutSeconds(DatabaseResilienceHelper.MaxTimeoutSeconds + 1, true));
        }
    }
}
