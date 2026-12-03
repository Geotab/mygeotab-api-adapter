using Dapper;
using Dapper.Contrib.Extensions;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Npgsql;
using Polly;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="TimeoutRetryDatabaseTests"/> one at a time: they share a table, and each measures how long
    /// its statements wait.
    /// </summary>
    [CollectionDefinition(nameof(TimeoutRetryDatabaseTestCollection), DisableParallelization = true)]
    public class TimeoutRetryDatabaseTestCollection
    {
    }

    /// <summary>
    /// A row of the table that <see cref="TimeoutRetryDatabaseTests"/> creates for itself and drops afterwards. The key is the
    /// only column, so that a row sent twice in one transaction is a primary key violation.
    /// </summary>
    [Table(TableName)]
    public class DbTimeoutRetryTestRow : IDbEntity
    {
        public const string TableName = "TimeoutRetryTestRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// A row of the second table that <see cref="TimeoutRetryDatabaseTests"/> creates for itself and drops afterwards: keyed by
    /// <c>id</c>, as the tables that the entity persister bulk-updates and bulk-deletes are.
    /// </summary>
    [Table(TableName)]
    public class DbTimeoutRetryTestKeyedRow : IDbEntity
    {
        public const string TableName = "TimeoutRetryTestKeyedRows";

        /// <inheritdoc/>
        [Write(false)]
        public string DatabaseTableName => TableName;

        /// <inheritdoc/>
        [Write(false)]
        public Common.DatabaseWriteOperationType DatabaseWriteOperationType { get; set; }

        [ExplicitKey]
        public long id { get; set; }

        public long Value { get; set; }
    }

    /// <summary>
    /// A statement that times out inside a unit of work, against a real database, run as the services run their units of
    /// work: inside the transaction retry policy; on failure, roll back and rethrow. A statement that needs longer than the
    /// initial command timeout has to be given more time on a later attempt, and no statement may be run again in the
    /// transaction in which it timed out: every attempt runs in a new transaction.
    /// <para>
    /// The command timeout is 3 seconds, standing in for TimeoutSecondsForDatabaseTasks. On PostgreSQL the connection
    /// string's own Command Timeout is set to the same 3 seconds, as a deployment whose connection string sets none has 30
    /// seconds; the adapter raises it (see <see cref="ConnectionProvider"/>). A statement is held up for longer by sleeping, or
    /// by a lock that a second connection holds for a while: on a key the statement has to insert, on a row it has to update
    /// or delete, or on the whole table.
    /// </para>
    /// <para>
    /// Opt-in, like <see cref="UnitOfWorkPartialCommitDatabaseTests"/>, and through the same environment variables: a test is
    /// skipped without a connection string. Each test creates the table it uses, <see cref="DbTimeoutRetryTestRow.TableName"/>
    /// or <see cref="DbTimeoutRetryTestKeyedRow.TableName"/>, and drops it afterwards; it touches nothing else in the database.
    /// </para>
    /// </summary>
    [Collection(nameof(TimeoutRetryDatabaseTestCollection))]
    public class TimeoutRetryDatabaseTests
    {
        const int CommandTimeoutSeconds = 3;
        const int MaxAttemptsBeforeTheTestStops = 3;
        // Two bulk copy batches on SQL Server (GenericEntityPersister sends 10,000 rows per batch); the blocked key is in the second.
        const int BulkRowCount = 15000;
        const long BlockedValue = 12000;
        const int KeyedRowCount = 1000;
        const long LockedKeyedRowId = 500;
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        /// <summary>
        /// The outcome of a unit of work run inside the transaction retry policy: how many attempts it took, what each failed
        /// attempt failed with, and what the policy finally threw, if anything.
        /// </summary>
        sealed record Outcome(int Attempts, IReadOnlyList<Exception> Failures, Exception Thrown);

        static string ConnectionStringForTest(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            if (provider == "PostgreSQL")
            {
                return new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = CommandTimeoutSeconds }.ConnectionString;
            }
            return connectionString;
        }

        static IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> CreateContext(string provider, string connectionString)
        {
            var connectionInfo = new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, CommandTimeoutSeconds);
            return new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo)));
        }

        static async Task CreateTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""TimeoutRetryTestRows""; CREATE TABLE public.""TimeoutRetryTestRows"" (""Value"" bigint NOT NULL PRIMARY KEY);",
                "DROP TABLE IF EXISTS [dbo].[TimeoutRetryTestRows]; CREATE TABLE [dbo].[TimeoutRetryTestRows] ([Value] bigint NOT NULL CONSTRAINT [PK_TimeoutRetryTestRows] PRIMARY KEY);"));
        }

        static async Task DropTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""TimeoutRetryTestRows"";",
                "DROP TABLE IF EXISTS [dbo].[TimeoutRetryTestRows];"));
        }

        static async Task<long[]> ReadValuesAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var values = await connection.QueryAsync<long>(Sql(provider,
                @"SELECT ""Value"" FROM public.""TimeoutRetryTestRows"" ORDER BY ""Value"";",
                "SELECT [Value] FROM [dbo].[TimeoutRetryTestRows] ORDER BY [Value];"));
            return values.ToArray();
        }

        static List<DbTimeoutRetryTestRow> BulkRows() => Enumerable.Range(1, BulkRowCount)
            .Select(value => new DbTimeoutRetryTestRow { Value = value, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert })
            .ToList();

        /// <summary>
        /// Creates the keyed table with <see cref="KeyedRowCount"/> rows, ids 1 to <see cref="KeyedRowCount"/>, each with the value 0.
        /// </summary>
        static async Task CreateKeyedTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""TimeoutRetryTestKeyedRows""; CREATE TABLE public.""TimeoutRetryTestKeyedRows"" (id bigint NOT NULL PRIMARY KEY, ""Value"" bigint NOT NULL);
                  INSERT INTO public.""TimeoutRetryTestKeyedRows"" (id, ""Value"") SELECT g, 0 FROM generate_series(1, @Count) g;",
                @"DROP TABLE IF EXISTS [dbo].[TimeoutRetryTestKeyedRows]; CREATE TABLE [dbo].[TimeoutRetryTestKeyedRows] ([id] bigint NOT NULL CONSTRAINT [PK_TimeoutRetryTestKeyedRows] PRIMARY KEY, [Value] bigint NOT NULL);
                  INSERT INTO [dbo].[TimeoutRetryTestKeyedRows] ([id], [Value]) SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 0 FROM sys.all_objects a CROSS JOIN sys.all_objects b;"),
                new { Count = KeyedRowCount });
        }

        static async Task DropKeyedTableAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider,
                @"DROP TABLE IF EXISTS public.""TimeoutRetryTestKeyedRows"";",
                "DROP TABLE IF EXISTS [dbo].[TimeoutRetryTestKeyedRows];"));
        }

        /// <summary>
        /// The keyed table's values, in the order of their ids.
        /// </summary>
        static async Task<long[]> ReadKeyedValuesAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var values = await connection.QueryAsync<long>(Sql(provider,
                @"SELECT ""Value"" FROM public.""TimeoutRetryTestKeyedRows"" ORDER BY id;",
                "SELECT [Value] FROM [dbo].[TimeoutRetryTestKeyedRows] ORDER BY [id];"));
            return values.ToArray();
        }

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds a lock on <see cref="BlockedValue"/>: it inserts that
        /// key in a transaction it holds open, so that a statement inserting the same key waits for it, and rolls back after
        /// <paramref name="holdFor"/>.
        /// </summary>
        static Task<Outcome> WhileARowLockIsHeldAsync(string provider, string connectionString, TimeSpan holdFor, Func<Task<Outcome>> work) =>
            WhileALockIsHeldAsync(provider, connectionString,
                $@"INSERT INTO public.""TimeoutRetryTestRows"" (""Value"") VALUES ({BlockedValue});",
                $"INSERT INTO [dbo].[TimeoutRetryTestRows] ([Value]) VALUES ({BlockedValue});", holdFor, work);

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds a lock on the keyed row <see cref="LockedKeyedRowId"/>: it
        /// updates that row in a transaction it holds open, and rolls back after <paramref name="holdFor"/>.
        /// </summary>
        static Task<Outcome> WhileAKeyedRowIsLockedAsync(string provider, string connectionString, TimeSpan holdFor, Func<Task<Outcome>> work) =>
            WhileALockIsHeldAsync(provider, connectionString,
                $@"UPDATE public.""TimeoutRetryTestKeyedRows"" SET ""Value"" = -1 WHERE id = {LockedKeyedRowId};",
                $"UPDATE [dbo].[TimeoutRetryTestKeyedRows] SET [Value] = -1 WHERE [id] = {LockedKeyedRowId};", holdFor, work);

        /// <summary>
        /// Runs <paramref name="work"/> while a second connection holds the locks that <paramref name="postgreSql"/> or
        /// <paramref name="sqlServer"/> takes, in a transaction it holds open, and rolls back after <paramref name="holdFor"/>.
        /// </summary>
        static async Task<Outcome> WhileALockIsHeldAsync(string provider, string connectionString, string postgreSql, string sqlServer, TimeSpan holdFor, Func<Task<Outcome>> work)
        {
            using var connection = OpenConnection(provider, connectionString);
            using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(Sql(provider, postgreSql, sqlServer), null, transaction);
            var release = ReleaseAfterAsync(transaction, holdFor);
            var outcome = await work();
            await release;
            return outcome;
        }

        static async Task ReleaseAfterAsync(DbTransaction transaction, TimeSpan holdFor)
        {
            await Task.Delay(holdFor);
            await transaction.RollbackAsync();
        }

        /// <summary>
        /// Runs <paramref name="work"/> in a <see cref="UnitOfWork"/> inside the transaction retry policy, as the services do,
        /// and commits; on failure, records the failure, rolls back and rethrows. <paramref name="work"/> gets the attempt
        /// number. The test stops the policy after <paramref name="maxAttempts"/> attempts.
        /// </summary>
        static async Task<Outcome> RunUnitOfWorkAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<int, CancellationTokenSource, Task> work, int maxAttempts = MaxAttemptsBeforeTheTestStops)
        {
            var asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var exceptionHelper = new ExceptionHelper();
            var failures = new List<Exception>();
            var attempts = 0;
            Exception thrown = null;

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        attempts++;
                        if (attempts > maxAttempts)
                        {
                            throw new InvalidOperationException($"Stopped by the test after {maxAttempts} attempts.");
                        }

                        using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                await work(attempts, cancellationTokenSource);
                                await adapterUOW.CommitAsync();
                            }
                            catch (Exception ex)
                            {
                                failures.Add(ex);
                                exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"Attempt {attempts} caught an exception");
                                await adapterUOW.RollBackAsync();
                                throw;
                            }
                        }
                    }, new Context());
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }
            }
            return new Outcome(attempts, failures, thrown);
        }

        static string Describe(Outcome outcome) =>
            $"Attempts: {outcome.Attempts}. Thrown: {outcome.Thrown?.GetType().Name}: {outcome.Thrown?.Message}. Failures: "
            + string.Join(" | ", outcome.Failures.Select(failure => string.Join(" -> ", UnitOfWork.ExceptionAndNestedExceptions(failure).Select(nested => $"{nested.GetType().Name}: {nested.Message}"))));

        /// <summary>
        /// Asserts that the unit of work succeeded, after at least one attempt that failed with a command timeout - its first.
        /// </summary>
        static void AssertSucceededAfterATimeout(Outcome outcome)
        {
            Assert.True(outcome.Thrown == null, Describe(outcome));
            Assert.True(outcome.Failures.Count >= 1 && DatabaseResilienceHelper.IsCommandTimeout(outcome.Failures[0]), Describe(outcome));
        }

        static bool AnyNestedMessageContains(Exception exception, string text) =>
            UnitOfWork.ExceptionAndNestedExceptions(exception).Any(nested => nested.Message.Contains(text, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// A statement that needs 5 seconds, longer than the 3-second command timeout, runs inside a unit of work. Its first
        /// attempt times out; a later one has to be given enough time, and succeed. On PostgreSQL the timeout aborts the
        /// transaction, so the statement can't be run again in it.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStatementThatNeedsLongerThanTheTimeout_SucceedsOnALaterAttempt(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            var context = CreateContext(provider, connectionString);
            var repo = new BaseRepository<DbTimeoutRetryTestRow>(context);

            var outcome = await RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                await repo.ExecuteAsync(Sql(provider, "SELECT pg_sleep(5);", "WAITFOR DELAY '00:00:05';"), null, cancellationTokenSource));

            AssertSucceededAfterATimeout(outcome);
            Assert.All(outcome.Failures, failure => Assert.False(AnyNestedMessageContains(failure, DatabaseResilienceHelper.SqlTransactionAbortedString), Describe(outcome)));
        }

        /// <summary>
        /// A batch that inserts a row and then needs 5 seconds, longer than the 3-second command timeout, runs inside a unit of
        /// work. On SQL Server the timeout leaves the transaction open with the row in it, so running the batch again in that
        /// transaction would insert the row twice; on PostgreSQL the timeout aborts the transaction. A later attempt, in a new
        /// transaction, has to be given enough time, and succeed. Afterwards the row is there, once.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnInsertFollowedByAStatementThatNeedsLongerThanTheTimeout_IsNotRunAgainInTheSameTransaction(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            await CreateTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var repo = new BaseRepository<DbTimeoutRetryTestRow>(context);

                var outcome = await RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                    await repo.ExecuteAsync(Sql(provider,
                        @"INSERT INTO public.""TimeoutRetryTestRows"" (""Value"") VALUES (1); SELECT pg_sleep(5);",
                        "INSERT INTO [dbo].[TimeoutRetryTestRows] ([Value]) VALUES (1); WAITFOR DELAY '00:00:05';"), null, cancellationTokenSource));

                AssertSucceededAfterATimeout(outcome);
                Assert.All(outcome.Failures, failure => Assert.False(AnyNestedMessageContains(failure, DatabaseResilienceHelper.PKViolationString), Describe(outcome)));
                Assert.Equal(new long[] { 1 }, await ReadValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// A bulk insert of 15,000 rows runs inside a unit of work while a second connection holds a lock on one key it has to
        /// insert, for 30 seconds: longer than the command timeout, and longer than several attempts at it. Every attempt that
        /// times out has to end with its transaction, without its rows sent again in the same transaction, and a later attempt
        /// has to be given enough time to wait for the lock, and succeed. Afterwards every row is there, once. (On PostgreSQL a
        /// COPY that times out breaks its connection without cancelling the statement, so the server may hold that attempt's
        /// locks until it notices; the next attempt then waits for them too, which its longer timeout covers.)
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ABulkInsertHeldUpLongerThanTheTimeout_SucceedsOnALaterAttempt_WithoutSendingRowsTwice(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            await CreateTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var persister = new GenericEntityPersister<DbTimeoutRetryTestRow>(new EntityPersistenceLogger());
                var rows = BulkRows();

                var outcome = await WhileARowLockIsHeldAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                    RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug)));

                AssertSucceededAfterATimeout(outcome);
                Assert.All(outcome.Failures, failure => Assert.False(AnyNestedMessageContains(failure, DatabaseResilienceHelper.PKViolationString), Describe(outcome)));
                Assert.All(outcome.Failures, failure => Assert.False(AnyNestedMessageContains(failure, DatabaseResilienceHelper.SqlTransactionAbortedString), Describe(outcome)));
                Assert.Equal(Enumerable.Range(1, BulkRowCount).Select(value => (long)value), await ReadValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// SQL Server can end a transaction itself on an error whose message reports a timeout - a wait for a memory grant
        /// that ran out of time (error 8645), for example. Here a lock timeout (error 1222, "Lock request time out period
        /// exceeded") with XACT_ABORT on stands in for it, in the first attempt's bulk insert: the server rolls the transaction
        /// back. The bulk insert can't be run again in that transaction; a new attempt, in a new transaction, has to succeed.
        /// </summary>
        [Fact]
        public async Task SqlServer_AnErrorThatReportsATimeoutAndEndsTheTransaction_IsRetriedInANewTransaction()
        {
            const string provider = "SQLServer";
            var connectionString = ConnectionStringForTest(provider);
            await CreateTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var persister = new GenericEntityPersister<DbTimeoutRetryTestRow>(new EntityPersistenceLogger());
                var rows = BulkRows();

                var outcome = await WhileARowLockIsHeldAsync(provider, connectionString, TimeSpan.FromSeconds(6), () =>
                    RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                    {
                        if (attempt == 1)
                        {
                            using var command = new SqlCommand("SET XACT_ABORT ON; SET LOCK_TIMEOUT 1000;", context.GetSqlConnection(), context.GetSqlTransaction());
                            await command.ExecuteNonQueryAsync();
                        }
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug);
                    }));

                Assert.True(outcome.Thrown == null, Describe(outcome));
                Assert.True(AnyNestedMessageContains(outcome.Failures.First(), "Lock request time out period exceeded"), Describe(outcome));
                Assert.Equal(Enumerable.Range(1, BulkRowCount).Select(value => (long)value), await ReadValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// A bulk insert runs inside a unit of work while a second connection holds a lock on the whole table for 30 seconds,
        /// so that the bulk insert can't even start. On PostgreSQL the start of a COPY, before its importer's timeout can be set,
        /// runs under the connection's own command timeout - here 3 seconds, as the connection string asks - which the adapter
        /// raises to the longest any command is given, so the bulk insert waits for the lock and succeeds. On SQL Server the
        /// bulk copy's own timeout covers its start: its first attempt times out, and a later one succeeds.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ABulkInsertWhoseStartIsHeldUpByATableLock_Succeeds(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            await CreateTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var persister = new GenericEntityPersister<DbTimeoutRetryTestRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, 100).Select(value => new DbTimeoutRetryTestRow { Value = value, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert }).ToList();

                var outcome = await WhileALockIsHeldAsync(provider, connectionString,
                    @"LOCK TABLE public.""TimeoutRetryTestRows"" IN SHARE MODE;",
                    "SELECT COUNT(*) FROM [dbo].[TimeoutRetryTestRows] WITH (TABLOCKX, HOLDLOCK);",
                    TimeSpan.FromSeconds(30), () =>
                    RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug)));

                Assert.True(outcome.Thrown == null, Describe(outcome));
                if (provider == "PostgreSQL")
                {
                    // The COPY's start waits under the connection's raised command timeout, so the first attempt succeeds.
                    Assert.True(outcome.Attempts == 1, Describe(outcome));
                }
                Assert.Equal(Enumerable.Range(1, 100).Select(value => (long)value), await ReadValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// Both of the connections that a unit of work opens on PostgreSQL - the one for its commands and the one for its bulk
        /// operations - get the raised command timeout, though the connection string sets 3 seconds.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_TheConnectionsThatTheProviderOpens_HaveTheRaisedCommandTimeout()
        {
            var connectionString = ConnectionStringForTest("PostgreSQL");
            var connectionProvider = new ConnectionProvider(new ConnectionInfo(connectionString, "PostgreSQL", Databases.AdapterDatabase, CommandTimeoutSeconds));

            using (var connection = await connectionProvider.GetOpenConnectionAsync())
            using (var npgsqlConnection = await connectionProvider.GetOpenNpgsqlConnectionAsync())
            {
                Assert.Equal(DatabaseResilienceHelper.MaxTimeoutSeconds, Assert.IsType<NpgsqlConnection>(connection).CommandTimeout);
                Assert.Equal(DatabaseResilienceHelper.MaxTimeoutSeconds, npgsqlConnection.CommandTimeout);
            }
        }

        /// <summary>
        /// A bulk update of 1,000 rows runs inside a unit of work while a second connection holds a lock on one of the rows,
        /// for 30 seconds. A later attempt has to be given enough time to wait for the lock, and succeed. Afterwards every row
        /// has its new value.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ABulkUpdateHeldUpLongerThanTheTimeout_SucceedsOnALaterAttempt(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            await CreateKeyedTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var persister = new GenericEntityPersister<DbTimeoutRetryTestKeyedRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, KeyedRowCount)
                    .Select(id => new DbTimeoutRetryTestKeyedRow { id = id, Value = id, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update })
                    .ToList();

                var outcome = await WhileAKeyedRowIsLockedAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                    RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug)));

                AssertSucceededAfterATimeout(outcome);
                Assert.Equal(Enumerable.Range(1, KeyedRowCount).Select(id => (long)id), await ReadKeyedValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropKeyedTableAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// A bulk delete of 1,000 rows runs inside a unit of work while a second connection holds a lock on one of the rows,
        /// for 30 seconds. A later attempt has to be given enough time to wait for the lock, and succeed. Afterwards the table
        /// is empty.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ABulkDeleteHeldUpLongerThanTheTimeout_SucceedsOnALaterAttempt(string provider)
        {
            var connectionString = ConnectionStringForTest(provider);
            await CreateKeyedTableAsync(provider, connectionString);
            try
            {
                var context = CreateContext(provider, connectionString);
                var persister = new GenericEntityPersister<DbTimeoutRetryTestKeyedRow>(new EntityPersistenceLogger());
                var rows = Enumerable.Range(1, KeyedRowCount)
                    .Select(id => new DbTimeoutRetryTestKeyedRow { id = id, DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete })
                    .ToList();

                var outcome = await WhileAKeyedRowIsLockedAsync(provider, connectionString, TimeSpan.FromSeconds(30), () =>
                    RunUnitOfWorkAsync(context, async (attempt, cancellationTokenSource) =>
                        await persister.PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Debug)));

                AssertSucceededAfterATimeout(outcome);
                Assert.Empty(await ReadKeyedValuesAsync(provider, connectionString));
            }
            finally
            {
                await DropKeyedTableAsync(provider, connectionString);
            }
        }
    }
}
