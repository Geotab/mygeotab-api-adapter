using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A model of the adapter database's insert-only feed tables, for the processor tests of what a duplicate key does. Each
    /// table (<see cref="AddTable{TRow, TId}"/>) keeps the rows committed and the rows written by the current unit of work;
    /// in a table with a key, a write of an id already committed, or already written in the unit of work, fails with the
    /// table's duplicate key error, as the real primary key does. A unit of work's commit moves its rows to the committed
    /// ones (see <see cref="FakeDbTransaction.Committing"/>); a new unit of work starts with none, as a rolled back one leaves
    /// none. It is also the stored record reader the processors call after a duplicate key: it returns the requested ids that
    /// the table has committed, and records each call.
    /// </summary>
    internal sealed class StoredFeedRecordModel : IStoredFeedRecordIdReader
    {
        readonly List<Action> commits = new();
        readonly List<Action> discards = new();
        readonly Queue<Exception> commitFailures = new();
        readonly Dictionary<StoredFeedRecordTable, object> readableTables = new();

        /// <summary>
        /// The ids each reader call asked for, in order, one list per call.
        /// </summary>
        public List<List<object>> ReaderCalls { get; } = new();

        /// <summary>
        /// When set, the reader finds nothing: for a test of a lookup that misses the conflict.
        /// </summary>
        public bool ReaderReturnsNothing { get; set; }

        /// <summary>
        /// Adds a table whose rows have the id <paramref name="idOf"/> returns. With a <paramref name="duplicateKey"/>, the
        /// id is the table's key, and a write that repeats one throws the exception it returns. With a
        /// <paramref name="readerTable"/>, the reader reads it as that table.
        /// </summary>
        public ModelTable<TRow, TId> AddTable<TRow, TId>(Func<TRow, TId> idOf, Func<Exception> duplicateKey, StoredFeedRecordTable? readerTable = null) where TId : struct, IEquatable<TId>
        {
            var table = new ModelTable<TRow, TId>(idOf, duplicateKey);
            commits.Add(table.Commit);
            discards.Add(table.Discard);
            if (readerTable != null)
            {
                readableTables[readerTable.Value] = table;
            }
            return table;
        }

        /// <summary>
        /// Has the next commit that runs apply its rows and then fail with <paramref name="failure"/>: a commit that the
        /// server applied although it reported a failure. A unit of work whose write fails before its commit doesn't use it.
        /// </summary>
        public void FailNextCommitAfterApplying(Exception failure) => commitFailures.Enqueue(failure);

        /// <summary>
        /// A unit of work over a <see cref="FakeDbConnection"/> whose commit commits the tables' rows.
        /// </summary>
        public UnitOfWork CreateUnitOfWork()
        {
            foreach (var discard in discards)
            {
                discard();
            }
            var connection = new FakeDbConnection("adapter", new List<string>());
            var unitOfWork = new UnitOfWork(connection, 30);
            var transaction = connection.Transaction;
            transaction.Committing = () =>
            {
                foreach (var commit in commits)
                {
                    commit();
                }
                if (commitFailures.TryDequeue(out var failure))
                {
                    transaction.CommitFailure = failure;
                }
            };
            return unitOfWork;
        }

        public Task<HashSet<TId>> GetStoredIdsAsync<TId>(IDatabaseUnitOfWorkContext context, StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> records, CancellationToken cancellationToken) where TId : struct, IEquatable<TId>
        {
            ReaderCalls.Add(records.Select(record => (object)record.Id).ToList());
            var storedIds = new HashSet<TId>();
            if (ReaderReturnsNothing == false)
            {
                var committed = ((IModelTableIds<TId>)readableTables[table]).CommittedIds;
                storedIds.UnionWith(records.Select(record => record.Id).Where(committed.Contains));
            }
            return Task.FromResult(storedIds);
        }
    }

    interface IModelTableIds<TId>
    {
        IReadOnlySet<TId> CommittedIds { get; }
    }

    /// <summary>
    /// A table of a <see cref="StoredFeedRecordModel"/>.
    /// </summary>
    internal sealed class ModelTable<TRow, TId>(Func<TRow, TId> idOf, Func<Exception> duplicateKey) : IModelTableIds<TId> where TId : struct, IEquatable<TId>
    {
        readonly List<TRow> committed = new();
        readonly HashSet<TId> committedIds = new();
        readonly List<TRow> written = new();

        /// <summary>
        /// The rows committed, in order.
        /// </summary>
        public IReadOnlyList<TRow> Committed => committed;

        public IReadOnlySet<TId> CommittedIds => committedIds;

        /// <summary>
        /// Writes <paramref name="rows"/> in the current unit of work, or throws the table's duplicate key error if one of
        /// them repeats an id committed or written in it, writing none of them.
        /// </summary>
        public void Write(IEnumerable<TRow> rows)
        {
            var rowList = rows.ToList();
            if (duplicateKey != null)
            {
                var ids = new HashSet<TId>(written.Select(idOf));
                foreach (var row in rowList)
                {
                    var id = idOf(row);
                    if (committedIds.Contains(id) || ids.Add(id) == false)
                    {
                        throw duplicateKey();
                    }
                }
            }
            written.AddRange(rowList);
        }

        internal void Commit()
        {
            foreach (var row in written)
            {
                committed.Add(row);
                committedIds.Add(idOf(row));
            }
            written.Clear();
        }

        internal void Discard() => written.Clear();
    }

    /// <summary>
    /// The stored record reader for processor tests that expect no write to fail on a duplicate key: a call fails the
    /// iteration, so that a test in which a write would otherwise be recovered shows it.
    /// </summary>
    internal sealed class NoRecoveryExpectedReader : IStoredFeedRecordIdReader
    {
        public Task<HashSet<TId>> GetStoredIdsAsync<TId>(IDatabaseUnitOfWorkContext context, StoredFeedRecordTable table, IReadOnlyList<(TId Id, DateTime DateTime)> records, CancellationToken cancellationToken) where TId : struct, IEquatable<TId>
            => throw new InvalidOperationException($"The test expected no write to fail on a duplicate key, but the processor looked up {records.Count} stored {table} record(s).");
    }
}
