using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Polly;
using Polly.Utilities;
using System;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests that replace Polly's clock one at a time, with no other test running: the clock is shared by the whole
    /// process.
    /// </summary>
    [CollectionDefinition(nameof(PollyClockTestCollection), DisableParallelization = true)]
    public class PollyClockTestCollection
    {
    }

    /// <summary>
    /// How many times the transaction policy retries a primary key violation. A duplicate key that recurs on every attempt
    /// isn't transient, so the policy gives up on it after <see cref="DatabaseResilienceHelper.MaxPKViolationRetries"/>
    /// retries; every other failure it retries keeps its own maximum, and so does a duplicate key that a command retried after
    /// a timeout ran into, the transient kind. These cases count several retries each, so they replace Polly's clock with one
    /// that doesn't wait, and the policies' backoff - a second longer for each retry - costs nothing.
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class DatabaseResilienceHelperPrimaryKeyViolationTests : IDisposable
    {
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        // What SQL Server reports, inside the wrapper that BaseRepository puts around every error. PostgreSQL reports a
        // duplicate key in other words ("duplicate key value violates unique constraint"), which the policy doesn't retry.
        static Exception PKViolation() => new("Exception encountered while attempting database operation.",
            new Exception("Violation of PRIMARY KEY constraint 'PK_Devices2'. Cannot insert duplicate key in object 'dbo.Devices2'. The duplicate key value is (990000001)."));
        static Exception Deadlock() => new("Exception encountered while attempting database operation.",
            new Exception("Transaction (Process ID 52) was deadlocked on lock resources with another process and has been chosen as the deadlock victim. Rerun the transaction."));
        // What SqlClient reports for a command that ran out of time, which the command policy retries.
        static Exception CommandTimeout() => new("Execution Timeout Expired. The timeout period elapsed prior to completion of the operation or the server is not responding.");

        public DatabaseResilienceHelperPrimaryKeyViolationTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        static async Task<(int Attempts, Exception Thrown)> ExecuteFailingAsync(IAsyncPolicy policy, Func<int, Exception> failureOnAttempt, Context context = null)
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
                }, context ?? new Context());
                return (attempts, null);
            }
            catch (Exception ex)
            {
                return (attempts, ex);
            }
        }

        [Fact]
        public async Task APrimaryKeyViolationThatRecurs_FailsAfterTheCap()
        {
            // The default policy, as the services use it: a million retries for any other failure it retries.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attemptsAllowed = DatabaseResilienceHelper.MaxPKViolationRetries + 1;

            // The delegate stops failing two attempts after the cap, so that a policy without one still comes to an end.
            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= attemptsAllowed + 2 ? PKViolation() : null);

            Assert.Equal(attemptsAllowed, attempts);
            Assert.NotNull(thrown);
            Assert.Contains("Violation of PRIMARY KEY constraint", thrown.Message);
        }

        [Fact]
        public async Task TheCapIsCountedForEachExecution()
        {
            // A service runs every batch through one policy instance, so a primary key violation in an earlier batch must not
            // use up a later batch's retries.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attemptsAllowed = DatabaseResilienceHelper.MaxPKViolationRetries + 1;

            var earlierBatch = await ExecuteFailingAsync(policy, attempt => attempt <= attemptsAllowed + 2 ? PKViolation() : null);
            var laterBatch = await ExecuteFailingAsync(policy, attempt => attempt < attemptsAllowed ? PKViolation() : null);

            Assert.Equal(attemptsAllowed, earlierBatch.Attempts);
            Assert.NotNull(earlierBatch.Thrown);
            Assert.Equal(attemptsAllowed, laterBatch.Attempts);
            Assert.Null(laterBatch.Thrown);
        }

        [Fact]
        public async Task TheCapIsCountedForEachExecution_EvenWhenTheyShareAContext()
        {
            // Every caller gives each execution a new Context, but the count doesn't depend on that.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attemptsAllowed = DatabaseResilienceHelper.MaxPKViolationRetries + 1;
            var sharedContext = new Context();

            var earlierBatch = await ExecuteFailingAsync(policy, attempt => attempt <= attemptsAllowed + 2 ? PKViolation() : null, sharedContext);
            var laterBatch = await ExecuteFailingAsync(policy, attempt => attempt < attemptsAllowed ? PKViolation() : null, sharedContext);

            Assert.Equal(attemptsAllowed, earlierBatch.Attempts);
            Assert.NotNull(earlierBatch.Thrown);
            Assert.Equal(attemptsAllowed, laterBatch.Attempts);
            Assert.Null(laterBatch.Thrown);
        }

        [Fact]
        public async Task AFailureAfterACommandWasRetried_IsMarked_AndRethrownUnchanged()
        {
            // A command that timed out, retried in the same transaction, runs into the rows its timed-out attempt had written.
            var policy = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(30, 1, TestLogger);
            var pkViolation = PKViolation();

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? CommandTimeout() : pkViolation);

            Assert.Equal(2, attempts);
            Assert.Same(pkViolation, thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterCommandRetry(thrown));
            Assert.True(DatabaseResilienceHelper.IsFailureAfterCommandRetry(thrown.InnerException));
        }

        [Fact]
        public async Task ACommandThatReturnsAValue_GetsItThroughTheWrap_AfterARetry()
        {
            // The marking policy around the command policy handles executions with a result too.
            var policy = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(30, 1, TestLogger);
            var attempts = 0;

            var result = await policy.ExecuteAsync(async _ =>
            {
                attempts++;
                await Task.Yield();
                return attempts == 1 ? throw CommandTimeout() : 42;
            }, new Context());

            Assert.Equal(2, attempts);
            Assert.Equal(42, result);
        }

        [Fact]
        public async Task AFailureOfACommandThatWasNotRetried_IsNotMarked()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(30, 1, TestLogger);
            var pkViolation = PKViolation();

            var (attempts, thrown) = await ExecuteFailingAsync(policy, _ => pkViolation);

            Assert.Equal(1, attempts);
            Assert.Same(pkViolation, thrown);
            Assert.False(DatabaseResilienceHelper.IsFailureAfterCommandRetry(thrown));
        }

        [Fact]
        public async Task APrimaryKeyViolationThatARetriedCommandRanInto_IsNotCounted()
        {
            // As the services write: the command policy inside the transaction policy. In each of more attempts than the cap
            // allows, the command times out and its retry runs into the rows its timed-out attempt had written; then the command
            // completes in time. Each attempt starts the command over, so its duplicate keys aren't the kind that recurs.
            var transactionPolicy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var commandPolicy = DatabaseResilienceHelper.CreateAsyncPolicyWrapForDatabaseCommandTimeoutAndRetry<Exception>(30, 1, TestLogger);
            var slowAttempts = DatabaseResilienceHelper.MaxPKViolationRetries + 2;
            var attempts = 0;
            Exception thrown = null;

            try
            {
                await transactionPolicy.ExecuteAsync(async _ =>
                {
                    attempts++;
                    var commandAttempts = 0;
                    await commandPolicy.ExecuteAsync(async _ =>
                    {
                        commandAttempts++;
                        await Task.Yield();
                        if (attempts <= slowAttempts)
                        {
                            throw commandAttempts == 1 ? CommandTimeout() : PKViolation();
                        }
                    }, new Context());
                }, new Context());
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            Assert.Equal(slowAttempts + 1, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task AOneOffPrimaryKeyViolation_IsStillRetried()
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt == 1 ? PKViolation() : null);

            Assert.Equal(2, attempts);
            Assert.Null(thrown);
        }

        [Fact]
        public async Task TheCapCountsOnlyPrimaryKeyViolations()
        {
            // Deadlocks, more of them than the cap allows primary key violations, then one primary key violation: each is
            // retried, and the action then succeeds.
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var deadlocks = DatabaseResilienceHelper.MaxPKViolationRetries + 2;

            var (attempts, thrown) = await ExecuteFailingAsync(policy, attempt => attempt <= deadlocks ? Deadlock() : attempt == deadlocks + 1 ? PKViolation() : null);

            Assert.Equal(deadlocks + 2, attempts);
            Assert.Null(thrown);
        }
    }
}
