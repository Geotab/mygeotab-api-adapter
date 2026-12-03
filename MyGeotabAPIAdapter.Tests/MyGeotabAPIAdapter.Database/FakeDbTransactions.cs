using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A <see cref="DbConnection"/> for unit tests whose transactions are <see cref="FakeDbTransaction"/>s. It opens nothing.
    /// </summary>
    internal sealed class FakeDbConnection(string name, List<string> calls) : DbConnection
    {
        /// <summary>
        /// The transaction most recently begun on this connection.
        /// </summary>
        public FakeDbTransaction Transaction { get; private set; }

        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => name;
        public override string DataSource => name;
        public override string ServerVersion => "0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() { }
        public override void Open() { }
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => Transaction = new FakeDbTransaction(this, name, calls);
    }

    /// <summary>
    /// A <see cref="DbTransaction"/> for unit tests. It records each commit and rollback, as "&lt;name&gt;.Commit" or
    /// "&lt;name&gt;.Rollback", in a list it shares with the other fakes of a test, and fails either on request. Like the
    /// providers' transactions, it can't be committed again or rolled back once committed.
    /// </summary>
    internal sealed class FakeDbTransaction(FakeDbConnection connection, string name, List<string> calls) : DbTransaction
    {
        /// <summary>
        /// The exception <see cref="Commit"/> throws, if any.
        /// </summary>
        public Exception CommitFailure { get; set; }

        /// <summary>
        /// Called by <see cref="Commit"/> after its check that the transaction isn't committed already and before it throws
        /// <see cref="CommitFailure"/>: what the server applies. With a <see cref="CommitFailure"/> as well, it models a
        /// commit that the server applied and then reported as failed.
        /// </summary>
        public Action Committing { get; set; }

        /// <summary>
        /// The exception <see cref="Rollback"/> throws, if any.
        /// </summary>
        public Exception RollbackFailure { get; set; }

        public bool IsCommitted { get; private set; }

        public int RollbackCount { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
            calls.Add($"{name}.Commit");
            if (IsCommitted)
            {
                throw new InvalidOperationException("This FakeDbTransaction has completed; it is no longer usable.");
            }
            Committing?.Invoke();
            if (CommitFailure != null)
            {
                throw CommitFailure;
            }
            IsCommitted = true;
        }

        public override void Rollback()
        {
            calls.Add($"{name}.Rollback");
            RollbackCount++;
            if (IsCommitted)
            {
                throw new InvalidOperationException("This FakeDbTransaction has completed; it is no longer usable.");
            }
            if (RollbackFailure != null)
            {
                throw RollbackFailure;
            }
        }
    }

    /// <summary>
    /// Makes partial commit failures for unit tests, the way <see cref="UnitOfWork"/> makes them: a unit of work whose
    /// base transaction carries work commits it, and its bulk transaction's commit then fails.
    /// </summary>
    internal static class PartialCommitFailures
    {
        /// <summary>
        /// Returns the <paramref name="commitFailure"/>, as <see cref="UnitOfWork.CommitAsync"/> rethrew it after failing
        /// with it on the bulk commit - marked as a partial commit failure.
        /// </summary>
        public static async Task<Exception> CreateAsync(Exception commitFailure)
        {
            var calls = new List<string>();
            var bulkConnection = new FakeDbConnection("bulk", calls);
            var unitOfWork = new UnitOfWork(new FakeDbConnection("base", calls), 30, bulkConnection);
            _ = unitOfWork.Transaction;
            bulkConnection.Transaction.CommitFailure = commitFailure;
            try
            {
                await unitOfWork.CommitAsync();
            }
            catch (Exception exception)
            {
                return exception;
            }
            throw new InvalidOperationException("The bulk commit did not fail.");
        }
    }
}
