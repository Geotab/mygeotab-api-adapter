using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Npgsql;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using Polly.Wrap;
using System;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Database.DataAccess
{
    /// <summary>
    /// What the failure of one database maintenance statement - one index's rebuild, reorganize or reindex in Level 2, or one table's statistics update, analyze or vacuum in Level 1 - means for the run it belongs to. See <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/>, and for a Level 1 table's statement <see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/>.
    /// </summary>
    public enum MaintenanceStatementFailureScope
    {
        /// <summary>
        /// The failure ends the run, as every failure used to: a stop or cancellation, a connection lost or not opened, a database-wide error, a timeout other than a lock timeout (except a Level 1 table's: see <see cref="ThisTableTimedOut"/>), or an exception that isn't the database's.
        /// </summary>
        RunEnding,

        /// <summary>
        /// The database refused this one statement: the run logs it and goes on to the next index (Level 2) or table (Level 1).
        /// </summary>
        ThisObject,

        /// <summary>
        /// The statement stopped at a lock timeout: its table is locked by someone else. Level 2 passes over that table's other indexes and goes on to the next table; Level 1 counts the table as failed and goes on. In either, a second lock timeout in the same run ends it.
        /// </summary>
        ThisTableLocked,

        /// <summary>
        /// A Level 1 table's statement timed out - at PostgreSQL's statement_timeout or transaction_timeout, at a cancel of the statement, or at the command timeout of SqlClient or Npgsql - and nothing else says the database or the connection is unusable: Level 1 counts the table as failed and goes on, until the time its timed-out statements have taken reaches the run's limit. Only <see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/> returns it; <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/> never does, so a timeout still ends a Level 2 run.
        /// </summary>
        ThisTableTimedOut
    }

    /// <summary>
    /// A helper class for enhancing application resiliency through the provision of policies that can provide for things such as setting timeouts and retries when executing database commands (rather than simply failing on the first attempt when the exception may be transient in nature).
    /// </summary>
    public static class DatabaseResilienceHelper
    {
        // Known strings to look for in exception messages:
        public static string CommandAlreadyInProgressString { get => "command is already in progress"; }
        public static string ConnectionIsBusyString { get => "connection is busy"; }
        public static string DeadlockString { get => "chosen as the deadlock victim"; }
        // PostgreSQL reports a deadlock as 40P01 "deadlock detected", which shares no text with SQL Server's message.
        public static string PostgreSQLDeadlockString { get => "deadlock detected"; }
        public static string ErrorOccurredWhileGettingOpenConnectionString { get => "exception occurred while attempting to get an open database connection"; }
        public static string ErrorOccurredWhileGettingOpenPostgreSQLConnectionString { get => "exception occurred while attempting to get an open postgresql database connection"; }
        // ConnectionProvider's SQL Server wrapper, used on the standalone path. Without it an open failure there was retried only
        // when an inner message said "timeout" - which retryTimeouts: false removes - and a non-timeout open failure never was.
        public static string ErrorOccurredWhileGettingOpenSqlServerConnectionString { get => "exception occurred while attempting to get an open sql server database connection"; }
        // SQL Server's message. PostgreSQL reports a duplicate key in other words, which the transaction policy doesn't retry.
        public static string PKViolationString { get => "violation of primary key constraint"; }
        public static string SqlTransactionAbortedString { get => "current transaction is aborted, commands ignored until end of transaction block"; }
        public static string SqlTransactionCannotBeCommittedString { get => "transaction cannot be committed"; }
        // SqlClient reports a transaction that can no longer be used: one already committed or rolled back, or one whose connection was lost - rolling
        // it back then throws this. That is one way a SQL Server unit of work whose connection was lost before anything was committed gets retried; the other is
        // SqlClient's transport-level error itself, when that is what escapes (SqlClientTransportLevelErrorString). A partial
        // commit failure is never retried, whatever its message (see UnitOfWork.IsPartialCommitFailure).
        public static string SqlTransactionCompletedNoLongerUsableString { get => "this sqltransaction has completed; it is no longer usable"; }
        // SqlClient's lost connection ("A transport-level error has occurred when receiving results from the server...", or "... when sending the request to the
        // server..."). A network timeout can cause it, and its text then says so; it is not a command timeout. The transaction policy retries it as a lost connection,
        // as it does PostgreSQL's. Like every SqlClient message this class matches, it is the English text: where the process's UI culture loads one of SqlClient's
        // translated messages, the error arrives in other words, and no rule matches it.
        public static string SqlClientTransportLevelErrorString { get => "a transport-level error has occurred"; }
        // PostgreSQL ends a session left idle in a transaction for longer than idle_in_transaction_session_timeout with 25P03 ("terminating connection due to
        // idle-in-transaction timeout"): a lost connection, not a command timeout. Npgsql's PostgresErrorCodes has no name for it.
        const string PostgreSQLIdleInTransactionSessionTimeoutSqlState = "25P03";
        // PostgreSQL 17 and later end a session whose transaction - a single statement included - has lasted longer than transaction_timeout with 25P04
        // ("terminating connection due to transaction timeout"). Npgsql's PostgresErrorCodes has no name for it either.
        const string PostgreSQLTransactionTimeoutSqlState = "25P04";
        public static string TimeoutString { get => "timeout"; }
        public static string TimeoutString2 { get => "time out"; }

        /// <summary>
        /// The maximum number of seconds to wait between retry attempts for database transactions.
        /// </summary>
        public static int MaxTransactionRetryAttemptDelaySeconds { get => 300; }

        /// <summary>
        /// The maximum number of times <see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> retries an action because of a primary key violation (<see cref="PKViolationString"/>), within its overall maximum. A duplicate key that recurs on every attempt is not transient, and retrying it for as long as the overall maximum allows would stop that action's progress indefinitely. One kind is transient, and isn't counted: a command retried after a timeout, within the same transaction, can insert rows that its timed-out attempt had already inserted (<see cref="IsFailureAfterCommandRetry(Exception)"/>), and retrying the whole transaction starts that command over. Within an execution of the transaction policy no command on the unit of work's transaction is retried that way, so this kind now arises only in a unit of work that runs outside the policy.
        /// </summary>
        public static int MaxPKViolationRetries { get => 3; }

        /// <summary>
        /// The maximum number of times <see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> retries an action because a database command in it timed out (<see cref="IsCommandTimeout(Exception)"/>), within its overall maximum. Each such retry allows every command on the unit of work's transaction <see cref="TimeoutSecondsToAddOnEachCommandRetryAttempt"/> seconds longer than the attempt before it, up to <see cref="MaxTimeoutSeconds"/> (<see cref="GetCommandTimeoutSeconds(int, bool)"/>). A command that still times out after that is not going to finish, so the policy logs an error and stops retrying, and the execution fails with the timeout (<see cref="IsFailureAfterTimeoutRetriesExhausted(Exception)"/>).
        /// </summary>
        public static int MaxTimeoutRetries { get => 10; }

        /// <summary>
        /// The maximum number of consecutive times <see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> retries an action because it lost its database connection (<see cref="IsLostConnection(Exception)"/>) within one execution of the policy, within its overall maximum: the policy retries at most this many consecutive lost connections and stops on the next one (the primary key and timeout caps count retries the same way). A connection lost on every attempt, after it had opened each time, is not an outage: an outage of the database or the network fails to open connections. It is the action that is losing the connection - a batch that ends its database session, or crashes the database server, each time it runs - and retrying it for as long as the overall maximum allows would stop that action's progress indefinitely. A failed attempt to open a connection (<see cref="IsFailedConnectionOpen(Exception)"/>) resets the count, so a database that is down or still recovering is retried for as long as it takes. Any other failure neither counts nor resets it. The execution then fails with the lost connection, marked (<see cref="IsFailureAfterLostConnectionRetriesExhausted(Exception)"/>).
        /// </summary>
        public static int MaxConsecutiveLostConnectionRetries { get => 10; }

        /// <summary>
        /// The number of seconds to add to the timeout on each successive attempt at executing a database command.
        /// </summary>
        public static int TimeoutSecondsToAddOnEachCommandRetryAttempt { get => 300; }

        /// <summary>
        /// The maximum allowed timeout in seconds.
        /// </summary>
        public static int MaxTimeoutSeconds { get => 3600; } // 1 hour

        // Polly context variable names:
        public static string PollyContextKeyPKViolationRetryCount { get => "PKViolationRetryCount"; }
        public static string PollyContextKeyRetryAttemptNumber { get => "RetryAttemptNumber"; }
        public static string PollyContextKeyRetryAttemptTimeoutTimeSpan { get => "RetryAttemptTimeoutTimeSpan"; }
        public static string PollyContextKeyTransactionExecution { get => "TransactionExecution"; }
        public static string PollyContextKeyUsesUnitOfWorkTransaction { get => "UsesUnitOfWorkTransaction"; }

        /// <summary>
        /// The key under which <see cref="CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/> marks a failure that ends its execution after it retried a command that timed out, and every exception nested within that failure, in <see cref="Exception.Data"/>. See <see cref="IsFailureAfterCommandRetry(Exception)"/>.
        /// </summary>
        public const string FailureAfterCommandRetryDataKey = "MyGeotabAPIAdapter.DatabaseResilienceHelper.FailureAfterCommandRetry";

        /// <summary>
        /// The key under which <see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> marks the failure with which it stops retrying after <see cref="MaxTimeoutRetries"/> timeout retries, and every exception nested within it, in <see cref="Exception.Data"/>. See <see cref="IsFailureAfterTimeoutRetriesExhausted(Exception)"/>.
        /// </summary>
        public const string TimeoutRetriesExhaustedDataKey = "MyGeotabAPIAdapter.DatabaseResilienceHelper.TimeoutRetriesExhausted";

        /// <summary>
        /// The key under which <see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> marks the failure with which it stops retrying after <see cref="MaxConsecutiveLostConnectionRetries"/> consecutive lost connections, and every exception nested within it, in <see cref="Exception.Data"/>. See <see cref="IsFailureAfterLostConnectionRetriesExhausted(Exception)"/>.
        /// </summary>
        public const string LostConnectionRetriesExhaustedDataKey = "MyGeotabAPIAdapter.DatabaseResilienceHelper.LostConnectionRetriesExhausted";

        /// <summary>
        /// The state of one execution of the transaction policy that commands run within it can read: how many times it has retried its action because a command timed out, and the timeout of a command on the unit of work's transaction in the current attempt, if any. It also holds the policy's count of consecutive lost connections, and how the execution relates to the one that encloses it.
        /// </summary>
        sealed class TransactionExecution
        {
            public int TimeoutRetries { get; set; }

            /// <summary>
            /// How many consecutive attempts of this execution ended with a lost connection, each after its connection had opened (<see cref="MaxConsecutiveLostConnectionRetries"/>). A failed attempt to open a connection resets it.
            /// </summary>
            public int ConsecutiveLostConnections { get; set; }

            /// <summary>
            /// Whether this execution, or one nested within it, stopped retrying after <see cref="MaxConsecutiveLostConnectionRetries"/> consecutive lost connections. An action that replaces the nested execution's marked failure with an unmarked one, as a failed rollback can, ends this execution at its next failure instead of starting the count again.
            /// </summary>
            public bool LostConnectionRetriesExhausted { get; set; }

            /// <summary>
            /// The execution that encloses this one, if any: the one that was current when this one began.
            /// </summary>
            public TransactionExecution Enclosing { get; set; }

            /// <summary>
            /// The failure of the commit of the unit of work in the current attempt, if it failed and was not a partial commit failure (<see cref="RecordCommitFailureInAttempt(Exception)"/>). The failure that ends the attempt may not show it: the caller's rollback can fail and replace it. Kept so that the policy does not count as a lost connection an attempt whose commit timed out.
            /// </summary>
            public Exception CommitFailureInAttempt { get; set; }

            /// <summary>
            /// The failure of a command on the unit of work's transaction that timed out in the current attempt, if any (<see cref="AsyncPolicyToScopeDatabaseCommands"/>). The failure that ends the attempt may not show it: on SQL Server, a timeout can break the connection, and the caller's rollback then fails with "This SqlTransaction has completed", or with SqlClient's transport-level error, which replaces the timeout. Kept so that the policy can count the attempt, and name the timeout in what it logs.
            /// </summary>
            public Exception CommandTimeoutInAttempt { get; set; }
        }

        /// <summary>
        /// The execution of the transaction policy within which the current code runs, if any. Set for the whole of each execution, so that every command of every attempt sees it; a nested execution has its own.
        /// </summary>
        static readonly AsyncLocal<TransactionExecution> currentTransactionExecution = new();

        /// <summary>
        /// Whether the database command being executed through a command wrap is attempted once: it runs on a unit of work's transaction, within an execution of the transaction policy.
        /// </summary>
        static readonly AsyncLocal<bool> currentCommandIsAttemptedOnce = new();

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for the <typeparamref name="TException"/> - handling only those <typeparamref name="TException"/>s where the message or that of the InnerException (if one is present) contains <see cref="TimeoutString"/> or <see cref="TimeoutString2"/>. Within a command wrap (<see cref="CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/>), a command that runs on a unit of work's transaction within an execution of the transaction policy is never retried: see that method.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy. Note - only those <typeparamref name="TException"/>s where the message or that of the InnerException (if one is present) contains <see cref="TimeoutString"/> or <see cref="TimeoutString2"/> will be handled.</typeparam>
        /// <param name="maxRetries">The maximum number of times an action may be retried.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        public static AsyncRetryPolicy CreateAsyncRetryPolicyForDatabaseCommandTimeouts<TException>(int maxRetries, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    currentCommandIsAttemptedOnce.Value == false && exception.Message.ToLower().Contains(TimeoutString))
                .Or<TException>(exception =>
                    currentCommandIsAttemptedOnce.Value == false && exception.Message.ToLower().Contains(TimeoutString2))
                .OrInner<TException>(exception =>
                    currentCommandIsAttemptedOnce.Value == false && exception.Message.ToLower().Contains(TimeoutString))
                .OrInner<TException>(exception =>
                    currentCommandIsAttemptedOnce.Value == false && exception.Message.ToLower().Contains(TimeoutString2))
                .WaitAndRetryAsync(
                    retryCount: maxRetries,
                    sleepDurationProvider: (retryAttempt) =>
                    {
                        // Set the delay time before retrying based on the retry attempt number.
                        int sleepDurationSeconds = retryAttempt + 1;
                        if (sleepDurationSeconds > MaxTransactionRetryAttemptDelaySeconds)
                        {
                            sleepDurationSeconds = MaxTransactionRetryAttemptDelaySeconds;
                        }
                        var jitterer = new Random();
                        int sleepDurationMilliseconds = sleepDurationSeconds * 1000 + jitterer.Next(0, 3000);
                        var sleepDuration = TimeSpan.FromMilliseconds(sleepDurationMilliseconds);
                        return sleepDuration;

                    },
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        var commandTimeout = (TimeSpan)context[PollyContextKeyRetryAttemptTimeoutTimeSpan];
                        context[PollyContextKeyRetryAttemptNumber] = attemptNumber;
                        ExceptionHelper exceptionHelper = new();
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, $"Transient exception of type \'{exception.GetType().Name}\' with message \'{exception.Message}\' detected. Command timeout was {commandTimeout}. Retrying command in {sleepDuration} (attempt {attemptNumber} of {maxRetries}).");
                    }
                 );
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for the <typeparamref name="TException"/> - handling only those <typeparamref name="TException"/>s where the message or that of the InnerException (if one is present) contains:
        /// <see cref="DeadlockString"/>, <see cref="PostgreSQLDeadlockString"/>, <see cref="ErrorOccurredWhileGettingOpenConnectionString"/>, <see cref="ErrorOccurredWhileGettingOpenPostgreSQLConnectionString"/>, <see cref="ErrorOccurredWhileGettingOpenSqlServerConnectionString"/>, <see cref="PKViolationString"/>, <see cref="SqlTransactionCompletedNoLongerUsableString"/>, <see cref="SqlClientTransportLevelErrorString"/>, <see cref="TimeoutString"/>, <see cref="CommandAlreadyInProgressString"/>, <see cref="ConnectionIsBusyString"/>, or <see cref="TimeoutString2"/> - the two timeout strings only if <paramref name="retryTimeouts"/> is true.
        /// It also handles a lost PostgreSQL connection, which Npgsql reports in no words the policy could match (<see cref="IsLostPostgreSQLConnection(Exception)"/>). The server rolls back the transaction of a connection it has lost, so the retry repeats nothing that was committed - as on SQL Server, where rolling back such a transaction reports <see cref="SqlTransactionCompletedNoLongerUsableString"/>, or the lost connection itself escapes as SqlClient's transport-level error (<see cref="SqlClientTransportLevelErrorString"/>) - thrown by the rollback, a command or a query. One case can't be told apart from a connection lost before the commit: a connection lost while a commit was on its way, after the server had applied it. The commit is reported as failed, and the action is retried although its work was committed, so the retry repeats that work. The error is the same in both cases, and the unit of work doesn't ask the server which happened, so an action that must not be repeated has to guard against it itself.
        /// A primary key violation is retried at most <see cref="MaxPKViolationRetries"/> times in one execution of the policy; when it recurs after that, the policy stops retrying and the execution fails with it. One that a command retried after a timeout ran into (<see cref="IsFailureAfterCommandRetry(Exception)"/>) isn't counted.
        /// A lost connection (<see cref="IsLostConnection(Exception)"/>) is retried at most <see cref="MaxConsecutiveLostConnectionRetries"/> times in a row in one execution of the policy; when it recurs after that, the policy logs an error and stops retrying, and the execution fails with it, marked (<see cref="IsFailureAfterLostConnectionRetriesExhausted(Exception)"/>). A failed attempt to open a connection (<see cref="IsFailedConnectionOpen(Exception)"/>) resets the count, so that an outage of the database or the network, which fails to open connections, is retried for as long as it lasts; no other failure counts or resets it, and neither does a lost connection in an attempt whose command or commit timed out. A connection lost on every attempt, each after it had opened, is most likely the action's own doing - a batch that ends its database session or crashes the database server each time it runs - and is not going to succeed. An execution nested in another one that stops this way ends the enclosing execution too, at its next failure.
        /// A partial commit failure (<see cref="UnitOfWork.IsPartialCommitFailure(Exception)"/>) is never handled, whatever its message or those of its inner exceptions, and neither is an exception that wraps one: the work its <see cref="UnitOfWork"/> committed cannot be rolled back, so retrying the action would repeat that work. The one exception is an <see cref="AggregateException"/> that also holds another, unrelated failure that the policy handles: it can be handled through that failure. No commit runs inside these policies in a way that produces one.
        /// <para>
        /// The policy owns the retries of the commands that run on its unit of work's transaction. A command wrap (<see cref="CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/>) attempts such a command once within an execution of this policy: after a timeout the database may have ended the transaction (PostgreSQL always does; SQL Server does on some errors that report a timeout, such as a wait for a memory grant), and where it hasn't, running the command again in it could send rows it already holds. The failure ends the attempt instead, the caller rolls the unit of work back, and the policy retries the whole of it in a new transaction. Each retry for a command timeout (<see cref="IsCommandTimeout(Exception)"/>, or a failure that ends an attempt in which such a command timed out, such as SQL Server's rollback reporting that a timeout broke the connection and ended the transaction) allows every such command <see cref="TimeoutSecondsToAddOnEachCommandRetryAttempt"/> seconds longer than the attempt before it, up to <see cref="MaxTimeoutSeconds"/> (<see cref="GetCommandTimeoutSeconds(int, bool)"/>); after <see cref="MaxTimeoutRetries"/> of them, the policy logs an error and stops retrying, and the execution fails with the timeout, marked (<see cref="IsFailureAfterTimeoutRetriesExhausted(Exception)"/>). A failure so marked is never handled, so an enclosing execution doesn't start the retries over. A failure to open a connection and a lost connection are not command timeouts, and are not counted against that limit: a failure to open a connection is retried however long a database stays unreachable, and a lost connection as long as it is not lost on <see cref="MaxConsecutiveLostConnectionRetries"/> consecutive attempts that each opened their connection.
        /// </para>
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy. Note - only those <typeparamref name="TException"/>s where the message or that of the InnerException (if one is present) contains one of the strings noted in the summary will be handled.</typeparam>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <param name="maxRetries">OPTIONAL: The maximum number of times an action may be retried. If not specified, the maximum is effectively unlimited. Within it, a primary key violation is retried at most <see cref="MaxPKViolationRetries"/> times, a command timeout at most <see cref="MaxTimeoutRetries"/> times, and a lost connection at most <see cref="MaxConsecutiveLostConnectionRetries"/> times in a row.</param>
        /// <param name="retryTimeouts">OPTIONAL: Whether an exception reporting a timeout is retried. If not specified, it is. Pass <c>false</c> for an action whose commands were already given the longest timeout any attempt can have - a database maintenance statement run through a single-attempt <see cref="BaseRepository{T}"/>: repeating a command that ran out of time gives it no more time to finish, so a retry only prolongs the wait. The other failures listed above - a deadlock, a failure to open a connection, a lost connection, and the rest - are still retried; a failure that matches none of them never is. On PostgreSQL a statement stopped by a lock_timeout or statement_timeout reports a timeout, so it is not retried either. A command on the unit of work's transaction is still attempted once, so its timeout ends the execution - unless the caller's rollback fails and replaces it with a failure that is retried, such as SQL Server's "This SqlTransaction has completed".</param>
        public static AsyncPolicyWrap CreateAsyncRetryPolicyForDatabaseTransactions<TException>(Logger logger, int maxRetries = 1000000, bool retryTimeouts = true) where TException : Exception
        {
            var asyncRetryPolicy = Policy
                .Handle<TException>(exception =>
                    MatchesRetryableMessage(exception, DeadlockString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, PostgreSQLDeadlockString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenConnectionString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenPostgreSQLConnectionString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenSqlServerConnectionString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, PKViolationString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionAbortedString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionCannotBeCommittedString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionCompletedNoLongerUsableString))
                .Or<TException>(exception =>
                    retryTimeouts && MatchesRetryableMessage(exception, TimeoutString))
                .Or<TException>(exception =>
                    retryTimeouts && MatchesRetryableMessage(exception, TimeoutString2))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, CommandAlreadyInProgressString))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, ConnectionIsBusyString))
                .Or<TException>(exception =>
                    MatchesRetryableLostPostgreSQLConnection(exception))
                .Or<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlClientTransportLevelErrorString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, DeadlockString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, PostgreSQLDeadlockString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenConnectionString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenPostgreSQLConnectionString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, ErrorOccurredWhileGettingOpenSqlServerConnectionString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, PKViolationString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionAbortedString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionCannotBeCommittedString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlTransactionCompletedNoLongerUsableString))
                .OrInner<TException>(exception =>
                    retryTimeouts && MatchesRetryableMessage(exception, TimeoutString))
                .OrInner<TException>(exception =>
                    retryTimeouts && MatchesRetryableMessage(exception, TimeoutString2))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, CommandAlreadyInProgressString))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, ConnectionIsBusyString))
                .OrInner<TException>(exception =>
                    MatchesRetryableLostPostgreSQLConnection(exception))
                .OrInner<TException>(exception =>
                    MatchesRetryableMessage(exception, SqlClientTransportLevelErrorString))
                .WaitAndRetryAsync(
                    retryCount: maxRetries,
                    sleepDurationProvider: (retryAttempt) =>
                    {
                        // Set the delay time before retrying based on the retry attempt number.
                        int sleepDurationSeconds = retryAttempt + 1;
                        if (sleepDurationSeconds > MaxTransactionRetryAttemptDelaySeconds)
                        {
                            sleepDurationSeconds = MaxTransactionRetryAttemptDelaySeconds;
                        }
                        var jitterer = new Random();
                        int sleepDurationMilliseconds = sleepDurationSeconds * 1000 + jitterer.Next(0, 3000);
                        var sleepDuration = TimeSpan.FromMilliseconds(sleepDurationMilliseconds);
                        return sleepDuration;
                    },
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        ExceptionHelper exceptionHelper = new();
                        if (attemptNumber == 1)
                        {
                            // The count starts again at each execution's first retry, so that one action's primary key violations never
                            // use up another's retries, even when a caller passes the same Context to both.
                            context.Remove(PollyContextKeyPKViolationRetryCount);
                        }
                        var pkViolationRetryText = "";
                        if (ReportsPKViolation(exception) && IsFailureAfterCommandRetry(exception) == false)
                        {
                            var pkViolationRetries = context.TryGetValue(PollyContextKeyPKViolationRetryCount, out var pkViolationRetryCount) ? (int)pkViolationRetryCount : 0;
                            if (pkViolationRetries >= MaxPKViolationRetries)
                            {
                                // Throwing from here ends the execution with the exception, instead of scheduling another attempt.
                                exceptionHelper.LogException(exception, NLogLogLevelName.Error, $"Primary key violation of type \'{exception.GetType().Name}\' with message \'{exception.Message}\' detected within a transaction again, after {pkViolationRetries} retries. A duplicate key that recurs on every attempt, other than on the retry of a command that timed out, is not transient, so the transaction will not be retried.");
                                ExceptionDispatchInfo.Capture(exception).Throw();
                            }
                            context[PollyContextKeyPKViolationRetryCount] = pkViolationRetries + 1;
                            pkViolationRetryText = $"; primary key violation retry {pkViolationRetries + 1} of {MaxPKViolationRetries}";
                        }
                        var timeoutRetryText = "";
                        var transactionExecution = context.TryGetValue(PollyContextKeyTransactionExecution, out var transactionExecutionValue) ? transactionExecutionValue as TransactionExecution : null;
                        var commandTimeoutInAttempt = transactionExecution?.CommandTimeoutInAttempt;
                        if (transactionExecution != null)
                        {
                            transactionExecution.CommandTimeoutInAttempt = null;
                        }
                        // A commit that failed is never counted (IsCommandTimeout), even after a command's timeout that the action handled.
                        var exceptionIsCommandTimeout = IsCommandTimeout(exception);
                        var isCommandTimeout = exceptionIsCommandTimeout || (commandTimeoutInAttempt != null && UnitOfWork.IsCommitFailure(exception) == false);
                        // When another failure replaced the timeout, name the timeout too: it says which statement needs more time.
                        var replacedTimeoutText = isCommandTimeout && exceptionIsCommandTimeout == false && commandTimeoutInAttempt != null ? $"; the attempt's database command timeout, of type \'{commandTimeoutInAttempt.GetType().Name}\' with message \'{commandTimeoutInAttempt.Message}\', ended the transaction" : "";
                        if (retryTimeouts && isCommandTimeout && transactionExecution != null)
                        {
                            if (transactionExecution.TimeoutRetries >= MaxTimeoutRetries)
                            {
                                // Throwing from here ends the execution with the exception, instead of scheduling another attempt.
                                MarkAsTimeoutRetriesExhausted(exception);
                                var failureText = exceptionIsCommandTimeout ? $"Database command timeout of type \'{exception.GetType().Name}\' with message \'{exception.Message}\'" : $"Database command timeout of type \'{commandTimeoutInAttempt.GetType().Name}\' with message \'{commandTimeoutInAttempt.Message}\' (the attempt then failed with an exception of type \'{exception.GetType().Name}\' with message \'{exception.Message}\')";
                                exceptionHelper.LogException(exception, NLogLogLevelName.Error, $"{failureText} detected within a transaction again, after {transactionExecution.TimeoutRetries} retries, which extended the timeout of each command on the transaction by {TimeoutSecondsToAddOnEachCommandRetryAttempt * transactionExecution.TimeoutRetries} seconds in all (to at most {MaxTimeoutSeconds} seconds). A command that still times out is not going to finish, so the transaction will not be retried.");
                                ExceptionDispatchInfo.Capture(exception).Throw();
                            }
                            transactionExecution.TimeoutRetries++;
                            timeoutRetryText = $"; timeout retry {transactionExecution.TimeoutRetries} of {MaxTimeoutRetries}, which extends the timeout of each command on the transaction by {TimeoutSecondsToAddOnEachCommandRetryAttempt * transactionExecution.TimeoutRetries} seconds (to at most {MaxTimeoutSeconds} seconds)";
                        }
                        // The attempt's commit failure, read and cleared as the command timeout is: it is the attempt's, and no later one's.
                        var commitFailureInAttempt = transactionExecution?.CommitFailureInAttempt;
                        if (transactionExecution != null)
                        {
                            transactionExecution.CommitFailureInAttempt = null;
                        }
                        var lostConnectionRetryText = "";
                        if (transactionExecution != null)
                        {
                            if (transactionExecution.LostConnectionRetriesExhausted)
                            {
                                // A nested execution stopped retrying a lost connection and its marked failure was replaced by this one, so this execution ends too: another
                                // lost connection would start the count again, and the nested execution's cap would apply to each attempt of this one in turn.
                                MarkAsLostConnectionRetriesExhausted(exception);
                                exceptionHelper.LogException(exception, NLogLogLevelName.Error, $"Failure of type \'{exception.GetType().Name}\' with message \'{exception.Message}\' detected within a transaction after a transaction nested within it stopped retrying because it lost its database connection on {MaxConsecutiveLostConnectionRetries + 1} consecutive attempts, each after its connection had opened. The transaction will not be retried.");
                                ExceptionDispatchInfo.Capture(exception).Throw();
                            }
                            else if (IsFailedConnectionOpen(exception))
                            {
                                // An outage of the database or the network: a connection that fails to open is not what this count is for.
                                transactionExecution.ConsecutiveLostConnections = 0;
                            }
                            else if (IsLostConnection(exception) && isCommandTimeout == false && CommitTimedOutInAttempt(commitFailureInAttempt) == false)
                            {
                                if (transactionExecution.ConsecutiveLostConnections >= MaxConsecutiveLostConnectionRetries)
                                {
                                    // Throwing from here ends the execution with the exception, instead of scheduling another attempt. Every enclosing execution ends with it.
                                    for (var execution = transactionExecution; execution != null; execution = execution.Enclosing)
                                    {
                                        execution.LostConnectionRetriesExhausted = true;
                                    }
                                    MarkAsLostConnectionRetriesExhausted(exception);
                                    exceptionHelper.LogException(exception, NLogLogLevelName.Error, $"Lost connection of type \'{exception.GetType().Name}\' with message \'{exception.Message}\' detected within a transaction again: the action lost its database connection on {transactionExecution.ConsecutiveLostConnections + 1} consecutive attempts, each after its connection had opened, with no failed connection attempt in between. An outage of the database or the network shows failed connection attempts, which reset this count, so the likeliest cause is the action itself, for example a batch that ends its database session or crashes the database server each time it runs. A server crash ends every session on that server, though, so another service\'s failure can also be the cause. The transaction will not be retried.");
                                    ExceptionDispatchInfo.Capture(exception).Throw();
                                }
                                transactionExecution.ConsecutiveLostConnections++;
                                lostConnectionRetryText = $"; lost connection retry {transactionExecution.ConsecutiveLostConnections} of {MaxConsecutiveLostConnectionRetries}, each after connecting successfully";
                            }
                        }
                        context[PollyContextKeyRetryAttemptNumber] = attemptNumber;
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, $"Transient exception of type \'{exception.GetType().Name}\' with message \'{exception.Message}\' detected within a transaction. Retrying transaction in {sleepDuration} (attempt {attemptNumber} of {maxRetries}{pkViolationRetryText}{timeoutRetryText}{lostConnectionRetryText}{replacedTimeoutText}).");
                    }
                 );
            return Policy.WrapAsync(new AsyncPolicyToScopeTransactionExecutions(), asyncRetryPolicy);
        }

        /// <summary>
        /// A policy that runs once for each execution of the transaction policy, outside its retries: it gives the execution a new <see cref="TransactionExecution"/>, in the <see cref="Context"/> for the retry policy and in <see cref="currentTransactionExecution"/> for the commands of every attempt, and puts back the enclosing execution's, if any, when it ends. Executions with and without a result go through the same implementation.
        /// </summary>
        sealed class AsyncPolicyToScopeTransactionExecutions : AsyncPolicy
        {
            protected override async Task<TResult> ImplementationAsync<TResult>(Func<Context, CancellationToken, Task<TResult>> action, Context context, CancellationToken cancellationToken, bool continueOnCapturedContext)
            {
                var enclosingTransactionExecution = currentTransactionExecution.Value;
                var transactionExecution = new TransactionExecution { Enclosing = enclosingTransactionExecution };
                var hadPreviousContextValue = context.TryGetValue(PollyContextKeyTransactionExecution, out var previousContextValue);
                context[PollyContextKeyTransactionExecution] = transactionExecution;
                currentTransactionExecution.Value = transactionExecution;
                try
                {
                    return await action(context, cancellationToken).ConfigureAwait(continueOnCapturedContext);
                }
                finally
                {
                    currentTransactionExecution.Value = enclosingTransactionExecution;
                    // A Context shared with an enclosing execution gets that execution's state back, so that its retry policy reads its own count and not this one's.
                    if (hadPreviousContextValue)
                    {
                        context[PollyContextKeyTransactionExecution] = previousContextValue;
                    }
                    else
                    {
                        context.Remove(PollyContextKeyTransactionExecution);
                    }
                }
            }
        }

        /// <summary>
        /// Records the failure of the commit of a unit of work (<see cref="UnitOfWork.CommitAsync"/>) that is not a partial commit failure, in the execution of the transaction policy within which it ran, if any, so that the policy can tell, whatever failure then ends the attempt, that the attempt's commit failed, and how (<see cref="TransactionExecution.CommitFailureInAttempt"/>).
        /// </summary>
        /// <param name="exception">The failure of the commit.</param>
        internal static void RecordCommitFailureInAttempt(Exception exception)
        {
            var transactionExecution = currentTransactionExecution.Value;
            if (transactionExecution != null)
            {
                transactionExecution.CommitFailureInAttempt = exception;
            }
        }

        /// <summary>
        /// Creates a <see cref="Context"/> for one execution of a command wrap (<see cref="CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/>), saying whether the command runs on a unit of work's transaction (<c>true</c>) or on a standalone connection, in a transaction of its own (<c>false</c>).
        /// </summary>
        /// <param name="usesUnitOfWorkTransaction">Whether the command runs on a unit of work's transaction.</param>
        public static Context CreateDatabaseCommandContext(bool usesUnitOfWorkTransaction)
        {
            var context = new Context();
            context[PollyContextKeyUsesUnitOfWorkTransaction] = usesUnitOfWorkTransaction;
            return context;
        }

        /// <summary>
        /// The timeout, in seconds, for a database command whose own timeout is <paramref name="initialTimeoutSeconds"/>. A command on a unit of work's transaction (<paramref name="usesUnitOfWorkTransaction"/>), within an execution of the transaction policy that has retried its action because of command timeouts, is allowed <see cref="TimeoutSecondsToAddOnEachCommandRetryAttempt"/> seconds longer for each of those retries. The timeout is at most <see cref="MaxTimeoutSeconds"/>. For code that runs a command on the unit of work's connection without a command wrap.
        /// </summary>
        /// <param name="initialTimeoutSeconds">The command's own timeout, in seconds.</param>
        /// <param name="usesUnitOfWorkTransaction">Whether the command runs on a unit of work's transaction.</param>
        public static int GetCommandTimeoutSeconds(int initialTimeoutSeconds, bool usesUnitOfWorkTransaction)
        {
            var timeoutRetries = usesUnitOfWorkTransaction ? currentTransactionExecution.Value?.TimeoutRetries ?? 0 : 0;
            return ExtendedTimeoutSeconds(initialTimeoutSeconds, timeoutRetries);
        }

        /// <summary>
        /// Runs <paramref name="commands"/>: code that runs database commands on a unit of work's transaction without a command wrap, each with the timeout <see cref="GetCommandTimeoutSeconds(int, bool)"/> gives it. A command timeout among them, within an execution of the transaction policy, is recorded in that execution (<see cref="TransactionExecution.CommandTimeoutInAttempt"/>), as a command wrap records its command's, so that the policy counts the attempt as a command timeout whatever failure ends it: on SQL Server, a timeout can break the connection, and the caller's rollback then fails with a lost connection, which replaces the timeout. Outside such an execution it only runs them.
        /// </summary>
        /// <param name="commands">The code that runs the commands.</param>
        public static async Task<TResult> RunCommandsOnUnitOfWorkTransactionAsync<TResult>(Func<Task<TResult>> commands)
        {
            var transactionExecution = currentTransactionExecution.Value;
            try
            {
                return await commands();
            }
            catch (Exception exception) when (transactionExecution != null && IsCommandTimeout(exception))
            {
                transactionExecution.CommandTimeoutInAttempt = exception;
                throw;
            }
        }

        /// <summary>
        /// <see cref="RunCommandsOnUnitOfWorkTransactionAsync{TResult}(Func{Task{TResult}})"/> for commands that return nothing.
        /// </summary>
        /// <param name="commands">The code that runs the commands.</param>
        public static Task RunCommandsOnUnitOfWorkTransactionAsync(Func<Task> commands)
        {
            return RunCommandsOnUnitOfWorkTransactionAsync(async () =>
            {
                await commands();
                return true;
            });
        }

        /// <summary>
        /// <paramref name="initialTimeoutSeconds"/> plus <see cref="TimeoutSecondsToAddOnEachCommandRetryAttempt"/> for each of the <paramref name="extensions"/>, at most <see cref="MaxTimeoutSeconds"/>.
        /// </summary>
        static int ExtendedTimeoutSeconds(int initialTimeoutSeconds, int extensions)
        {
            long timeoutSeconds = initialTimeoutSeconds + ((long)TimeoutSecondsToAddOnEachCommandRetryAttempt * extensions);
            return timeoutSeconds > MaxTimeoutSeconds ? MaxTimeoutSeconds : (int)timeoutSeconds;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/> is a database command that timed out: it, or an exception nested within it, reports a timeout (<see cref="TimeoutString"/> or <see cref="TimeoutString2"/>), and none is a failure to open a connection (the three ErrorOccurredWhileGettingOpen strings), a lost PostgreSQL connection (<see cref="IsLostPostgreSQLConnection(Exception)"/>, which includes PostgreSQL's idle session timeout), PostgreSQL ending a session left idle in a transaction (25P03), or SqlClient's transport-level error (<see cref="SqlClientTransportLevelErrorString"/>, which a network timeout can cause), or a commit that failed (<see cref="UnitOfWork.IsCommitFailure(Exception)"/>). Those report a timeout too, but a longer command timeout does nothing for them, so they are not counted against <see cref="MaxTimeoutRetries"/>: a database that stays unreachable, or slow to commit, has to be retried for as long as it takes. (A lost connection is counted against its own limit, <see cref="MaxConsecutiveLostConnectionRetries"/>, but not when the attempt's command or commit timed out.) A server-side wait that runs out of time - for a memory grant, or a lock under a lock timeout - is a command timeout.
        /// </summary>
        public static bool IsCommandTimeout(Exception exception)
        {
            var nestedExceptions = UnitOfWork.ExceptionAndNestedExceptions(exception).ToList();
            var reportsTimeout = nestedExceptions.Any(nestedException => nestedException.Message.ToLower().Contains(TimeoutString) || nestedException.Message.ToLower().Contains(TimeoutString2));
            var isNotACommandTimeout = nestedExceptions.Any(nestedException =>
                nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenConnectionString)
                || nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenPostgreSQLConnectionString)
                || nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenSqlServerConnectionString)
                || nestedException.Message.ToLower().Contains(SqlClientTransportLevelErrorString)
                || IsLostPostgreSQLConnection(nestedException)
                || (nestedException is PostgresException postgresException && postgresException.SqlState == PostgreSQLIdleInTransactionSessionTimeoutSqlState)
                || nestedException.Data.Contains(UnitOfWork.CommitFailureDataKey));
            return reportsTimeout && isNotACommandTimeout == false;
        }

        /// <summary>
        /// <see cref="IsCommandTimeout(Exception)"/> for <see cref="ClassifyMaintenanceStatementFailure(Exception)"/>, with the same exclusions, except that the timeout text (<see cref="TimeoutString"/> or <see cref="TimeoutString2"/>) is looked for only in exceptions that are neither an SqlException nor a PostgresException. Those are told apart by their error numbers and SQLSTATEs, which the classifier has already checked; their messages are the database's, and can name an object of the user's whose name contains "timeout".
        /// </summary>
        static bool IsCommandTimeoutOutsideProviderErrors(Exception exception)
        {
            var nestedExceptions = UnitOfWork.ExceptionAndNestedExceptions(exception).ToList();
            var reportsTimeout = nestedExceptions.Any(nestedException => nestedException is not SqlException && nestedException is not PostgresException
                && (nestedException.Message.ToLower().Contains(TimeoutString) || nestedException.Message.ToLower().Contains(TimeoutString2)));
            var isNotACommandTimeout = nestedExceptions.Any(nestedException =>
                nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenConnectionString)
                || nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenPostgreSQLConnectionString)
                || nestedException.Message.ToLower().Contains(ErrorOccurredWhileGettingOpenSqlServerConnectionString)
                || nestedException.Message.ToLower().Contains(SqlClientTransportLevelErrorString)
                || IsLostPostgreSQLConnection(nestedException)
                || (nestedException is PostgresException postgresException && postgresException.SqlState == PostgreSQLIdleInTransactionSessionTimeoutSqlState)
                || nestedException.Data.Contains(UnitOfWork.CommitFailureDataKey));
            return reportsTimeout && isNotACommandTimeout == false;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is the failure with which an execution of the transaction policy stopped retrying after <see cref="MaxTimeoutRetries"/> timeout retries. Code that would otherwise carry on after a failed database action should rethrow it, as it rethrows a lost connection: the database action cannot be completed. Code that carries on after a failed step should use <see cref="IsFailureAfterRetriesExhausted(Exception)"/>, which includes the failure after the lost connection retries were exhausted too.
        /// </summary>
        public static bool IsFailureAfterTimeoutRetriesExhausted(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException => nestedException.Data.Contains(TimeoutRetriesExhaustedDataKey));
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is the failure with which an execution of the transaction policy stopped retrying after <see cref="MaxConsecutiveLostConnectionRetries"/> consecutive lost connections. Code that would otherwise carry on after a failed database action should rethrow it, as it rethrows a lost connection: the database action cannot be completed.
        /// </summary>
        public static bool IsFailureAfterLostConnectionRetriesExhausted(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException => nestedException.Data.Contains(LostConnectionRetriesExhaustedDataKey));
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is the failure with which an execution of the transaction policy stopped retrying, because its timeout retries (<see cref="IsFailureAfterTimeoutRetriesExhausted(Exception)"/>) or its consecutive lost connection retries (<see cref="IsFailureAfterLostConnectionRetriesExhausted(Exception)"/>) were exhausted. Code that would otherwise carry on after a failed database action should rethrow it: the database action cannot be completed.
        /// </summary>
        public static bool IsFailureAfterRetriesExhausted(Exception exception)
        {
            return IsFailureAfterTimeoutRetriesExhausted(exception) || IsFailureAfterLostConnectionRetriesExhausted(exception);
        }

        // SQL Server error numbers that ClassifyMaintenanceStatementFailure recognises. SqlClient translates its own messages into the
        // process's UI culture (its command timeout's French text has no "timeout" in it), so these are told apart by number, never by text.
        const int SqlServerCommandTimeoutErrorNumber = -2;
        const int SqlServerLockTimeoutErrorNumber = 1222;
        const int SqlServerDatabaseReadOnlyErrorNumber = 3906;
        // The lowest SQL Server severity that is no longer the statement's own: 17 and above are insufficient resources (a full log or
        // filegroup, out of memory), and from 20 fatal errors, corruption among them.
        const int SqlServerLowestDatabaseWideErrorClass = 17;
        // PostgreSQL SQLSTATE classes (the first two characters) that ClassifyMaintenanceStatementFailure treats as the run's, not the statement's.
        static readonly string[] PostgreSQLRunEndingSqlStateClasses =
        [
            "08", // connection exception
            "53", // insufficient resources: disk full, out of memory, too many connections
            "57", // operator intervention: statement_timeout or a cancel (57014), a shutdown, the database starting up (57P03)
            "58", // system error: I/O
            "XX"  // internal error, corruption among them
        ];

        /// <summary>
        /// Says what the failure of one database maintenance statement - one index's REBUILD, REORGANIZE or REINDEX, the drop of a leftover index, or one table's UPDATE STATISTICS, ANALYZE, VACUUM or VACUUM (ANALYZE) - means for its run (<see cref="MaintenanceStatementFailureScope"/>). A failure belongs to the one statement only when every rule below allows it; the first rule that doesn't makes it <see cref="MaintenanceStatementFailureScope.RunEnding"/>, which is what every failure used to be.
        /// <list type="number">
        /// <item>A <see cref="DbException"/> (SqlClient's SqlException, Npgsql's PostgresException) is in the chain (<see cref="UnitOfWork.ExceptionAndNestedExceptions(Exception)"/>): the database refused the statement. Anything else - a bug, the statement builders' check of an identifier - is not the database's, and ends the run.</item>
        /// <item>No <see cref="OperationCanceledException"/> (a stop, or <see cref="BaseRepository{T}"/>'s wrapped cancellation) or <see cref="AdapterDatabaseConnectionException"/> is in the chain, and it is not the failure after the timeout retries or the consecutive lost connection retries were exhausted (<see cref="IsFailureAfterRetriesExhausted(Exception)"/>). A stop has to stop the run; the other two say the database can't be reached or won't finish.</item>
        /// <item>It is not a connection-level failure as the retry policies define one: a failure to open a connection (the three ErrorOccurredWhileGettingOpen strings), SqlClient's transport-level error (<see cref="SqlClientTransportLevelErrorString"/>), <see cref="ConnectionIsBusyString"/>, <see cref="CommandAlreadyInProgressString"/>, a lost PostgreSQL connection (<see cref="IsLostPostgreSQLConnection(Exception)"/>), PostgreSQL ending a session idle in a transaction (25P03) or one whose transaction outlasted transaction_timeout (25P04, PostgreSQL 17 and later: a timeout that ends the session, so it ends the run like any timeout other than a lock timeout), or a PostgreSQL error of class 08 (connection exception). The next statement would meet the same connection problem.</item>
        /// <item>It is not database-wide: no SqlError in an SqlException's <c>Errors</c> has a severity (class) of 17 or more - insufficient resources such as a full log or filegroup or memory, and from 20 fatal errors, corruption among them - judged on the highest class among them, and none is 3906 (the database is read-only, severity 16); no PostgresException is of class 53 (insufficient resources: disk full, out of memory, too many connections), 57 (operator intervention: statement_timeout or a cancel, 57014; a shutdown; the database starting up, 57P03), 58 (system or I/O error) or XX (internal error, corruption among them), or is 25006 (a read-only transaction). Every later statement would fail the same way.</item>
        /// <item>It is not a timeout, except a lock timeout. A lock timeout is recognised by its code alone - an SqlError numbered 1222, or PostgreSQL's 55P03 (lock_not_available, also what NOWAIT reports) - and makes the failure <see cref="MaintenanceStatementFailureScope.ThisTableLocked"/>: another session holds a lock on the statement's table, so the table's other statements would wait for it too, while other tables can still be maintained. It is checked before the other timeout rules, since its message reports a timeout. Then an SqlError numbered -2 (SqlClient's command timeout, whatever language its message is in) ends the run, and so does any other failure that <see cref="IsCommandTimeout(Exception)"/> would call a command timeout, judged on the messages of the exceptions in the chain other than an SqlException or a PostgresException (<see cref="IsCommandTimeoutOutsideProviderErrors(Exception)"/>): whether those two are a timeout is judged by their error numbers and SQLSTATEs alone, never by their message text, which is the database's and can name an object whose name contains "timeout". The statement was given the longest timeout any attempt can have, so a statement that runs out of it is stuck, and the run must not go on to wait an hour for the next. So does an NpgsqlException that is not a PostgresException: a client-side failure, whose only case that isn't a lost connection is Npgsql's own timeout.</item>
        /// </list>
        /// What remains is <see cref="MaintenanceStatementFailureScope.ThisObject"/>: a server error of severity 16 or less, or a PostgreSQL error outside the classes above, on this statement - a paused resumable index operation, a read-only filegroup, a missing permission, a deadlock still failing after the maintenance statements' retries, an error raised by an index expression or a trigger. The run-ending rules all lead to the same outcome, so their order among themselves changes nothing; what matters is that all of them are checked before a lock timeout is let through.
        /// <para>
        /// This never returns <see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/>. Level 1 classifies its table statements with <see cref="ClassifyLevel1TableStatementFailure(Exception)"/>, which calls a timeout the table's.
        /// </para>
        /// </summary>
        /// <param name="exception">The exception with which the statement failed, as the caller caught it.</param>
        public static MaintenanceStatementFailureScope ClassifyMaintenanceStatementFailure(Exception exception)
        {
            return ClassifyMaintenanceStatementFailureCore(exception, timeoutIsTheTables: false);
        }

        /// <summary>
        /// Says what the failure of one Level 1 table's statement - UPDATE STATISTICS, ANALYZE, VACUUM or VACUUM (ANALYZE) - means for its run: as <see cref="ClassifyMaintenanceStatementFailure(Exception)"/> does, except that a timeout other than a lock timeout is <see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/> rather than <see cref="MaintenanceStatementFailureScope.RunEnding"/>. Those timeouts are:
        /// <list type="bullet">
        /// <item>a PostgresException 57014 (query_canceled): a statement_timeout set for the adapter's login or database, or a cancel of the statement - an administrator's pg_cancel_backend, or a Cancel in a tool such as pgAdmin. Only exactly 57014 is excluded from rule 4's class 57: the server ending the session (57P01), a crash of another server process (57P02), the database starting up (57P03) and an idle session timeout (57P05) still end the run.</item>
        /// <item>a PostgresException 25P04: PostgreSQL 17's transaction_timeout, which ends the session as well as the statement. Rule 3 no longer calls it connection-level, since each Level 1 statement runs on a connection of its own: the next table's statement opens a new one, and if the database can't be reached, that open fails and ends the run.</item>
        /// <item>an SqlError numbered -2 (SqlClient's command timeout), and any other failure that <see cref="IsCommandTimeoutOutsideProviderErrors(Exception)"/> calls a command timeout - Npgsql's own command timeout among them, an NpgsqlException that is not a PostgresException whose inner exception is a <see cref="TimeoutException"/>. Any other NpgsqlException that is not a PostgresException still ends the run. A maintenance statement's Npgsql command timeout reaches this without its NpgsqlException: the single-attempt <see cref="BaseRepository{T}"/>'s command retry policy (<see cref="CreateAsyncRetryPolicyForDatabaseCommandTimeouts{TException}(int, Logger)"/>) matches the timeout text of the TimeoutException inside it and, giving up, rethrows that TimeoutException alone, which <see cref="BaseRepository{T}"/> then wraps in a <see cref="DatabaseConnectionException"/>. So here rule 1 also accepts a chain with no <see cref="DbException"/> that holds a <see cref="DatabaseConnectionException"/> whose inner exception is of type <see cref="TimeoutException"/> exactly; every later rule still applies to it, and this rule calls it the table's timeout by that shape, whatever its message says.</item>
        /// </list>
        /// Everything else is classified as <see cref="ClassifyMaintenanceStatementFailure(Exception)"/> classifies it: a stop or cancellation of the adapter's own (which never reaches a Level 1 statement as a 57014: the adapter passes no cancellation token to the statement, and a cancellation by token arrives as an <see cref="OperationCanceledException"/>), an unreachable database, exhausted timeout retries, a failure that isn't the database's (other than that wrapped TimeoutException), a failure to open a connection, a lost connection, 25P03 and class 08, a database-wide error, and SQL Server's severity 17 and over and 3906, all still end the run; a lock timeout is still <see cref="MaintenanceStatementFailureScope.ThisTableLocked"/>, checked first.
        /// <para>
        /// A Level 1 statement runs outside the maintenance pause, so a timeout costs only time: what the table's statement used of it, which the caller counts towards the run's limit on the time its timed-out statements take. One table that times out on every run - a statement_timeout shorter than its maintenance, on a large table - used to end Level 1 at it, on every run, so the tables after it were never maintained.
        /// </para>
        /// </summary>
        /// <param name="exception">The exception with which the statement failed, as the caller caught it.</param>
        public static MaintenanceStatementFailureScope ClassifyLevel1TableStatementFailure(Exception exception)
        {
            return ClassifyMaintenanceStatementFailureCore(exception, timeoutIsTheTables: true);
        }

        /// <summary>
        /// The rules of <see cref="ClassifyMaintenanceStatementFailure(Exception)"/>; with <paramref name="timeoutIsTheTables"/>, those of <see cref="ClassifyLevel1TableStatementFailure(Exception)"/>, which differ only in the timeouts.
        /// </summary>
        /// <param name="exception">The exception with which the statement failed, as the caller caught it.</param>
        /// <param name="timeoutIsTheTables">Whether a timeout other than a lock timeout is the table's (<see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/>) rather than the run's.</param>
        static MaintenanceStatementFailureScope ClassifyMaintenanceStatementFailureCore(Exception exception, bool timeoutIsTheTables)
        {
            var nestedExceptions = UnitOfWork.ExceptionAndNestedExceptions(exception).ToList();
            var sqlErrors = nestedExceptions.OfType<SqlException>().SelectMany(sqlException => sqlException.Errors.Cast<SqlError>()).ToList();
            var postgresSqlStates = nestedExceptions.OfType<PostgresException>().Select(postgresException => postgresException.SqlState ?? string.Empty).ToList();

            // 1. The database refused the statement. For a Level 1 table's statement, so did Npgsql's command timeout, which the single-attempt
            // repository's command retry policy rethrows as its inner TimeoutException alone, and BaseRepository wraps.
            var hasDbException = nestedExceptions.Any(nestedException => nestedException is DbException);
            var isRepositoryWrappedTimeout = timeoutIsTheTables && hasDbException == false
                && nestedExceptions.OfType<DatabaseConnectionException>().Any(wrapper => wrapper.InnerException?.GetType() == typeof(TimeoutException));
            if (hasDbException == false && isRepositoryWrappedTimeout == false)
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }

            // 2. A stop or cancellation, an unreachable database, or a statement that has already been retried for as long as it should be.
            if (nestedExceptions.Any(nestedException => nestedException is OperationCanceledException or AdapterDatabaseConnectionException) || IsFailureAfterRetriesExhausted(exception))
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }

            // 3. A connection-level failure. For a Level 1 table's statement, 25P04 (transaction_timeout) is a timeout of the table's instead: the
            // session it ends was the statement's own, and the next table's statement opens another.
            var isConnectionLevelFailure = nestedExceptions.Any(nestedException =>
            {
                var message = nestedException.Message.ToLower();
                return message.Contains(ErrorOccurredWhileGettingOpenConnectionString)
                    || message.Contains(ErrorOccurredWhileGettingOpenPostgreSQLConnectionString)
                    || message.Contains(ErrorOccurredWhileGettingOpenSqlServerConnectionString)
                    || message.Contains(SqlClientTransportLevelErrorString)
                    || message.Contains(ConnectionIsBusyString)
                    || message.Contains(CommandAlreadyInProgressString)
                    || IsLostPostgreSQLConnection(nestedException);
            }) || postgresSqlStates.Any(sqlState => sqlState == PostgreSQLIdleInTransactionSessionTimeoutSqlState || (sqlState == PostgreSQLTransactionTimeoutSqlState && timeoutIsTheTables == false) || sqlState.StartsWith("08", StringComparison.Ordinal));
            if (isConnectionLevelFailure)
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }

            // 4. A database-wide error.
            // The 3906 rule has no test: a real 3906 needs a read-only database, RAISERROR can't raise it, and SqlException has no public constructor (the tests don't build one by reflection).
            var highestSqlErrorClass = sqlErrors.Count == 0 ? 0 : sqlErrors.Max(sqlError => (int)sqlError.Class);
            if (highestSqlErrorClass >= SqlServerLowestDatabaseWideErrorClass || sqlErrors.Any(sqlError => sqlError.Number == SqlServerDatabaseReadOnlyErrorNumber))
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }
            // For a Level 1 table's statement, exactly 57014 (statement_timeout or a cancel) is left to rule 5; the rest of class 57 still ends the run.
            if (postgresSqlStates.Any(sqlState => sqlState == PostgresErrorCodes.ReadOnlySqlTransaction
                || (PostgreSQLRunEndingSqlStateClasses.Any(sqlStateClass => sqlState.StartsWith(sqlStateClass, StringComparison.Ordinal)) && (timeoutIsTheTables == false || sqlState != PostgresErrorCodes.QueryCanceled))))
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }

            // 5. A timeout: a lock timeout is the table's; every other timeout is the run's, or for a Level 1 table's statement the table's.
            if (sqlErrors.Any(sqlError => sqlError.Number == SqlServerLockTimeoutErrorNumber) || postgresSqlStates.Any(sqlState => sqlState == PostgresErrorCodes.LockNotAvailable))
            {
                return MaintenanceStatementFailureScope.ThisTableLocked;
            }
            if (sqlErrors.Any(sqlError => sqlError.Number == SqlServerCommandTimeoutErrorNumber) || IsCommandTimeoutOutsideProviderErrors(exception) || isRepositoryWrappedTimeout)
            {
                return timeoutIsTheTables ? MaintenanceStatementFailureScope.ThisTableTimedOut : MaintenanceStatementFailureScope.RunEnding;
            }
            if (timeoutIsTheTables && postgresSqlStates.Any(sqlState => sqlState == PostgresErrorCodes.QueryCanceled || sqlState == PostgreSQLTransactionTimeoutSqlState))
            {
                return MaintenanceStatementFailureScope.ThisTableTimedOut;
            }
            if (nestedExceptions.Any(nestedException => nestedException is NpgsqlException and not PostgresException))
            {
                return MaintenanceStatementFailureScope.RunEnding;
            }

            return MaintenanceStatementFailureScope.ThisObject;
        }

        /// <summary>
        /// Marks the <paramref name="exception"/>, and every exception nested within it, as the failure after the timeout retries were exhausted (<see cref="TimeoutRetriesExhaustedDataKey"/>).
        /// </summary>
        static void MarkAsTimeoutRetriesExhausted(Exception exception)
        {
            foreach (var nestedException in UnitOfWork.ExceptionAndNestedExceptions(exception))
            {
                nestedException.Data[TimeoutRetriesExhaustedDataKey] = true;
            }
        }

        /// <summary>
        /// Marks the <paramref name="exception"/>, and every exception nested within it, as the failure after the consecutive lost connection retries were exhausted (<see cref="LostConnectionRetriesExhaustedDataKey"/>).
        /// </summary>
        static void MarkAsLostConnectionRetriesExhausted(Exception exception)
        {
            foreach (var nestedException in UnitOfWork.ExceptionAndNestedExceptions(exception))
            {
                nestedException.Data[LostConnectionRetriesExhaustedDataKey] = true;
            }
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/> is how Npgsql reports a lost PostgreSQL connection: an <see cref="NpgsqlException"/> for a read, a write or a connection attempt that failed at the transport, whose inner exception is an <see cref="IOException"/> or a <see cref="SocketException"/>; or the server ending the session - by an administrator's command or a shutdown (57P01), after another server process crashed (57P02), or on its idle session timeout (57P05). Rolling back a transaction whose connection was lost then throws an <see cref="ObjectDisposedException"/> whose inner exception is that <see cref="NpgsqlException"/>, so the transaction policy looks for it among inner exceptions too. A failed connection attempt is retried either way: it usually reaches the policy inside <see cref="ConnectionProvider"/>'s wrapper, which is retried whatever it holds. A timeout is not a lost connection: Npgsql reports it with an inner <see cref="TimeoutException"/>, and whether it is retried is up to the timeout strings.
        /// </summary>
        static bool IsLostPostgreSQLConnection(Exception exception)
        {
            if (exception is PostgresException postgresException)
            {
                return postgresException.SqlState == PostgresErrorCodes.AdminShutdown
                    || postgresException.SqlState == PostgresErrorCodes.CrashShutdown
                    || postgresException.SqlState == PostgresErrorCodes.IdleSessionTimeout;
            }
            return exception is NpgsqlException && exception.InnerException is IOException or SocketException;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, reports a failure to open a connection: it carries one of the three ErrorOccurredWhileGettingOpen strings, which <see cref="ConnectionProvider"/> puts in the wrapper of every connection it fails to open, whatever the failure inside it looks like. What an ordinary outage of the database or the network looks like to the transaction policy, and what resets its count of consecutive lost connections (<see cref="MaxConsecutiveLostConnectionRetries"/>).
        /// </summary>
        static bool IsFailedConnectionOpen(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException =>
            {
                var message = nestedException.Message.ToLower();
                return message.Contains(ErrorOccurredWhileGettingOpenConnectionString)
                    || message.Contains(ErrorOccurredWhileGettingOpenPostgreSQLConnectionString)
                    || message.Contains(ErrorOccurredWhileGettingOpenSqlServerConnectionString);
            });
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is a connection lost after it had opened: a lost PostgreSQL connection (<see cref="IsLostPostgreSQLConnection(Exception)"/>), PostgreSQL ending a session left idle in a transaction (25P03), SqlClient's transport-level error (<see cref="SqlClientTransportLevelErrorString"/>), or SqlClient reporting that the transaction can no longer be used (<see cref="SqlTransactionCompletedNoLongerUsableString"/>), which is what rolling back the transaction of a lost SQL Server connection reports. What the transaction policy counts against <see cref="MaxConsecutiveLostConnectionRetries"/>, unless the attempt's command or commit timed out or a failed connection attempt (<see cref="IsFailedConnectionOpen(Exception)"/>) shows that the database could not be reached.
        /// </summary>
        static bool IsLostConnection(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException =>
            {
                var message = nestedException.Message.ToLower();
                return IsLostPostgreSQLConnection(nestedException)
                    || (nestedException is PostgresException postgresException && postgresException.SqlState == PostgreSQLIdleInTransactionSessionTimeoutSqlState)
                    || message.Contains(SqlClientTransportLevelErrorString)
                    || message.Contains(SqlTransactionCompletedNoLongerUsableString);
            });
        }

        /// <summary>
        /// Indicates whether the failure of an attempt's commit (<see cref="TransactionExecution.CommitFailureInAttempt"/>) reports a timeout (<see cref="TimeoutString"/> or <see cref="TimeoutString2"/>) without being a lost connection (<see cref="IsLostConnection(Exception)"/>). A commit that timed out can leave the SQL Server connection broken, so that the caller's rollback fails with a lost connection of its own; that attempt is not counted as one.
        /// </summary>
        static bool CommitTimedOutInAttempt(Exception commitFailureInAttempt)
        {
            if (commitFailureInAttempt == null)
            {
                return false;
            }
            var reportsTimeout = UnitOfWork.ExceptionAndNestedExceptions(commitFailureInAttempt).Any(nestedException => nestedException.Message.ToLower().Contains(TimeoutString) || nestedException.Message.ToLower().Contains(TimeoutString2));
            return reportsTimeout && IsLostConnection(commitFailureInAttempt) == false;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is a failure that ended an execution of <see cref="CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry{TException}(int, int, Logger)"/> after the wrap retried a command that timed out. Within a transaction, such a command can run into rows that its timed-out attempt had already written: a timeout leaves a SQL Server transaction open with what the command wrote before it, such as the batches a bulk copy had sent.
        /// </summary>
        public static bool IsFailureAfterCommandRetry(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException => nestedException.Data.Contains(FailureAfterCommandRetryDataKey));
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/> is a lost PostgreSQL connection (<see cref="IsLostPostgreSQLConnection(Exception)"/>) - never for a partial commit failure (<see cref="UnitOfWork.IsPartialCommitFailure(Exception)"/>), which must not be retried, nor for the failure after the timeout retries or the consecutive lost connection retries were exhausted (<see cref="IsFailureAfterRetriesExhausted(Exception)"/>), which an execution has already retried as long as it should be.
        /// </summary>
        static bool MatchesRetryableLostPostgreSQLConnection(Exception exception)
        {
            return UnitOfWork.IsPartialCommitFailure(exception) == false && IsFailureAfterRetriesExhausted(exception) == false && IsLostPostgreSQLConnection(exception);
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>'s message contains the <paramref name="text"/> - never for a partial commit failure (<see cref="UnitOfWork.IsPartialCommitFailure(Exception)"/>), which must not be retried, nor for the failure after the timeout retries or the consecutive lost connection retries were exhausted (<see cref="IsFailureAfterRetriesExhausted(Exception)"/>), which an execution has already retried as long as it should be.
        /// </summary>
        static bool MatchesRetryableMessage(Exception exception, string text)
        {
            return UnitOfWork.IsPartialCommitFailure(exception) == false && IsFailureAfterRetriesExhausted(exception) == false && exception.Message.ToLower().Contains(text);
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, reports a primary key violation (<see cref="PKViolationString"/>).
        /// </summary>
        static bool ReportsPKViolation(Exception exception)
        {
            return UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nestedException => nestedException.Message.ToLower().Contains(PKViolationString));
        }

        /// <summary>
        /// Creates an <see cref="AsyncTimeoutPolicy"/> wherein the timeout increases by <see cref="TimeoutSecondsToAddOnEachCommandRetryAttempt"/> with every attempt up to a maximum of <see cref="MaxTimeoutSeconds"/>. Once this maximum is reached, any subsequent attempts will have the timeout value set to this maximum. With an initial <paramref name="initialTimeoutSeconds"/> value of 30, the timeout values of 5 successive attempts (in seconds) would be: 30, 330, 630, 930, 1230. A command on a unit of work's transaction (<see cref="CreateDatabaseCommandContext(bool)"/>) starts from the timeout that the enclosing execution of the transaction policy allows it (<see cref="GetCommandTimeoutSeconds(int, bool)"/>), and within such an execution it has only that one attempt.
        /// </summary>
        /// <param name="initialTimeoutSeconds">The initial timeout in seconds to be applied to the first attempt of the async delegate.</param>
        public static AsyncTimeoutPolicy CreateAsyncTimeoutPolicyForDatabaseCommandTimeoutsBasedOnRetryAttemptNumber(int initialTimeoutSeconds)
        {
            return Policy.TimeoutAsync(context => {
                int attemptNumber = 0;
                if (context.ContainsKey(PollyContextKeyRetryAttemptNumber))
                {
                    attemptNumber = (int)context[PollyContextKeyRetryAttemptNumber];
                }

                var usesUnitOfWorkTransaction = context.TryGetValue(PollyContextKeyUsesUnitOfWorkTransaction, out var usesUnitOfWorkTransactionValue) && usesUnitOfWorkTransactionValue is true;
                var transactionTimeoutRetries = usesUnitOfWorkTransaction ? currentTransactionExecution.Value?.TimeoutRetries ?? 0 : 0;
                int timeoutSeconds = ExtendedTimeoutSeconds(initialTimeoutSeconds, transactionTimeoutRetries + attemptNumber);

                var retryAttemptTimeoutTimeSpan = TimeSpan.FromSeconds(timeoutSeconds);
                context[PollyContextKeyRetryAttemptTimeoutTimeSpan] = retryAttemptTimeoutTimeSpan;
                return retryAttemptTimeoutTimeSpan;
            });
        }

        /// <summary>
        /// A policy that marks a failure ending an execution in which a command was retried after a timeout, and every exception nested within it (<see cref="FailureAfterCommandRetryDataKey"/>), then rethrows the failure unchanged. Outside the wrap's retry policy, it sees the failure that ends the execution; the retry policy's attempt number in the <see cref="Context"/> shows whether a command was retried. Executions with and without a result go through the same implementation.
        /// </summary>
        sealed class AsyncPolicyToMarkFailuresAfterCommandRetry : AsyncPolicy
        {
            protected override async Task<TResult> ImplementationAsync<TResult>(Func<Context, CancellationToken, Task<TResult>> action, Context context, CancellationToken cancellationToken, bool continueOnCapturedContext)
            {
                try
                {
                    return await action(context, cancellationToken).ConfigureAwait(continueOnCapturedContext);
                }
                catch (Exception exception) when (context.ContainsKey(PollyContextKeyRetryAttemptNumber))
                {
                    foreach (var nestedException in UnitOfWork.ExceptionAndNestedExceptions(exception))
                    {
                        nestedException.Data[FailureAfterCommandRetryDataKey] = true;
                    }
                    throw;
                }
            }
        }

        /// <summary>
        /// A policy that runs once for each execution of a command wrap, outside its retries: for a command on a unit of work's transaction (<see cref="CreateDatabaseCommandContext(bool)"/>) within an execution of the transaction policy, it sets <see cref="currentCommandIsAttemptedOnce"/> for the duration, so that the wrap's retry policy handles none of its failures, and records a timeout of the command in that execution (<see cref="TransactionExecution.CommandTimeoutInAttempt"/>), so that the transaction policy counts it whatever failure ends the attempt; it puts back the previous value when it ends. Executions with and without a result go through the same implementation.
        /// </summary>
        sealed class AsyncPolicyToScopeDatabaseCommands : AsyncPolicy
        {
            protected override async Task<TResult> ImplementationAsync<TResult>(Func<Context, CancellationToken, Task<TResult>> action, Context context, CancellationToken cancellationToken, bool continueOnCapturedContext)
            {
                var usesUnitOfWorkTransaction = context.TryGetValue(PollyContextKeyUsesUnitOfWorkTransaction, out var usesUnitOfWorkTransactionValue) && usesUnitOfWorkTransactionValue is true;
                var previousCommandIsAttemptedOnce = currentCommandIsAttemptedOnce.Value;
                var transactionExecution = currentTransactionExecution.Value;
                var commandIsAttemptedOnce = usesUnitOfWorkTransaction && transactionExecution != null;
                currentCommandIsAttemptedOnce.Value = commandIsAttemptedOnce;
                try
                {
                    return await action(context, cancellationToken).ConfigureAwait(continueOnCapturedContext);
                }
                catch (Exception exception) when (commandIsAttemptedOnce && IsCommandTimeout(exception))
                {
                    transactionExecution.CommandTimeoutInAttempt = exception;
                    throw;
                }
                finally
                {
                    currentCommandIsAttemptedOnce.Value = previousCommandIsAttemptedOnce;
                }
            }
        }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes an <see cref="AsyncRetryPolicy"/> (<see cref="CreateAsyncRetryPolicyForDatabaseCommandTimeouts{TException}(int, Logger)"/>) combined with a <see cref="AsyncTimeoutPolicy"/> (<see cref="CreateAsyncTimeoutPolicyForDatabaseCommandTimeoutsBasedOnRetryAttemptNumber(int)"/>). Designed specifically to facilitate timeouts and retries when executing database commands. A failure that ends an execution after a command was retried is marked (<see cref="IsFailureAfterCommandRetry(Exception)"/>), and is otherwise rethrown unchanged.
        /// <para>
        /// Execute it with a <see cref="Context"/> from <see cref="CreateDatabaseCommandContext(bool)"/>. A command on a unit of work's transaction, within an execution of the transaction policy (<see cref="CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/>), is attempted once, with the timeout that execution allows it: its failure goes to the transaction policy, which owns its retries. Any other command - on a standalone connection, in a transaction of its own, or on a unit of work's transaction outside the transaction policy - is retried after a timeout, with a longer timeout each time, up to <paramref name="maxRetries"/> times.
        /// </para>
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="timeoutSeconds">The initial timeout in seconds to be applied to the first attempt of the async delegate (i.e. the first database command execution attempt).</param>
        /// <param name="maxRetries">The maximum number of times an action may be retried (i.e. the maximum number of attempts for the database command before allowing the timeout exception to bubble-up).</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<TException>(int timeoutSeconds, int maxRetries, Logger logger) where TException : Exception
        {
            var asyncRetryPolicy = CreateAsyncRetryPolicyForDatabaseCommandTimeouts<TException>(maxRetries, logger);
            var asyncTimeoutPolicy = CreateAsyncTimeoutPolicyForDatabaseCommandTimeoutsBasedOnRetryAttemptNumber(timeoutSeconds);
            return Policy.WrapAsync(new AsyncPolicyToScopeDatabaseCommands(), new AsyncPolicyToMarkFailuresAfterCommandRetry(), asyncRetryPolicy, asyncTimeoutPolicy);
        }
    }
}
