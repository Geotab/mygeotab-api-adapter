using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Npgsql;
using Polly;
using Polly.Utilities;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The retry policies that bound database maintenance statements, and the transaction policy's handling of partial commit
    /// failures and of lost PostgreSQL connections. Each case counts how many times a delegate is attempted, and reads the
    /// timeouts the command policy allows from its Context; none measures time. So the cases replace Polly's clock with one
    /// that doesn't wait, and the policies' backoff - a couple of seconds for a first retry - costs nothing.
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class DatabaseResilienceHelperTests : IDisposable
    {
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        public DatabaseResilienceHelperTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        // The shapes the maintenance statements actually fail with. BaseRepository wraps every error in an exception whose own message
        // matches nothing, so each policy has to find the cause in the inner exception.
        static Exception Wrapped(string innerMessage) => new("Exception encountered while attempting database operation.", new Exception(innerMessage));
        static Exception StatementTimeout() => Wrapped("57014: canceling statement due to statement timeout");
        static Exception LockTimeout() => Wrapped("55P03: canceling statement due to lock timeout");
        static Exception ExecutionTimeoutExpired() => Wrapped("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding.");
        static Exception Deadlock() => Wrapped("Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction.");
        static Exception PostgreSQLDeadlock() => Wrapped("40P01: deadlock detected");

        // ConnectionProvider's three wrappers for a failure to open a connection, each around an open that timed out. Under
        // retryTimeouts: false the inner "timeout" no longer matches, so the wrapper's own text is all that can.
        static Exception OpenFailed(string wrapperMessage) => new(wrapperMessage, new Exception(
            "Connection Timeout Expired. The timeout period elapsed while attempting to consume the pre-login handshake acknowledgement."));

        [Theory]
        [InlineData("An exception occurred while attempting to get an open database connection.")]
        [InlineData("An exception occurred while attempting to get an open PostgreSQL database connection.")]
        [InlineData("An exception occurred while attempting to get an open SQL Server database connection.")]
        public async Task WithTimeoutsNotRetried_AConnectionOpenTimeoutIsStillRetried_ForEveryProvider(string wrapperMessage)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? OpenFailed(wrapperMessage) : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        static async Task<(int Attempts, Exception Thrown)> ExecuteFailingAsync(IAsyncPolicy policy, Func<int, Exception> failureOnAttempt)
        {
            var attempts = 0;
            try
            {
                await policy.ExecuteAsync(async _ =>
                {
                    attempts++;
                    await Task.Yield();
                    var failure = failureOnAttempt(attempts);
                    if (failure != null)
                    {
                        throw failure;
                    }
                }, new Context());
                return (attempts, null);
            }
            catch (Exception ex)
            {
                return (attempts, ex);
            }
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_AStatementTimeoutIsAttemptedOnce()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, _ => StatementTimeout());

            Assert.Equal(1, attempts);
            Assert.NotNull(thrown);
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_ALockTimeoutIsAttemptedOnce()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, _ => LockTimeout());

            Assert.Equal(1, attempts);
            Assert.NotNull(thrown);
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_ASqlServerCommandTimeoutIsAttemptedOnce()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, _ => ExecutionTimeoutExpired());

            Assert.Equal(1, attempts);
            Assert.NotNull(thrown);
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_ADeadlockIsStillRetried()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? Deadlock() : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task WithTimeoutsNotRetried_APostgreSQLDeadlockIsStillRetried()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? PostgreSQLDeadlock() : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task ByDefault_APostgreSQLDeadlockIsRetried()
        {
            // PostgreSQL reports a deadlock as 40P01 "deadlock detected", which shares no text with SQL Server's
            // "chosen as the deadlock victim". Without a predicate of its own it is not retried at all.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? PostgreSQLDeadlock() : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task ByDefault_AStatementTimeoutIsStillRetried()
        {
            // The control: every other caller of the transaction policy keeps retrying a timeout.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? StatementTimeout() : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task ACommandWrapWithNoRetries_AttemptsATimedOutCommandOnce_AtTheWholeTimeout()
        {
            // What BaseRepository's single-attempt constructor builds for the maintenance statements.
            var wrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(DatabaseResilienceHelper.MaxTimeoutSeconds, 0, TestLogger);
            var attempts = 0;
            TimeSpan? commandTimeout = null;

            var thrown = await Record.ExceptionAsync(() => wrap.ExecuteAsync(async context =>
            {
                attempts++;
                commandTimeout = (TimeSpan)context[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan];
                await Task.Yield();
                throw new Exception("Timeout during reading attempt");
            }, new Context()));

            Assert.Equal(1, attempts);
            Assert.Equal(TimeSpan.FromSeconds(DatabaseResilienceHelper.MaxTimeoutSeconds), commandTimeout);
            Assert.NotNull(thrown);
        }

        [Fact]
        public async Task ACommandWrapWithRetries_RetriesATimedOutCommand_WithALongerTimeout()
        {
            // The control: the wrap every other repository builds retries a timeout, allowing each attempt longer than the last.
            var wrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(600, 10, TestLogger);
            var timeouts = new System.Collections.Generic.List<TimeSpan>();

            var thrown = await Record.ExceptionAsync(() => wrap.ExecuteAsync(async context =>
            {
                timeouts.Add((TimeSpan)context[DatabaseResilienceHelper.PollyContextKeyRetryAttemptTimeoutTimeSpan]);
                await Task.Yield();
                if (timeouts.Count == 1)
                {
                    throw new Exception("Timeout during reading attempt");
                }
            }, new Context()));

            Assert.Null(thrown);
            Assert.Equal(new[] { TimeSpan.FromSeconds(600), TimeSpan.FromSeconds(900) }, timeouts);
        }

        // Partial commit failures of shapes the transaction policy would otherwise retry: a deadlock or a timeout in the
        // failure's own message (SQL Server), a timeout in an inner exception (Npgsql), and the error SqlClient reports for a
        // transaction that can no longer be used.
        public static TheoryData<string, string> RetryableCommitFailures => new()
        {
            { "Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction.", null },
            { "Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding.", "The wait operation timed out." },
            { "Exception while reading from stream", "Timeout during reading attempt" },
            { "This SqlTransaction has completed; it is no longer usable.", null },
        };

        [Theory]
        [MemberData(nameof(RetryableCommitFailures))]
        public async Task APartialCommitFailure_IsNeverRetried_WhateverItsMessages(string message, string innerMessage)
        {
            // Retrying would repeat the work its unit of work had already committed.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);
            var partialCommitFailure = await PartialCommitFailures.CreateAsync(innerMessage == null ? new Exception(message) : new Exception(message, new Exception(innerMessage)));

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => partialCommitFailure);

            Assert.Equal(1, attempts);
            Assert.Same(partialCommitFailure, thrown);
        }

        [Fact]
        public async Task ByDefault_ATransactionThatCanNoLongerBeUsed_IsStillRetried_WhenNothingWasCommitted()
        {
            // The control: rolling back a SQL Server transaction whose connection was lost reports this, and the retry is safe
            // because nothing was committed.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.") : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        // How Npgsql 10 reports a connection lost part-way through a transaction, as a driver probe recorded it with the backend
        // ended by pg_terminate_backend: a write to the lost connection fails, and so does rolling back the transaction
        // afterwards, with an error that carries the write's as its inner exception.
        static NpgsqlException LostPostgreSQLConnection() => new("Exception while writing to stream",
            new IOException("Unable to write data to the transport connection: An existing connection was forcibly closed by the remote host..", new SocketException(10054)));

        // The shapes in which a lost PostgreSQL connection reaches the transaction policy: the failed command's or commit's own
        // error; BaseRepository's wrapper around it; the error from rolling back the transaction, which replaces it in the
        // services' catch blocks; the server's notice that it is ending the session, when that arrives first - by an
        // administrator's command, after another server process crashed, or on its idle session timeout; a read cut short by
        // the server closing the connection; and a connection attempt that failed at the socket.
        public static TheoryData<string> LostPostgreSQLConnectionShapes => new()
        {
            "failed command or commit",
            "wrapped by BaseRepository",
            "rollback after it",
            "session ended by the server",
            "server process crashed",
            "idle session ended",
            "read cut short",
            "connection attempt refused"
        };

        static Exception LostPostgreSQLConnectionShape(string shape) => shape switch
        {
            "failed command or commit" => LostPostgreSQLConnection(),
            "wrapped by BaseRepository" => new DatabaseConnectionException("Exception encountered while attempting database operation.", LostPostgreSQLConnection()),
            "rollback after it" => new ObjectDisposedException("NpgsqlTransaction", LostPostgreSQLConnection()),
            "session ended by the server" => new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown),
            "server process crashed" => new PostgresException("terminating connection because of crash of another server process", "FATAL", "FATAL", PostgresErrorCodes.CrashShutdown),
            "idle session ended" => new PostgresException("terminating connection due to idle-session timeout", "FATAL", "FATAL", PostgresErrorCodes.IdleSessionTimeout),
            "read cut short" => new NpgsqlException("Exception while reading from stream", new EndOfStreamException("Attempted to read past the end of the stream.")),
            "connection attempt refused" => new NpgsqlException("Failed to connect to 127.0.0.1:5432", new SocketException(10061)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        [Theory]
        [MemberData(nameof(LostPostgreSQLConnectionShapes))]
        public async Task ByDefault_ALostPostgreSQLConnection_IsRetried(string shape)
        {
            // Nothing was committed - the server rolls back the transaction of a connection it has lost - so the retry is safe,
            // as SQL Server's is, which the policy retries through the error from rolling back its transaction.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? LostPostgreSQLConnectionShape(shape) : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Theory]
        [MemberData(nameof(LostPostgreSQLConnectionShapes))]
        public async Task WithTimeoutsNotRetried_ALostPostgreSQLConnectionIsStillRetried(string shape)
        {
            // A lost connection isn't a timeout: repeating the command gives it a connection, not more time. With the timeout
            // strings out of play, only the lost-connection match can retry these - including the idle session timeout's
            // notice, whose message also says "timeout".
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? LostPostgreSQLConnectionShape(shape) : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task APartialCommitFailure_IsNeverRetried_WhenItsConnectionWasLost()
        {
            // The connection was lost after the unit of work's other transaction had committed its work: retrying would repeat
            // that work.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);
            var partialCommitFailure = await PartialCommitFailures.CreateAsync(LostPostgreSQLConnection());

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => partialCommitFailure);

            Assert.Equal(1, attempts);
            Assert.Same(partialCommitFailure, thrown);
        }

        // How SqlClient reports a connection lost part-way through a transaction, as an outage staged by stopping a forwarder in
        // front of a busy SQL Server database recorded it: a command, or rolling back the transaction afterwards, fails sending
        // its request, or a query fails receiving its results. SqlException has no public constructor, and the policy matches
        // messages only, so a plain exception carries each message.
        const string SqlClientSendFailedMessage = "A transport-level error has occurred when sending the request to the server. (provider: Session Provider, error: 19 - Physical connection is not usable)";
        const string SqlClientReceiveFailedMessage = "A transport-level error has occurred when receiving results from the server. (provider: Session Provider, error: 19 - Physical connection is not usable)";

        // A network timeout that broke the connection: its text says "timeout", but it is a lost connection, and is retried as one
        // when the policy doesn't retry timeouts.
        const string SqlClientSemaphoreTimeoutMessage = "A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - The semaphore timeout period has expired.)";

        // The shapes in which it reaches the transaction policy: the failed command's or rollback's own error, which replaces the
        // original failure in the services' catch blocks; BaseRepository's wrapper around a failed query, whose own message matches
        // nothing; and that wrapper inside an AggregateException.
        public static TheoryData<string, string> LostSqlServerConnectionShapes => new()
        {
            { "own error", SqlClientSemaphoreTimeoutMessage },
            { "own error", SqlClientSendFailedMessage },
            { "own error", SqlClientReceiveFailedMessage },
            { "wrapped by BaseRepository", SqlClientSendFailedMessage },
            { "wrapped by BaseRepository", SqlClientReceiveFailedMessage },
            { "inside an AggregateException", SqlClientSendFailedMessage },
            { "inside an AggregateException", SqlClientReceiveFailedMessage }
        };

        static Exception LostSqlServerConnectionShape(string shape, string message) => shape switch
        {
            "own error" => new Exception(message),
            "wrapped by BaseRepository" => new DatabaseConnectionException("Exception encountered while attempting database operation.", new Exception(message)),
            "inside an AggregateException" => new AggregateException(new DatabaseConnectionException("Exception encountered while attempting database operation.", new Exception(message))),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        [Theory]
        [MemberData(nameof(LostSqlServerConnectionShapes))]
        public async Task ByDefault_ALostSqlServerConnection_IsRetried(string shape, string message)
        {
            // As for PostgreSQL: the server rolls back the transaction of a connection it has lost, so the retry is safe.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? LostSqlServerConnectionShape(shape, message) : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Theory]
        [MemberData(nameof(LostSqlServerConnectionShapes))]
        public async Task WithTimeoutsNotRetried_ALostSqlServerConnectionIsStillRetried(string shape, string message)
        {
            // A lost connection isn't a timeout, on SQL Server either.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? LostSqlServerConnectionShape(shape, message) : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task APartialCommitFailure_IsNeverRetried_WhenItsSqlServerConnectionWasLost()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3);
            var partialCommitFailure = await PartialCommitFailures.CreateAsync(new Exception(SqlClientSendFailedMessage));

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => partialCommitFailure);

            Assert.Equal(1, attempts);
            Assert.Same(partialCommitFailure, thrown);
        }

        // PostgreSQL failures that aren't a lost connection, and that the policy doesn't retry when timeouts are excluded: a
        // statement stopped by its statement_timeout or lock_timeout, a command that Npgsql timed out, and a duplicate key.
        public static TheoryData<string> PostgreSQLFailuresThatAreNotALostConnection => new()
        {
            "statement timeout",
            "lock timeout",
            "command timeout",
            "duplicate key"
        };

        static Exception PostgreSQLFailure(string failure) => failure switch
        {
            "statement timeout" => new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled),
            "lock timeout" => new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable),
            "command timeout" => new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt")),
            "duplicate key" => new PostgresException("duplicate key value violates unique constraint \"PK_Devices2\"", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };

        [Theory]
        [MemberData(nameof(PostgreSQLFailuresThatAreNotALostConnection))]
        public async Task WithTimeoutsNotRetried_APostgreSQLFailureThatIsNotALostConnection_IsAttemptedOnce(string failure)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, 3, retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, _ => new DatabaseConnectionException("Exception encountered while attempting database operation.", PostgreSQLFailure(failure)));

            Assert.Equal(1, attempts);
            Assert.NotNull(thrown);
        }
    }
}
