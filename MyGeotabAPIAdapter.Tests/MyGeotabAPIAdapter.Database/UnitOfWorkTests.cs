using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// How <see cref="UnitOfWork"/> commits and rolls back its two transactions - the base one, then the bulk one - when a
    /// commit or a rollback fails, using fake transactions. Above all, a partial commit: a commit that fails after a
    /// transaction carrying work has been committed. <see cref="UnitOfWorkPartialCommitDatabaseTests"/> covers the same
    /// against real databases.
    /// </summary>
    public class UnitOfWorkTests
    {
        const string TransactionCompletedMessage = "This SqlTransaction has completed; it is no longer usable.";

        /// <summary>
        /// A unit of work over two fake connections, base and bulk, whose transactions record their calls in
        /// <see cref="Calls"/>.
        /// </summary>
        sealed class Fixture
        {
            public List<string> Calls { get; } = new();
            public FakeDbConnection BaseConnection { get; }
            public FakeDbConnection BulkConnection { get; }
            public UnitOfWork UnitOfWork { get; }
            public FakeDbTransaction BaseTransaction => BaseConnection.Transaction;
            public FakeDbTransaction BulkTransaction => BulkConnection.Transaction;

            /// <param name="baseTransactionCarriesWork">Whether the base transaction is handed out, as a repository gets it
            /// through its context to run a command.</param>
            public Fixture(bool baseTransactionCarriesWork = true)
            {
                BaseConnection = new FakeDbConnection("base", Calls);
                BulkConnection = new FakeDbConnection("bulk", Calls);
                UnitOfWork = new UnitOfWork(BaseConnection, 30, BulkConnection);
                if (baseTransactionCarriesWork)
                {
                    _ = UnitOfWork.Transaction;
                }
            }
        }

        [Fact]
        public async Task CommitAsync_CommitsTheBaseTransaction_ThenTheBulkOne()
        {
            var fixture = new Fixture();

            await fixture.UnitOfWork.CommitAsync();

            Assert.Equal(new[] { "base.Commit", "bulk.Commit" }, fixture.Calls);
            Assert.False(fixture.UnitOfWork.IsPartiallyCommitted);
        }

        [Fact]
        public async Task APartialCommit_RethrowsTheBulkCommitsOwnFailure_MarkedAsAPartialCommitFailure()
        {
            var fixture = new Fixture();
            var timedOut = new Exception("The wait operation timed out.");
            var commitFailure = new Exception("A transport-level error has occurred when sending the request to the server.", timedOut);
            fixture.BulkTransaction.CommitFailure = commitFailure;

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.Same(commitFailure, thrown);
            Assert.True(fixture.UnitOfWork.IsPartiallyCommitted);
            Assert.True(UnitOfWork.IsPartialCommitFailure(thrown));
            // The inner exception carries the mark too, because a retry policy also matches inner exceptions on their own.
            Assert.True(UnitOfWork.IsPartialCommitFailure(timedOut));
        }

        [Fact]
        public async Task AfterAPartialCommit_RollBackAsync_LeavesTheCommittedBaseTransactionAlone_AndRollsBackTheBulkOne()
        {
            var fixture = new Fixture();
            fixture.BulkTransaction.CommitFailure = new Exception("The bulk commit failed.");
            await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            await fixture.UnitOfWork.RollBackAsync();

            Assert.Equal(new[] { "base.Commit", "bulk.Commit", "bulk.Rollback" }, fixture.Calls);
        }

        [Fact]
        public async Task AfterAPartialCommit_RollBackAsync_DoesNotThrow_WhenTheBulkRollbackFails()
        {
            var fixture = new Fixture();
            fixture.BulkTransaction.CommitFailure = new Exception("The bulk commit failed.");
            fixture.BulkTransaction.RollbackFailure = new InvalidOperationException(TransactionCompletedMessage);
            await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            // Thrown, the rollback failure would replace the commit's own failure, which the caller rethrows.
            await fixture.UnitOfWork.RollBackAsync();

            Assert.Equal(1, fixture.BulkTransaction.RollbackCount);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GettingTheConnectionOrTheTransaction_MarksTheBaseTransactionAsCarryingWork(bool getConnection)
        {
            var fixture = new Fixture(baseTransactionCarriesWork: false);
            if (getConnection)
            {
                _ = fixture.UnitOfWork.Connection;
            }
            else
            {
                _ = fixture.UnitOfWork.Transaction;
            }
            fixture.BulkTransaction.CommitFailure = new Exception("The bulk commit failed.");

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.True(UnitOfWork.IsPartialCommitFailure(thrown));
        }

        [Fact]
        public async Task AFailedBulkCommit_IsNotAPartialCommit_WhenTheBaseTransactionCarriedNoWork()
        {
            var fixture = new Fixture(baseTransactionCarriesWork: false);
            fixture.BulkTransaction.CommitFailure = new Exception("The bulk commit failed.");
            var rollbackFailure = new InvalidOperationException(TransactionCompletedMessage);
            fixture.BulkTransaction.RollbackFailure = rollbackFailure;

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.False(UnitOfWork.IsPartialCommitFailure(thrown));
            Assert.False(fixture.UnitOfWork.IsPartiallyCommitted);
            // Nothing was committed, so the rollback works as before: a failure propagates. This one is how a unit of work
            // whose SQL Server connection was lost gets retried.
            Assert.Same(rollbackFailure, await Assert.ThrowsAsync<InvalidOperationException>(fixture.UnitOfWork.RollBackAsync));
            Assert.Equal(new[] { "base.Commit", "bulk.Commit", "bulk.Rollback" }, fixture.Calls);
        }

        [Fact]
        public async Task ACommitThatTimesOut_BeforeAnythingWasCommitted_IsMarkedAsACommitFailure_AndIsNotACommandTimeout()
        {
            // SQL Server limits a commit by the connection string's Connect Timeout, which no retry extends; so the transaction
            // policy must not count it toward its timeout retries.
            var fixture = new Fixture();
            // As Npgsql reports one: a retry policy can match the inner exception on its own, so it must carry the mark too.
            var timedOut = new TimeoutException("Timeout during reading attempt");
            var commitTimeout = new Exception("Exception while reading from stream", timedOut);
            fixture.BaseTransaction.CommitFailure = commitTimeout;

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.Same(commitTimeout, thrown);
            Assert.True(UnitOfWork.IsCommitFailure(thrown));
            Assert.False(UnitOfWork.IsPartialCommitFailure(thrown));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(thrown));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(new DatabaseConnectionException("Exception encountered while attempting database operation.", thrown)));
            Assert.True(UnitOfWork.IsCommitFailure(timedOut));
            Assert.True(DatabaseResilienceHelper.IsCommandTimeout(new TimeoutException("Timeout during reading attempt")));
            Assert.False(DatabaseResilienceHelper.IsCommandTimeout(timedOut));
        }

        [Fact]
        public async Task APartialCommitFailure_IsNotMarkedAsACommitFailure()
        {
            var fixture = new Fixture();
            fixture.BulkTransaction.CommitFailure = new Exception("The bulk commit failed.");

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.True(UnitOfWork.IsPartialCommitFailure(thrown));
            Assert.False(UnitOfWork.IsCommitFailure(thrown));
        }

        [Fact]
        public async Task AFailedBaseCommit_IsNotAPartialCommit_AndAFailedRollbackPropagatesAsBefore()
        {
            var fixture = new Fixture();
            fixture.BaseTransaction.CommitFailure = new Exception("The base commit failed.");
            var rollbackFailure = new InvalidOperationException(TransactionCompletedMessage);
            fixture.BaseTransaction.RollbackFailure = rollbackFailure;

            var thrown = await Assert.ThrowsAsync<Exception>(fixture.UnitOfWork.CommitAsync);

            Assert.False(UnitOfWork.IsPartialCommitFailure(thrown));
            Assert.False(fixture.UnitOfWork.IsPartiallyCommitted);
            Assert.Same(rollbackFailure, await Assert.ThrowsAsync<InvalidOperationException>(fixture.UnitOfWork.RollBackAsync));
            Assert.Equal(new[] { "base.Commit", "base.Rollback" }, fixture.Calls);
        }

        [Fact]
        public async Task BeforeAnyCommit_RollBackAsync_RollsBackBothTransactions()
        {
            var fixture = new Fixture();

            await fixture.UnitOfWork.RollBackAsync();

            Assert.Equal(new[] { "base.Rollback", "bulk.Rollback" }, fixture.Calls);
        }

        [Fact]
        public async Task AfterAFullCommit_RollBackAsync_RollsBackNothing_AndDoesNotThrow()
        {
            var fixture = new Fixture();
            await fixture.UnitOfWork.CommitAsync();

            await fixture.UnitOfWork.RollBackAsync();

            Assert.Equal(new[] { "base.Commit", "bulk.Commit" }, fixture.Calls);
        }

        [Fact]
        public async Task AfterAFullCommit_CommitAsync_CommitsNothing_AndIsNotAPartialCommit()
        {
            var fixture = new Fixture();
            await fixture.UnitOfWork.CommitAsync();

            // Committed again, a transaction throws, as the providers' do, and the failure would be taken for a partial
            // commit's.
            await fixture.UnitOfWork.CommitAsync();

            Assert.Equal(new[] { "base.Commit", "bulk.Commit" }, fixture.Calls);
            Assert.False(fixture.UnitOfWork.IsPartiallyCommitted);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ASecondBulkConnection_IsRefusedBeforeItIsKept(bool postgreSql)
        {
            // A unit of work has one bulk transaction. Kept without one, a second bulk connection would run its work outside
            // any transaction.
            var fixture = new Fixture();
            InvalidOperationException refusal;
            if (postgreSql)
            {
                using var bulkConnection = new NpgsqlConnection();
                refusal = Assert.Throws<InvalidOperationException>(() => fixture.UnitOfWork.NpgsqlConnection = bulkConnection);
                Assert.Null(fixture.UnitOfWork.NpgsqlConnection);
            }
            else
            {
                using var bulkConnection = new SqlConnection();
                refusal = Assert.Throws<InvalidOperationException>(() => fixture.UnitOfWork.SqlConnection = bulkConnection);
                Assert.Null(fixture.UnitOfWork.SqlConnection);
            }
            // The connection was never opened, so beginning a transaction on it would also throw an InvalidOperationException.
            Assert.Equal("Cannot begin a bulk transaction because one has already been begun.", refusal.Message);
        }

        [Fact]
        public async Task IsPartialCommitFailure_FindsTheMarkWithinAWrappingExceptionOrAnAggregateException()
        {
            var partialCommitFailure = await PartialCommitFailures.CreateAsync(new Exception("The bulk commit failed."));

            Assert.True(UnitOfWork.IsPartialCommitFailure(new Exception("A wrapper.", partialCommitFailure)));
            Assert.True(UnitOfWork.IsPartialCommitFailure(new AggregateException(new Exception("Another failure."), partialCommitFailure)));
            Assert.False(UnitOfWork.IsPartialCommitFailure(new Exception("An unmarked failure.", new Exception("Its inner exception."))));
            Assert.False(UnitOfWork.IsPartialCommitFailure(null));
        }
    }
}
