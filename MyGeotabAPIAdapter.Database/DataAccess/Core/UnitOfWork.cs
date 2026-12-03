using Microsoft.Data.SqlClient;
using NLog;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Reflection;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Database.DataAccess
{
    /// <summary>
    /// A class designed to wrap transactions associated with database CRUD operations.
    /// </summary>
    public class UnitOfWork : IDisposable
    {
        /// <summary>
        /// The key under which <see cref="CommitAsync"/> marks a partial commit failure, and every exception nested within it, in <see cref="Exception.Data"/>. See <see cref="IsPartialCommitFailure(Exception)"/>.
        /// </summary>
        public const string PartialCommitFailureDataKey = "MyGeotabAPIAdapter.UnitOfWork.PartialCommitFailure";

        /// <summary>
        /// The key under which <see cref="CommitAsync"/> marks a commit failure that is not a partial commit failure, and every exception nested within it, in <see cref="Exception.Data"/>. See <see cref="IsCommitFailure(Exception)"/>.
        /// </summary>
        public const string CommitFailureDataKey = "MyGeotabAPIAdapter.UnitOfWork.CommitFailure";

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly DbConnection connection;
        readonly DbTransaction transaction;
        DbTransaction bulkTransaction;
        NpgsqlConnection npgsqlConnection;
        SqlConnection sqlConnection;
        bool connectionHandedOut;
        bool transactionCommitted;
        bool bulkTransactionCommitted;

        /// <summary>
        /// The <see cref="DbConnection"/> associated with the <see cref="UnitOfWork"/> instance. Getting it marks the <see cref="Transaction"/> as carrying work (see <see cref="CommitAsync"/>).
        /// </summary>
        public DbConnection Connection
        {
            get
            {
                connectionHandedOut = true;
                return connection;
            }
        }

        /// <summary>
        /// A unique identifier assigned to the <see cref="UnitOfWork"/> at the time of its creation. Intended for debugging purposes.
        /// </summary>
        public string Id { get; private set; }

        /// <summary>
        /// Indicates whether the <see cref="UnitOfWork"/> instance has been disposed.
        /// </summary>
        public bool IsDisposed { get; private set; } = false;

        /// <summary>
        /// Indicates whether a commit failed after a transaction carrying work had already been committed (see <see cref="CommitAsync"/>). That work stays committed.
        /// </summary>
        public bool IsPartiallyCommitted { get; private set; } = false;

        /// <summary>
        /// The <see cref="Npgsql.NpgsqlConnection"/> associated with the <see cref="UnitOfWork"/> instance. Intended for use with PostgreSQL bulk operations.
        /// </summary>
        public NpgsqlConnection NpgsqlConnection
        {
            get => npgsqlConnection;
            internal set
            {
                if (npgsqlConnection != null)
                {
                    throw new InvalidOperationException("Cannot set the NpgsqlConnection because it has already been set.");
                }
                ThrowIfBulkTransactionBegun();
                npgsqlConnection = value;
                BeginBulkTransaction(npgsqlConnection);
            }
        }

        /// <summary>
        /// The <see cref="Npgsql.NpgsqlTransaction"/> associated with the <see cref="UnitOfWork"/> instance. Intended for use with PostgreSQL bulk operations.
        /// </summary>
        public NpgsqlTransaction NpgsqlTransaction { get => bulkTransaction as NpgsqlTransaction; }

        /// <summary>
        /// The <see cref="Microsoft.Data.SqlClient.SqlConnection"/> associated with the <see cref="UnitOfWork"/> instance. Intended for use with SQL Server bulk operations.
        /// </summary>
        public SqlConnection SqlConnection 
        { 
            get => sqlConnection;
            internal set 
            {
                if (sqlConnection != null)
                {
                    throw new InvalidOperationException("Cannot set the SqlConnection because it has already been set.");
                }
                ThrowIfBulkTransactionBegun();
                sqlConnection = value;
                BeginBulkTransaction(sqlConnection);
            }
        }

        /// <summary>
        /// The <see cref="Microsoft.Data.SqlClient.SqlTransaction"/> associated with the <see cref="UnitOfWork"/> instance. Intended for use with SQL Server bulk operations.
        /// </summary>
        public SqlTransaction SqlTransaction { get => bulkTransaction as SqlTransaction; }

        /// <summary>
        /// The maximum number of seconds that a database <see cref="Task"/> or batch thereof can take to be completed before it is deemed that there is a database connectivity issue and a <see cref="Database.DatabaseConnectionException"/> should be thrown.
        /// </summary>
        public int TimeoutSecondsForDatabaseTasks { get; }

        /// <summary>
        /// The <see cref="DbTransaction"/> associated with the <see cref="UnitOfWork"/> instance. Getting it marks it as carrying work (see <see cref="CommitAsync"/>).
        /// </summary>
        public DbTransaction Transaction
        {
            get
            {
                connectionHandedOut = true;
                return transaction;
            }
        }

        /// <summary>
        /// A description of the bulk transaction for log messages.
        /// </summary>
        string BulkTransactionDescription
        {
            get => bulkTransaction switch
            {
                Npgsql.NpgsqlTransaction => "PostgreSQL database transaction",
                Microsoft.Data.SqlClient.SqlTransaction => "SQL Server database transaction",
                _ => "bulk database transaction"
            };
        }

        /// <summary>
        /// Indicates whether every transaction of this <see cref="UnitOfWork"/> has been committed.
        /// </summary>
        bool IsCommitted { get => transactionCommitted && (bulkTransaction == null || bulkTransactionCommitted); }

        /// <summary>
        /// Indicates whether a transaction carrying work has been committed: the <see cref="Transaction"/> once the <see cref="Connection"/> or <see cref="Transaction"/> has been handed out, and the bulk transaction, which is only begun when bulk operations need it. Handing out counts as carrying work even if only reads follow, so that any use of the base connection, including one added later, errs on the side of not retrying.
        /// </summary>
        bool WorkIsCommitted { get => (transactionCommitted && connectionHandedOut) || bulkTransactionCommitted; }

        /// <summary>
        /// Initializes a new instance of the <see cref="UnitOfWork"/> class and starts a database transaction on the <paramref name="connection"/>. Should be called by the <see cref="IUnitOfWorkContext.CreateUnitOfWork(Databases, int, DatabaseConnectionType)"/> method.
        /// </summary>
        /// <param name="connection">An open <see cref="DbConnection"/> to be associated with the <see cref="UnitOfWork"/> instance.</param>
        /// <param name="timeoutSecondsForDatabaseTasks">The maximum number of seconds that a database <see cref="System.Threading.Tasks.Task"/> or batch thereof can take to be completed before it is deemed that there is a database connectivity issue and a <see cref="Database.DatabaseConnectionException"/> should be thrown.</param>
        public UnitOfWork(DbConnection connection, int timeoutSecondsForDatabaseTasks)
        {
            Id = System.Guid.NewGuid().ToString();
            this.connection = connection;
            TimeoutSecondsForDatabaseTasks = timeoutSecondsForDatabaseTasks;
            transaction = connection.BeginTransaction();
            logger.Trace($"{nameof(UnitOfWork)} [Id: {Id}] created and database transaction initiated.");
        }

        /// <summary>
        /// *** UNIT TESTING CONSTRUCTOR *** This constructor is designed for unit testing only. It accepts an additional <paramref name="bulkConnection"/>, which may be a test class, and begins the bulk transaction on it. Under normal operation, bulk operations begin the bulk transaction by setting the <see cref="NpgsqlConnection"/> or <see cref="SqlConnection"/>, and the other constructor should be used.
        /// </summary>
        internal UnitOfWork(DbConnection connection, int timeoutSecondsForDatabaseTasks, DbConnection bulkConnection) : this(connection, timeoutSecondsForDatabaseTasks)
        {
            BeginBulkTransaction(bulkConnection);
        }

        /// <summary>
        /// Begins the bulk transaction on the <paramref name="bulkConnection"/>.
        /// </summary>
        void BeginBulkTransaction(DbConnection bulkConnection)
        {
            bulkTransaction = bulkConnection.BeginTransaction();
        }

        /// <summary>
        /// Throws if a bulk transaction has already been begun: a <see cref="UnitOfWork"/> has at most one, on one bulk connection. Checked before a bulk connection is kept, so that a second one is never kept without a transaction.
        /// </summary>
        void ThrowIfBulkTransactionBegun()
        {
            if (bulkTransaction != null)
            {
                throw new InvalidOperationException("Cannot begin a bulk transaction because one has already been begun.");
            }
        }

        /// <summary>
        /// Disposes the current <see cref="UnitOfWork"/> instance.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes the <see cref="Transaction"/> associated with the current <see cref="UnitOfWork"/> instance.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (transaction != null)
                {
                    transaction.Dispose();
                    logger.Trace($"{nameof(UnitOfWork)} [Id: {Id}] database transaction disposed.");
                }

                if (connection != null && connection.State == System.Data.ConnectionState.Open)
                {
                    connection.Close();
                    connection.Dispose();
                }

                if (bulkTransaction != null)
                { 
                    bulkTransaction.Dispose();
                    logger.Trace($"{nameof(UnitOfWork)} [Id: {Id}] {BulkTransactionDescription} disposed.");
                }

                if (NpgsqlConnection != null && NpgsqlConnection.State == System.Data.ConnectionState.Open)
                {
                    NpgsqlConnection.Close();
                    NpgsqlConnection.Dispose();
                }

                if (SqlConnection != null && SqlConnection.State == System.Data.ConnectionState.Open)
                { 
                    SqlConnection.Close();
                    SqlConnection.Dispose();
                }

                var id = Id;
                Id = string.Empty;
                IsDisposed = true;
                logger.Trace($"{nameof(UnitOfWork)} [Id: {id}] disposed.");
            }
        }

        /// <summary>
        /// Asynchronously commits the <see cref="Transaction"/>, then the bulk transaction (<see cref="NpgsqlTransaction"/> or <see cref="SqlTransaction"/>) if bulk operations began one - each only if it is still pending. The commits happen one after the other, not atomically. If a commit fails after a transaction carrying work has been committed, that work stays committed and cannot be rolled back, so the action must not be retried: repeating it would repeat the committed work. The failure is then marked as a partial commit failure (see <see cref="IsPartialCommitFailure(Exception)"/>), which <see cref="DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions{TException}(Logger, int, bool)"/> never retries, and rethrown unchanged. Any other commit failure is marked as a commit failure (see <see cref="IsCommitFailure(Exception)"/>), which that policy never counts as a command timeout (whether it retries it depends on what the failure reports), and rethrown unchanged. The failure is also recorded in the execution of that policy within which the commit ran, if any (<see cref="DatabaseResilienceHelper.RecordCommitFailureInAttempt(Exception)"/>), so that the policy does not count as a lost connection an attempt whose commit timed out, whatever failure then ends the attempt.
        /// </summary>
        /// <returns></returns>
        public async Task CommitAsync()
        {
            if (IsCommitted)
            {
                logger.Warn($"{nameof(UnitOfWork)} [Id: {Id}] was asked to commit after it was committed. Nothing was committed.");
                return;
            }

            if (transaction != null && transactionCommitted == false)
            {
                await CommitTransactionAsync(transaction, "database transaction");
                transactionCommitted = true;
            }

            if (bulkTransaction != null && bulkTransactionCommitted == false)
            { 
                await CommitTransactionAsync(bulkTransaction, BulkTransactionDescription);
                bulkTransactionCommitted = true;
            }
        }

        /// <summary>
        /// Commits the <paramref name="dbTransaction"/>. If the commit fails after work in this <see cref="UnitOfWork"/> has been committed, marks the failure as a partial commit failure before rethrowing it.
        /// </summary>
        async Task CommitTransactionAsync(DbTransaction dbTransaction, string description)
        {
            try
            {
                await dbTransaction.CommitAsync();
            }
            catch (Exception exception) when (WorkIsCommitted)
            {
                IsPartiallyCommitted = true;
                MarkAsPartialCommitFailure(exception);
                logger.Error($"{nameof(UnitOfWork)} [Id: {Id}] {description} could not be committed after other work in the same unit of work had been committed. That work stays committed and cannot be rolled back, so the failure will not be retried.");
                throw;
            }
            catch (Exception exception)
            {
                MarkAsCommitFailure(exception);
                DatabaseResilienceHelper.RecordCommitFailureInAttempt(exception);
                throw;
            }
            logger.Debug($"{nameof(UnitOfWork)} [Id: {Id}] {description} committed.");
        }

        /// <summary>
        /// Rolls back the transactions of this <see cref="UnitOfWork"/> that are still pending. A transaction already committed is left alone: it can't be rolled back, and the attempt would throw an exception that replaced the caller's original failure. After a partial commit (<see cref="IsPartiallyCommitted"/>), a failure to roll back is logged instead of thrown, so that the commit's own failure is the one the caller rethrows.
        /// </summary>
        /// <returns></returns>
        public async Task RollBackAsync()
        {
            if (IsCommitted)
            {
                logger.Warn($"{nameof(UnitOfWork)} [Id: {Id}] was asked to roll back after it was committed. Nothing was rolled back.");
                return;
            }

            if (transaction != null && transactionCommitted == false)
            {
                await RollBackTransactionAsync(transaction, "database transaction");
            }

            if (bulkTransaction != null && bulkTransactionCommitted == false)
            {
                await RollBackTransactionAsync(bulkTransaction, BulkTransactionDescription);
            }
        }

        /// <summary>
        /// Rolls back the <paramref name="dbTransaction"/>. After a partial commit, logs a failure instead of throwing it.
        /// </summary>
        async Task RollBackTransactionAsync(DbTransaction dbTransaction, string description)
        {
            try
            {
                await dbTransaction.RollbackAsync();
            }
            catch (Exception exception) when (IsPartiallyCommitted)
            {
                logger.Warn($"{nameof(UnitOfWork)} [Id: {Id}] {description} could not be rolled back after the partial commit: {exception.GetType().Name}: {exception.Message}");
                return;
            }
            logger.Debug($"{nameof(UnitOfWork)} [Id: {Id}] {description} rolled back.");
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is a partial commit failure: the failure of a commit in a <see cref="UnitOfWork"/> in which a transaction carrying work had already been committed (see <see cref="CommitAsync"/>). Such a failure must not be retried, because the committed work cannot be rolled back and repeating the action would repeat it.
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        public static bool IsPartialCommitFailure(Exception exception)
        {
            foreach (var nestedException in ExceptionAndNestedExceptions(exception))
            {
                if (nestedException.Data.Contains(PartialCommitFailureDataKey))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/>, or an exception nested within it, is the failure of a commit in a <see cref="UnitOfWork"/> in which nothing had been committed (see <see cref="CommitAsync"/>). A commit that times out is not a command's timeout: no longer command timeout would help it - SQL Server limits a commit by the connection string's Connect Timeout - so the transaction policy doesn't count it toward its timeout retries (<see cref="DatabaseResilienceHelper.IsCommandTimeout(Exception)"/>).
        /// </summary>
        /// <param name="exception">The exception to check.</param>
        public static bool IsCommitFailure(Exception exception)
        {
            foreach (var nestedException in ExceptionAndNestedExceptions(exception))
            {
                if (nestedException.Data.Contains(CommitFailureDataKey))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Marks the <paramref name="exception"/>, and every exception nested within it, as a commit failure (<see cref="CommitFailureDataKey"/>).
        /// </summary>
        static void MarkAsCommitFailure(Exception exception)
        {
            foreach (var nestedException in ExceptionAndNestedExceptions(exception))
            {
                nestedException.Data[CommitFailureDataKey] = true;
            }
        }

        /// <summary>
        /// Marks the <paramref name="exception"/>, and every exception nested within it, as a partial commit failure. Every nested exception carries the mark because a retry policy can also match an inner exception on its own.
        /// </summary>
        static void MarkAsPartialCommitFailure(Exception exception)
        {
            foreach (var nestedException in ExceptionAndNestedExceptions(exception))
            {
                nestedException.Data[PartialCommitFailureDataKey] = true;
            }
        }

        /// <summary>
        /// The <paramref name="exception"/> and every exception nested within it: its <see cref="Exception.InnerException"/> chain, and the inner exceptions of any <see cref="AggregateException"/> in it.
        /// </summary>
        internal static IEnumerable<Exception> ExceptionAndNestedExceptions(Exception exception)
        {
            var pendingExceptions = new Stack<Exception>();
            if (exception != null)
            {
                pendingExceptions.Push(exception);
            }
            while (pendingExceptions.Count != 0)
            {
                var currentException = pendingExceptions.Pop();
                yield return currentException;
                if (currentException is AggregateException aggregateException)
                {
                    foreach (var innerException in aggregateException.InnerExceptions)
                    {
                        pendingExceptions.Push(innerException);
                    }
                }
                else if (currentException.InnerException != null)
                {
                    pendingExceptions.Push(currentException.InnerException);
                }
            }
        }
    }
}
