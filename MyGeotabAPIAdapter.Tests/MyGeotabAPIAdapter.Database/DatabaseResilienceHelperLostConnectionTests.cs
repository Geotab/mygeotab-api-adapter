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
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// How many times in a row the transaction policy retries a connection lost part-way through a transaction, and how a
    /// database that can't be reached at all is retried. A batch that ends its database connection on every attempt - one that
    /// crashes its backend, say - is not going to succeed, and retrying it for as long as the policy's overall maximum allows
    /// stops that service's progress, and on PostgreSQL ends every other client's connection each time the server recovers from
    /// the crash. So the policy counts the connections lost in a row after they had opened, and stops after ten. An ordinary
    /// outage is different: a server that is down or still recovering fails to open a connection, and that has to be retried
    /// for as long as the outage lasts, so a failed connection attempt resets the count. These cases count attempts only, so
    /// they replace Polly's clock with one that doesn't wait.
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class DatabaseResilienceHelperLostConnectionTests : IDisposable
    {
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// A number of attempts far beyond any sensible limit on lost connections in one execution, and far below the policy's
        /// overall maximum: each case's delegate stops failing after it, so that a policy without a limit still comes to an end.
        /// </summary>
        const int AttemptsFarBeyondAnySensibleCap = 50;

        public DatabaseResilienceHelperLostConnectionTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        static Task<(int Attempts, Exception Thrown)> ExecuteFailingAsync(IAsyncPolicy policy, Func<int, Exception> failureOnAttempt, Context context = null)
        {
            return ExecuteFailingWithAsync(policy, async attempt =>
            {
                await Task.Yield();
                var failure = failureOnAttempt(attempt);
                if (failure != null)
                {
                    throw failure;
                }
            }, context);
        }

        /// <summary>
        /// One execution of the <paramref name="policy"/>, whose action is <paramref name="attempt"/>, called with the attempt's number.
        /// </summary>
        static async Task<(int Attempts, Exception Thrown)> ExecuteFailingWithAsync(IAsyncPolicy policy, Func<int, Task> attempt, Context context = null)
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

        const string DatabaseOperationWrapperMessage = "Exception encountered while attempting database operation.";

        // How Npgsql reports a connection lost part-way through a transaction (see DatabaseResilienceHelperTests).
        static NpgsqlException LostPostgreSQLConnection() => new("Exception while writing to stream",
            new IOException("Unable to write data to the transport connection: An existing connection was forcibly closed by the remote host..", new SocketException(10054)));

        const string SqlClientSendFailedMessage = "A transport-level error has occurred when sending the request to the server. (provider: Session Provider, error: 19 - Physical connection is not usable)";
        const string SqlClientReceiveFailedMessage = "A transport-level error has occurred when receiving results from the server. (provider: Session Provider, error: 19 - Physical connection is not usable)";

        /// <summary>
        /// The shapes in which a connection lost part-way through a transaction reaches the transaction policy, on each engine:
        /// the attempt had an open connection, and lost it.
        /// </summary>
        public static TheoryData<string> LostConnectionShapes => new()
        {
            "PostgreSQL: failed command or commit",
            "PostgreSQL: wrapped by BaseRepository",
            "PostgreSQL: rollback after it",
            "PostgreSQL: session ended by the server",
            "PostgreSQL: server process crashed",
            "PostgreSQL: read cut short",
            "SQL Server: send failed",
            "SQL Server: receive failed, wrapped by BaseRepository",
            "SQL Server: inside an AggregateException",
            "SQL Server: rollback of a transaction whose connection was lost"
        };

        static Exception LostConnectionShape(string shape) => shape switch
        {
            "PostgreSQL: failed command or commit" => LostPostgreSQLConnection(),
            "PostgreSQL: wrapped by BaseRepository" => new DatabaseConnectionException(DatabaseOperationWrapperMessage, LostPostgreSQLConnection()),
            "PostgreSQL: rollback after it" => new ObjectDisposedException("NpgsqlTransaction", LostPostgreSQLConnection()),
            "PostgreSQL: session ended by the server" => new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown),
            "PostgreSQL: server process crashed" => new PostgresException("terminating connection because of crash of another server process", "FATAL", "FATAL", PostgresErrorCodes.CrashShutdown),
            "PostgreSQL: read cut short" => new NpgsqlException("Exception while reading from stream", new EndOfStreamException("Attempted to read past the end of the stream.")),
            "SQL Server: send failed" => new Exception(SqlClientSendFailedMessage),
            "SQL Server: receive failed, wrapped by BaseRepository" => new DatabaseConnectionException(DatabaseOperationWrapperMessage, new Exception(SqlClientReceiveFailedMessage)),
            "SQL Server: inside an AggregateException" => new AggregateException(new DatabaseConnectionException(DatabaseOperationWrapperMessage, new Exception(SqlClientSendFailedMessage))),
            "SQL Server: rollback of a transaction whose connection was lost" => new InvalidOperationException("This SqlTransaction has completed; it is no longer usable."),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        /// <summary>
        /// The shapes in which a failure to open a connection - what an ordinary outage looks like, while the server is down or
        /// still recovering - reaches the transaction policy. Every connection ConnectionProvider fails to open is wrapped, in
        /// one of its three wrappers (around the connection attempt refused at the socket, the server still in recovery
        /// (57P03), or SqlClient's failed login to a server it can't reach), and the wrapper's message is what tells the policy
        /// that the connection never opened. So even a wrapper around something that looks like a lost connection is a failed
        /// connection attempt: a connection attempt that was cut off part-way is what an outage looks like too.
        /// </summary>
        public static TheoryData<string> FailedOpenShapes => new()
        {
            "PostgreSQL: refused, in the generic wrapper",
            "PostgreSQL: refused, in the PostgreSQL wrapper",
            "PostgreSQL: in recovery, in the generic wrapper",
            "PostgreSQL: refused, in the wrapper inside an AggregateException",
            "SQL Server: unreachable, in the generic wrapper",
            "SQL Server: unreachable, in the SQL Server wrapper",
            "PostgreSQL: cut off (IOException, SocketException), in the PostgreSQL wrapper",
            "PostgreSQL: server shutting down (57P01), in the generic wrapper",
            "SQL Server: transport-level error, in the SQL Server wrapper"
        };

        const string GenericOpenWrapperMessage = "An exception occurred while attempting to get an open database connection.";
        const string PostgreSQLOpenWrapperMessage = "An exception occurred while attempting to get an open PostgreSQL database connection.";
        const string SqlServerOpenWrapperMessage = "An exception occurred while attempting to get an open SQL Server database connection.";

        static NpgsqlException PostgreSQLConnectionAttemptRefused() => new("Failed to connect to 127.0.0.1:5432", new SocketException(10061));

        const string SqlClientServerUnreachableMessage = "A network-related or instance-specific error occurred while establishing a connection to SQL Server. The server was not found or was not accessible. (provider: TCP Provider, error: 0 - No connection could be made because the target machine actively refused it.)";

        static Exception FailedOpenShape(string shape) => shape switch
        {
            "PostgreSQL: refused, in the generic wrapper" => new DatabaseConnectionException(GenericOpenWrapperMessage, PostgreSQLConnectionAttemptRefused()),
            "PostgreSQL: refused, in the PostgreSQL wrapper" => new DatabaseConnectionException(PostgreSQLOpenWrapperMessage, PostgreSQLConnectionAttemptRefused()),
            "PostgreSQL: in recovery, in the generic wrapper" => new DatabaseConnectionException(GenericOpenWrapperMessage,
                new PostgresException("the database system is in recovery mode", "FATAL", "FATAL", PostgresErrorCodes.CannotConnectNow)),
            // How the failure reaches the policy when ConnectionProvider's wrapper is thrown out of a task that was waited for.
            "PostgreSQL: refused, in the wrapper inside an AggregateException" => new AggregateException(new DatabaseConnectionException(GenericOpenWrapperMessage, PostgreSQLConnectionAttemptRefused())),
            "SQL Server: unreachable, in the generic wrapper" => new DatabaseConnectionException(GenericOpenWrapperMessage, new Exception(SqlClientServerUnreachableMessage)),
            "SQL Server: unreachable, in the SQL Server wrapper" => new DatabaseConnectionException(SqlServerOpenWrapperMessage, new Exception(SqlClientServerUnreachableMessage)),
            "PostgreSQL: cut off (IOException, SocketException), in the PostgreSQL wrapper" => new DatabaseConnectionException(PostgreSQLOpenWrapperMessage, LostPostgreSQLConnection()),
            "PostgreSQL: server shutting down (57P01), in the generic wrapper" => new DatabaseConnectionException(GenericOpenWrapperMessage,
                new PostgresException("terminating connection due to administrator command", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown)),
            "SQL Server: transport-level error, in the SQL Server wrapper" => new DatabaseConnectionException(SqlServerOpenWrapperMessage, new Exception(SqlClientReceiveFailedMessage)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
        };

        // BaseRepository wraps every error in an exception whose own message matches nothing.
        static Exception Wrapped(Exception inner) => new DatabaseConnectionException(DatabaseOperationWrapperMessage, inner);

        static Exception Deadlock() => Wrapped(new Exception("Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction."));
        static Exception PrimaryKeyViolation() => Wrapped(new Exception("Violation of PRIMARY KEY constraint 'PK_Test'. Cannot insert duplicate key in object 'dbo.Test'."));
        static Exception StatementTimeout() => Wrapped(new Exception("57014: canceling statement due to statement timeout"));
        static Exception SqlServerCommandTimeout() => Wrapped(new Exception("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding."));
        // What SqlClient's rollback throws after a timeout broke the connection: it replaces the timeout, and nests nothing.
        static Exception SqlServerRollbackFailure(string kind) => kind switch
        {
            "transaction completed" => new InvalidOperationException("This SqlTransaction has completed; it is no longer usable."),
            "transport-level error" => new Exception(SqlClientSendFailedMessage),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        /// <summary>
        /// An overall maximum far above every count these cases expect, and far below the policy's default: a regression that
        /// stops counting then fails fast, with the attempts it made, instead of retrying a million times - or, in the nested
        /// cases, a million times a million.
        /// </summary>
        const int MaxRetriesForTests = 200;

        static IAsyncPolicy CreatePolicy(bool retryTimeouts = true, int maxRetries = MaxRetriesForTests) => DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger, maxRetries, retryTimeouts);

        static bool EveryNestedExceptionIsMarkedAsLostConnectionRetriesExhausted(Exception exception) =>
            UnitOfWork.ExceptionAndNestedExceptions(exception).All(nestedException => DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(nestedException));

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task AConnectionLostOnEveryAttempt_IsRetriedTenTimesInARow_ThenTheExecutionFails_Marked(string shape)
        {
            // The default policy, as the services use it. Each attempt opens its connection and then loses it, as when the batch
            // crashes its backend every time.
            var policy = CreatePolicy();
            Exception lastFailure = null;

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? lastFailure = LostConnectionShape(shape) : null);

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            // Polly hands the policy the exception that matched, which is one nested in the failure when the failure's own wrapper matches
            // nothing, and what the execution ends with is that exception.
            Assert.Contains(thrown, UnitOfWork.ExceptionAndNestedExceptions(lastFailure));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(thrown));
            Assert.True(EveryNestedExceptionIsMarkedAsLostConnectionRetriesExhausted(thrown), "Every exception nested in the failure should carry the mark, as the timeout mark is carried.");
            Assert.False(DatabaseResilienceHelper.IsFailureAfterTimeoutRetriesExhausted(thrown));
        }

        [Fact]
        public void TheCapIsTenConsecutiveLostConnections()
        {
            Assert.Equal(10, DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries);
        }

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task ALostConnection_IsCountedTheSameWay_WhenTimeoutsAreNotRetried(string shape)
        {
            var policy = CreatePolicy(retryTimeouts: false);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? LostConnectionShape(shape) : null);

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Theory]
        [MemberData(nameof(FailedOpenShapes))]
        public async Task AConnectionThatFailsToOpen_IsRetriedForAsLongAsTheOutageLasts(string shape)
        {
            // An ordinary outage: the database can't be reached, then it can. Each wrapper is checked before what it wraps, so
            // that even one around something that looks like a lost connection is a failed connection attempt.
            var policy = CreatePolicy();

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? FailedOpenShape(shape) : null);

            Assert.Equal(AttemptsFarBeyondAnySensibleCap + 1, attempts);
            Assert.Null(thrown);
        }

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task AnOutage_ThatLosesTheConnectionInFlight_ThenFailsToOpen_IsRetriedUntilTheDatabaseIsBack(string shape)
        {
            // How an outage usually starts: the attempt in flight loses its connection, and every attempt after it fails to open
            // one until the server is back.
            var policy = CreatePolicy();

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? LostConnectionShape(shape)
                : attempt <= AttemptsFarBeyondAnySensibleCap ? FailedOpenShape(attempt % 2 == 0 ? "PostgreSQL: refused, in the generic wrapper" : "SQL Server: unreachable, in the generic wrapper")
                : null);

            Assert.Equal(AttemptsFarBeyondAnySensibleCap + 1, attempts);
            Assert.Null(thrown);
        }

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task AFailedConnectionOpen_ResetsTheCount(string shape)
        {
            // 10 lost connections, a failed open, 10 more, then success: each run of lost connections is within the cap.
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= max ? LostConnectionShape(shape)
                : attempt == max + 1 ? FailedOpenShape("PostgreSQL: refused, in the generic wrapper")
                : attempt <= 2 * max + 1 ? LostConnectionShape(shape)
                : null);

            Assert.Null(thrown);
            Assert.Equal(2 * max + 2, attempts);
        }

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task AnOutageThatLosesEachAttemptsConnection_AfterAFailedOpen_IsRetriedWithoutLimit(string shape)
        {
            // A server that keeps coming up for an instant, so that each attempt opens and then loses its connection, and the
            // next attempt fails to open: a long outage, never ten lost connections in a row.
            const int cycles = 200;
            var policy = CreatePolicy(maxRetries: 2 * cycles + MaxRetriesForTests);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= 2 * cycles ? (attempt % 2 == 1 ? LostConnectionShape(shape) : FailedOpenShape("SQL Server: unreachable, in the generic wrapper")) : null);

            Assert.Null(thrown);
            Assert.Equal(2 * cycles + 1, attempts);
        }

        public static TheoryData<string> FailuresThatNeitherCountNorReset => new()
        {
            "deadlock",
            "primary key violation",
            "statement timeout"
        };

        static Exception FailureThatNeitherCountsNorResets(string kind) => kind switch
        {
            "deadlock" => Deadlock(),
            "primary key violation" => PrimaryKeyViolation(),
            "statement timeout" => StatementTimeout(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        [Theory]
        [MemberData(nameof(FailuresThatNeitherCountNorReset))]
        public async Task AnotherRetriedFailure_NeitherCountsNorResetsTheCount(string kind)
        {
            // 10 lost connections, one other failure, then one more lost connection: the other failure didn't reset the count, so
            // the eleventh lost connection stops the execution, on the twelfth attempt.
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= max ? LostPostgreSQLConnection()
                : attempt == max + 1 ? FailureThatNeitherCountsNorResets(kind)
                : attempt == max + 2 ? LostPostgreSQLConnection()
                : null);

            Assert.Equal(max + 2, attempts);
            Assert.IsType<NpgsqlException>(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Theory]
        [MemberData(nameof(FailuresThatNeitherCountNorReset))]
        public async Task AnotherRetriedFailure_IsNotCountedAsALostConnection(string kind)
        {
            // Nor does it count: after 9 lost connections, one other failure and then 1 more lost connection are still within the cap.
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt < max ? LostPostgreSQLConnection()
                : attempt == max ? FailureThatNeitherCountsNorResets(kind)
                : attempt == max + 1 ? LostPostgreSQLConnection()
                : null);

            Assert.Null(thrown);
            Assert.Equal(max + 2, attempts);
        }

        [Fact]
        public async Task TheCountIsPerExecution_OfOnePolicy()
        {
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;

            var (firstAttempts, firstThrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? LostPostgreSQLConnection() : null);
            // Another execution of the same policy starts with a count of its own: ten lost connections are within its cap.
            var (secondAttempts, secondThrown) = await ExecuteFailingAsync(policy, attempt => attempt <= max ? LostPostgreSQLConnection() : null);

            Assert.Equal(max + 1, firstAttempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(firstThrown));
            Assert.Equal(max + 1, secondAttempts);
            Assert.Null(secondThrown);
        }

        [Fact]
        public async Task TheCountIsPerExecution_OfTwoExecutionsThatShareOneContext()
        {
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;
            var sharedContext = new Context();

            var (firstAttempts, firstThrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? LostPostgreSQLConnection() : null, sharedContext);
            var (secondAttempts, secondThrown) = await ExecuteFailingAsync(policy, attempt => attempt <= max ? LostPostgreSQLConnection() : null, sharedContext);

            Assert.Equal(max + 1, firstAttempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(firstThrown));
            Assert.Equal(max + 1, secondAttempts);
            Assert.Null(secondThrown);
            // The execution leaves the Context as it found it.
            Assert.False(sharedContext.ContainsKey(DatabaseResilienceHelper.PollyContextKeyTransactionExecution));
        }

        [Fact]
        public async Task ANestedExecution_ThatStopsAtTheCap_StopsTheEnclosingOneAtOnce_WhenItsMarkedFailureReachesIt()
        {
            var outer = CreatePolicy();
            var inner = CreatePolicy();
            var outerAttempts = 0;
            var innerExecutions = 0;
            var innerAttempts = 0;

            var thrown = await Record.ExceptionAsync(() => outer.ExecuteAsync(async _ =>
            {
                outerAttempts++;
                innerExecutions++;
                await inner.ExecuteAsync(async _ =>
                {
                    innerAttempts++;
                    await Task.Yield();
                    throw LostPostgreSQLConnection();
                }, new Context());
            }, new Context()));

            Assert.Equal(1, outerAttempts);
            Assert.Equal(1, innerExecutions);
            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, innerAttempts);
            Assert.IsType<NpgsqlException>(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ANestedExecution_ThatStopsAtTheCap_StopsTheEnclosingOneAtOnce_WhenTheActionReplacesItsFailureWithAnUnmarkedLostConnection(string provider)
        {
            // As when the action's rollback fails after the nested execution's failure, and its failure replaces it.
            Exception Replacement() => provider == "PostgreSQL" ? LostPostgreSQLConnection() : new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.");
            var outer = CreatePolicy();
            var inner = CreatePolicy();
            var outerAttempts = 0;
            var innerExecutions = 0;

            var thrown = await Record.ExceptionAsync(() => outer.ExecuteAsync(async _ =>
            {
                outerAttempts++;
                try
                {
                    innerExecutions++;
                    await inner.ExecuteAsync(async _ =>
                    {
                        await Task.Yield();
                        throw Replacement();
                    }, new Context());
                }
                catch (Exception ex) when (DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(ex))
                {
                    var replacement = Replacement();
                    Assert.False(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(replacement));
                    throw replacement;
                }
            }, new Context()));

            // Without the enclosing execution's own end, it would retry, and its next attempt would run the nested execution's ten
            // retries again, on and on.
            Assert.Equal(1, outerAttempts);
            Assert.Equal(1, innerExecutions);
            Assert.NotNull(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Fact]
        public async Task ANestedExecutionThatEndsOtherwise_DoesNotStopTheEnclosingOne()
        {
            // The enclosing execution is ended only by a nested one that reached the cap: a nested execution that succeeded after
            // a few lost connections leaves it to retry its own failures.
            var outer = CreatePolicy();
            var inner = CreatePolicy();
            var outerAttempts = 0;

            var thrown = await Record.ExceptionAsync(() => outer.ExecuteAsync(async _ =>
            {
                outerAttempts++;
                var innerAttempts = 0;
                await inner.ExecuteAsync(async _ =>
                {
                    innerAttempts++;
                    await Task.Yield();
                    if (innerAttempts <= 3)
                    {
                        throw LostPostgreSQLConnection();
                    }
                }, new Context());
                if (outerAttempts <= 3)
                {
                    throw LostPostgreSQLConnection();
                }
            }, new Context()));

            Assert.Null(thrown);
            Assert.Equal(4, outerAttempts);
        }

        [Fact]
        public async Task ANestedExecutionThatSharesTheEnclosingOnesContext_LeavesTheEnclosingOneItsOwnCount()
        {
            // The nested execution puts its own state in the shared Context while it runs. When it ends, the enclosing one must get
            // its own back: with none, it would count nothing, and with the nested one's, it would count on a state that each new
            // nested execution replaces. Either way it would never reach the cap.
            var outer = CreatePolicy();
            var inner = CreatePolicy();
            var sharedContext = new Context();
            var outerAttempts = 0;
            var innerExecutions = 0;

            var thrown = await Record.ExceptionAsync(() => outer.ExecuteAsync(async _ =>
            {
                outerAttempts++;
                innerExecutions++;
                var innerAttempts = 0;
                await inner.ExecuteAsync(async _ =>
                {
                    innerAttempts++;
                    await Task.Yield();
                    if (innerAttempts <= 3)
                    {
                        throw LostPostgreSQLConnection();
                    }
                }, sharedContext);
                if (outerAttempts <= AttemptsFarBeyondAnySensibleCap)
                {
                    throw LostPostgreSQLConnection();
                }
            }, sharedContext));

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, outerAttempts);
            Assert.Equal(outerAttempts, innerExecutions);
            Assert.IsType<NpgsqlException>(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
            Assert.False(sharedContext.ContainsKey(DatabaseResilienceHelper.PollyContextKeyTransactionExecution));
        }

        [Theory]
        [MemberData(nameof(LostConnectionShapes))]
        public async Task AFailureMarkedAsTheEndOfLostConnectionRetries_IsNotRetriedByAnotherExecution(string shape)
        {
            // A failure with which an execution stopped at the cap has been retried as long as it should be: an execution it then
            // reaches, a fresh one included, doesn't retry it again, whatever it says.
            var policy = CreatePolicy();
            var marked = LostConnectionShape(shape);
            foreach (var nestedException in UnitOfWork.ExceptionAndNestedExceptions(marked))
            {
                nestedException.Data[DatabaseResilienceHelper.LostConnectionRetriesExhaustedDataKey] = true;
            }

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= AttemptsFarBeyondAnySensibleCap ? marked : null);

            Assert.Equal(1, attempts);
            Assert.Same(marked, thrown);
        }

        [Fact]
        public async Task AnEnclosingExecutionEndedByANestedOnesCap_StopsAtOnce_WhenTheActionReplacesTheFailureWithAFailedConnectionOpen()
        {
            // A failed connection open resets the count, but not the end that a nested execution's cap put to the enclosing one:
            // otherwise each attempt of the enclosing execution would run the nested one's ten retries again.
            var outer = CreatePolicy();
            var inner = CreatePolicy();
            var outerAttempts = 0;
            var innerExecutions = 0;

            var thrown = await Record.ExceptionAsync(() => outer.ExecuteAsync(async _ =>
            {
                outerAttempts++;
                if (outerAttempts > 3)
                {
                    return;
                }
                try
                {
                    innerExecutions++;
                    await inner.ExecuteAsync(async _ =>
                    {
                        await Task.Yield();
                        throw LostPostgreSQLConnection();
                    }, new Context());
                }
                catch (Exception ex) when (DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(ex))
                {
                    throw FailedOpenShape("PostgreSQL: refused, in the generic wrapper");
                }
            }, new Context()));

            Assert.Equal(1, outerAttempts);
            Assert.Equal(1, innerExecutions);
            Assert.NotNull(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        /// <summary>
        /// A command on the unit of work's transaction as BaseRepository runs one: through a command wrap, inside the transaction
        /// policy, where it is attempted once and its timeout is recorded in the execution.
        /// </summary>
        static Task RunCommandThatTimesOutAsync()
        {
            var wrap = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(30, 10, TestLogger);
            return wrap.ExecuteAsync(async _ =>
            {
                await Task.Yield();
                throw SqlServerCommandTimeout();
            }, DatabaseResilienceHelper.CreateDatabaseCommandContext(true));
        }

        [Theory]
        [InlineData("transaction completed")]
        [InlineData("transport-level error")]
        public async Task ACommandTimeout_ThatTheRollbackReplacesWithALostConnection_CountsAsATimeoutOnly(string rollbackFailure)
        {
            // Ten attempts whose command timed out and whose rollback then failed as a lost connection: these are timeout retries
            // (10 of 10). Were they also counted as lost connections, the eleventh attempt, a plain lost connection, would be the
            // eleventh in a row and end the execution.
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxTimeoutRetries;
            var (attempts, thrown) = await ExecuteFailingWithAsync(policy, async attempt =>
            {
                if (attempt <= max)
                {
                    try
                    {
                        await RunCommandThatTimesOutAsync();
                    }
                    catch (Exception)
                    {
                        // As a service does: it rolls the unit of work back, and the rollback fails.
                        throw SqlServerRollbackFailure(rollbackFailure);
                    }
                }
                else if (attempt == max + 1)
                {
                    throw SqlServerRollbackFailure(rollbackFailure);
                }
            });

            Assert.Null(thrown);
            Assert.Equal(max + 2, attempts);
        }

        /// <summary>
        /// One attempt of an action whose unit of work's commit failed with <paramref name="commitFailure"/> and whose caller then
        /// fails with what <paramref name="thenFailWith"/> returns for it - as a service does, rolling back and rethrowing, where
        /// the rollback can fail and replace the commit's failure. A real <see cref="UnitOfWork"/> over a fake transaction: the
        /// unit of work records its commit failure in the execution.
        /// </summary>
        static async Task RunAttemptWhoseCommitFailsAsync(Exception commitFailure, Func<Exception, Exception> thenFailWith)
        {
            var connection = new FakeDbConnection("base", new List<string>());
            using var unitOfWork = new UnitOfWork(connection, 30);
            connection.Transaction.CommitFailure = commitFailure;
            try
            {
                await unitOfWork.CommitAsync();
            }
            catch (Exception ex)
            {
                throw thenFailWith(ex);
            }
        }

        [Theory]
        [InlineData("transaction completed")]
        [InlineData("transport-level error")]
        public async Task AnAttemptWhoseCommitTimedOut_ThenFailedAsALostConnection_IsNotCounted(string rollbackFailure)
        {
            // A commit that timed out can break the SQL Server connection, so that the rollback fails as a lost connection. The
            // attempt is not a connection lost after it opened: slow commits are retried as long as they are slow.
            var policy = CreatePolicy();
            var attemptsThatFail = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries * 3;

            var (attempts, thrown) = await ExecuteFailingWithAsync(policy, async attempt =>
            {
                if (attempt <= attemptsThatFail)
                {
                    await RunAttemptWhoseCommitFailsAsync(SqlServerCommandTimeout(), _ => SqlServerRollbackFailure(rollbackFailure));
                }
            });

            Assert.Null(thrown);
            Assert.Equal(attemptsThatFail + 1, attempts);
        }

        [Fact]
        public async Task AnAttemptWhoseCommitTimedOut_ThenFailedAsALostConnection_DoesNotResetTheCount()
        {
            // The commit timeout doesn't reset the count either: ten lost connections, one such attempt, one more lost connection.
            var policy = CreatePolicy();
            var max = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries;

            var (attempts, thrown) = await ExecuteFailingWithAsync(policy, async attempt =>
            {
                if (attempt <= max)
                {
                    throw LostPostgreSQLConnection();
                }
                if (attempt == max + 1)
                {
                    await RunAttemptWhoseCommitFailsAsync(SqlServerCommandTimeout(), _ => SqlServerRollbackFailure("transaction completed"));
                }
                if (attempt == max + 2)
                {
                    throw LostPostgreSQLConnection();
                }
            });

            Assert.Equal(max + 2, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Fact]
        public async Task AnAttemptWhoseCommitFailedAsALostConnection_IsCounted()
        {
            // The commit's own failure is the lost connection, and the caller rethrows it.
            var policy = CreatePolicy();

            var (attempts, thrown) = await ExecuteFailingWithAsync(policy, async attempt =>
            {
                if (attempt <= AttemptsFarBeyondAnySensibleCap)
                {
                    await RunAttemptWhoseCommitFailsAsync(new Exception(SqlClientSendFailedMessage), commitFailure => commitFailure);
                }
            });

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Fact]
        public async Task AnAttemptWhoseCommitFailedAsALostConnection_ThatReportsATimeout_IsCounted()
        {
            // A network timeout can cause SqlClient's transport-level error, and its text then says so. It is a lost connection all
            // the same, and a commit that fails this way is counted.
            var policy = CreatePolicy();
            const string transportLevelErrorWithTimeout = "A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 0 - The semaphore timeout period has expired.)";

            var (attempts, thrown) = await ExecuteFailingWithAsync(policy, async attempt =>
            {
                if (attempt <= AttemptsFarBeyondAnySensibleCap)
                {
                    await RunAttemptWhoseCommitFailsAsync(new Exception(transportLevelErrorWithTimeout), commitFailure => commitFailure);
                }
            });

            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown));
        }

        [Fact]
        public void RecordCommitFailureInAttempt_OutsideAnExecution_DoesNothing()
        {
            DatabaseResilienceHelper.RecordCommitFailureInAttempt(new Exception("A commit failure with no execution to record it in."));
        }

        [Fact]
        public void ThePredicates_FindTheMarkAnywhereInTheChain()
        {
            var marked = new Exception("Marked.");
            marked.Data[DatabaseResilienceHelper.LostConnectionRetriesExhaustedDataKey] = true;
            var timeoutMarked = new Exception("Timeout marked.");
            timeoutMarked.Data[DatabaseResilienceHelper.TimeoutRetriesExhaustedDataKey] = true;

            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(new Exception("A wrapper.", marked)));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(new AggregateException(new Exception("Another failure."), marked)));
            Assert.False(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(timeoutMarked));
            Assert.False(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(new Exception("Unmarked.")));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(marked));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(timeoutMarked));
            Assert.False(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(new Exception("Unmarked.")));
            Assert.False(DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(null));
        }

        [Fact]
        public void AFailureAfterTheLostConnectionRetriesWereExhausted_IsNotAMaintenanceStatementFailureOfThisObject()
        {
            // A maintenance statement whose execution stopped at the cap ends the run, as one after exhausted timeout retries does.
            var other = new PostgresException("some error", "ERROR", "ERROR", "42P01");
            other.Data[DatabaseResilienceHelper.LostConnectionRetriesExhaustedDataKey] = true;

            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(other));
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(other));
        }
    }
}
