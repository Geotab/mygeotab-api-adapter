using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using Npgsql;
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(Exception)"/> given real SqlExceptions, which
    /// can't be constructed: the SQL Server rules for an error's severity, a lock timeout and a command timeout go by the
    /// errors' numbers and severities, never by their text, because
    /// SqlClient translates its own messages into the process's UI culture, and the database's own message can name an object
    /// whose name contains "timeout". Each failure is classified bare and wrapped as <see cref="BaseRepository{T}"/> wraps
    /// what a command throws: an error of severity 16 is the one index's, also when its message contains "timeout", one of
    /// severity 17 ends the run, a lock timeout (1222) is the table's, and SqlClient's command timeout (-2) ends the run -
    /// also under the French UI culture, whose message for it has no "timeout" in it, so that a pass proves the number rule
    /// and not the text rule. On PostgreSQL, a statement stopped by its session's statement_timeout (a bare PostgresException
    /// 57014) and one that runs past Npgsql's own command timeout (an NpgsqlException whose inner exception is a
    /// TimeoutException) both end the run. <see cref="DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(Exception)"/>
    /// calls each of the three timeouts - SqlClient's -2, the 57014 and Npgsql's - the table's instead
    /// (<see cref="MaintenanceStatementFailureScope.ThisTableTimedOut"/>); Npgsql's also as the maintenance statements'
    /// single-attempt <see cref="BaseRepository{T}"/> delivers it, without its NpgsqlException.
    /// <para>
    /// Opt-in: set MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING and/or MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// to the connection string of a scratch database; without one, a test is skipped. The lock timeout test creates a table,
    /// dbo.Maint42366ClassifierLock (dropping any that an earlier run left), and drops it at the end; the others create
    /// nothing. The PostgreSQL tests set statement_timeout on an unpooled connection of their own, so no other session gets it.
    /// </para>
    /// </summary>
    public class DatabaseResilienceHelperMaintenanceFailureDatabaseTests
    {
        const string LockTableName = "Maint42366ClassifierLock";

        static async Task<SqlConnection> OpenAsync(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        /// <summary>
        /// Runs <paramref name="sql"/>, which must fail, and returns the SqlException it fails with.
        /// </summary>
        static async Task<SqlException> FailingCommandAsync(SqlConnection connection, string sql, int commandTimeoutSeconds = 30)
        {
            using var command = new SqlCommand(sql, connection) { CommandTimeout = commandTimeoutSeconds };
            return await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }

        /// <summary>
        /// The failure as an assertion's message describes it: an SqlException's errors, with their numbers and severities, or
        /// any other exception's type, SQLSTATE if it has one, message and inner exception.
        /// </summary>
        static string Describe(Exception exception) => exception is SqlException sqlException
            ? $"the SqlException with errors: {string.Join("; ", sqlException.Errors.Cast<SqlError>().Select(error => $"{error.Number} (severity {error.Class}): {error.Message}"))}"
            : $"the {exception.GetType().Name}{(exception is PostgresException postgresException ? $" {postgresException.SqlState}" : "")}: {exception.Message} (inner: {exception.InnerException?.GetType().Name ?? "none"})";

        static void AssertClassifiedBareAndWrapped(Exception exception, MaintenanceStatementFailureScope expected)
        {
            Assert.True(expected == DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(exception), $"Expected {expected} for {Describe(exception)}.");
            var wrapped = new DatabaseConnectionException("Exception encountered while attempting database operation.", exception);
            Assert.True(expected == DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(wrapped), $"Expected {expected} for it wrapped, {Describe(exception)}.");
        }

        /// <summary>
        /// Asserts that the Level 1 classifier calls the timeout, bare and wrapped, the table's.
        /// </summary>
        static void AssertLevel1CallsItTheTablesTimeout(Exception exception)
        {
            const MaintenanceStatementFailureScope expected = MaintenanceStatementFailureScope.ThisTableTimedOut;
            Assert.True(expected == DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(exception), $"Expected the Level 1 classifier to return {expected} for {Describe(exception)}.");
            var wrapped = new DatabaseConnectionException("Exception encountered while attempting database operation.", exception);
            Assert.True(expected == DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(wrapped), $"Expected the Level 1 classifier to return {expected} for it wrapped, {Describe(exception)}.");
        }

        /// <summary>
        /// An error of severity 16 raised by the statement is the one index's; one of severity 17 is database-wide, and ends
        /// the run.
        /// </summary>
        [Theory]
        [InlineData(16, MaintenanceStatementFailureScope.ThisObject)]
        [InlineData(17, MaintenanceStatementFailureScope.RunEnding)]
        public async Task SqlServer_ARaisedError_IsClassifiedBySeverity(int severity, MaintenanceStatementFailureScope expected)
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            await using var connection = await OpenAsync(connectionString);

            var sqlException = await FailingCommandAsync(connection, $"RAISERROR(N'Maintenance refused by a test.', {severity}, 1);");

            Assert.Contains(sqlException.Errors.Cast<SqlError>(), error => error.Class == severity);
            AssertClassifiedBareAndWrapped(sqlException, expected);
        }

        /// <summary>
        /// An error of severity 16 whose message contains "timeout" - as one naming an index such as IX_SessionTimeouts
        /// does - is still the one index's: the database's message text is not read for a timeout, only SqlClient's error
        /// numbers are.
        /// </summary>
        [Fact]
        public async Task SqlServer_ARaisedErrorWhoseMessageContainsTimeout_IsTheIndexs()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            await using var connection = await OpenAsync(connectionString);

            var sqlException = await FailingCommandAsync(connection, "RAISERROR(N'Cannot rebuild index IX_SessionTimeouts on table dbo.SessionTimeouts: refused by a test.', 16, 1);");

            Assert.Contains(sqlException.Errors.Cast<SqlError>(), error => error.Class == 16);
            Assert.Contains(DatabaseResilienceHelper.TimeoutString, sqlException.Message.ToLowerInvariant());
            AssertClassifiedBareAndWrapped(sqlException, MaintenanceStatementFailureScope.ThisObject);
        }

        /// <summary>
        /// A statement that waits longer than its session's LOCK_TIMEOUT for a lock another connection holds fails with 1222,
        /// which is the table's.
        /// </summary>
        [Fact]
        public async Task SqlServer_ALockTimeout_IsTheTables()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            await using var connection = await OpenAsync(connectionString);
            using (var setUp = new SqlCommand($"DROP TABLE IF EXISTS [dbo].[{LockTableName}]; CREATE TABLE [dbo].[{LockTableName}] (Id int NOT NULL); INSERT INTO [dbo].[{LockTableName}] (Id) VALUES (1);", connection))
            {
                await setUp.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            try
            {
                await using var lockHolder = await OpenAsync(connectionString);
                await using var lockTransaction = (SqlTransaction)await lockHolder.BeginTransactionAsync(TestContext.Current.CancellationToken);
                using (var holdLock = new SqlCommand($"SELECT COUNT(*) FROM [dbo].[{LockTableName}] WITH (TABLOCKX, HOLDLOCK);", lockHolder, lockTransaction))
                {
                    await holdLock.ExecuteScalarAsync(TestContext.Current.CancellationToken);
                }

                var sqlException = await FailingCommandAsync(connection, $"SET LOCK_TIMEOUT 1000; SELECT COUNT(*) FROM [dbo].[{LockTableName}];");

                Assert.Contains(sqlException.Errors.Cast<SqlError>(), error => error.Number == 1222);
                AssertClassifiedBareAndWrapped(sqlException, MaintenanceStatementFailureScope.ThisTableLocked);
                await lockTransaction.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                using var cleanUp = new SqlCommand($"SET LOCK_TIMEOUT -1; DROP TABLE IF EXISTS [dbo].[{LockTableName}];", connection);
                await cleanUp.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }

        /// <summary>
        /// A statement that runs past its command timeout fails with SqlClient's -2, which ends the run, and which the Level 1
        /// classifier calls the table's timeout: in the default culture, and under the French UI culture, whose message for it doesn't contain "timeout" (checked first, so that
        /// the case can't pass on the text rule). The command runs synchronously, on the test's thread: run asynchronously,
        /// SqlClient builds the timeout's message on another thread, in that thread's culture, and it arrives in English.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("fr-FR")]
        public void SqlServer_ACommandTimeout_EndsTheRun_AndIsALevel1TablesTimeout_WhateverTheLanguageOfItsMessage(string uiCulture)
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("SQLServer");
            var originalUICulture = CultureInfo.CurrentUICulture;
            try
            {
                if (uiCulture != null)
                {
                    CultureInfo.CurrentUICulture = new CultureInfo(uiCulture);
                }
                using var connection = new SqlConnection(connectionString);
                connection.Open();
                using var command = new SqlCommand("WAITFOR DELAY '00:00:10';", connection) { CommandTimeout = 1 };

                var sqlException = Assert.Throws<SqlException>(() => command.ExecuteNonQuery());

                Assert.Contains(sqlException.Errors.Cast<SqlError>(), error => error.Number == -2);
                if (uiCulture != null)
                {
                    var message = sqlException.Message.ToLowerInvariant();
                    Assert.False(message.Contains(DatabaseResilienceHelper.TimeoutString) || message.Contains(DatabaseResilienceHelper.TimeoutString2),
                        $"The command timeout's message under {uiCulture} reports a timeout in English, so this case can't tell the number rule from the text rule: {sqlException.Message}");
                }
                AssertClassifiedBareAndWrapped(sqlException, MaintenanceStatementFailureScope.RunEnding);
                AssertLevel1CallsItTheTablesTimeout(sqlException);
            }
            finally
            {
                CultureInfo.CurrentUICulture = originalUICulture;
            }
        }

        /// <summary>
        /// A connection to the PostgreSQL scratch database that is not pooled, so that a setting a test makes on its session
        /// ends with it.
        /// </summary>
        static async Task<NpgsqlConnection> OpenUnpooledPostgreSqlAsync(string connectionString)
        {
            var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        /// <summary>
        /// A statement that runs past its session's statement_timeout fails with a bare PostgresException 57014, which ends
        /// the run, and which the Level 1 classifier calls the table's timeout.
        /// </summary>
        [Fact]
        public async Task PostgreSql_AStatementTimeout_EndsTheRun_AndIsALevel1TablesTimeout()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenUnpooledPostgreSqlAsync(connectionString);
            await using (var setTimeout = new NpgsqlCommand("SET statement_timeout = '1s';", connection))
            {
                await setTimeout.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            await using var command = new NpgsqlCommand("SELECT pg_sleep(10);", connection) { CommandTimeout = 30 };

            var postgresException = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));

            Assert.Equal(PostgresErrorCodes.QueryCanceled, postgresException.SqlState);
            AssertClassifiedBareAndWrapped(postgresException, MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1CallsItTheTablesTimeout(postgresException);
        }

        /// <summary>
        /// A statement that runs past Npgsql's own command timeout fails with an NpgsqlException that is not a
        /// PostgresException, whose inner exception is a TimeoutException: Npgsql cancels the statement and drops the 57014
        /// its cancel request brings. It ends the run, and the Level 1 classifier calls it the table's timeout.
        /// </summary>
        [Fact]
        public async Task PostgreSql_AnNpgsqlCommandTimeout_EndsTheRun_AndIsALevel1TablesTimeout()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenUnpooledPostgreSqlAsync(connectionString);
            await using var command = new NpgsqlCommand("SELECT pg_sleep(10);", connection) { CommandTimeout = 1 };

            var npgsqlException = await Assert.ThrowsAnyAsync<NpgsqlException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));

            Assert.False(npgsqlException is PostgresException, $"Npgsql's command timeout arrived as {Describe(npgsqlException)}, not as an NpgsqlException that is not a PostgresException.");
            Assert.IsType<TimeoutException>(npgsqlException.InnerException);
            AssertClassifiedBareAndWrapped(npgsqlException, MaintenanceStatementFailureScope.RunEnding);
            AssertLevel1CallsItTheTablesTimeout(npgsqlException);
        }

        /// <summary>
        /// Npgsql's command timeout as the maintenance statements meet it, through a single-attempt
        /// <see cref="BaseRepository{T}"/> given a command timeout of a second: the repository's command retry policy rethrows
        /// the TimeoutException inside the NpgsqlException alone, so what the caller catches is a
        /// <see cref="DatabaseConnectionException"/> whose inner exception is that TimeoutException, with no provider exception in
        /// the chain. The Level 1 classifier calls it the table's timeout; the general classifier still ends the run on it.
        /// </summary>
        [Fact]
        public async Task PostgreSql_AnNpgsqlCommandTimeoutAsTheRepositoryDeliversIt_EndsALevel2Run_AndIsALevel1TablesTimeout()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext("PostgreSQL", connectionString);
            var repository = new BaseRepository<DbDBMaintenanceLog2>(context, 1);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

            var failure = await Assert.ThrowsAsync<DatabaseConnectionException>(() => repository.ExecuteAsync("SELECT pg_sleep(10);", null, cancellationTokenSource, true, context));

            Assert.True(failure.InnerException?.GetType() == typeof(TimeoutException) && failure.InnerException.InnerException == null,
                $"Npgsql's command timeout arrived from the repository as {Describe(failure)}, inner {(failure.InnerException == null ? "none" : Describe(failure.InnerException))}, not as a DatabaseConnectionException around a TimeoutException alone.");
            Assert.Equal(MaintenanceStatementFailureScope.RunEnding, DatabaseResilienceHelper.ClassifyMaintenanceStatementFailure(failure));
            Assert.Equal(MaintenanceStatementFailureScope.ThisTableTimedOut, DatabaseResilienceHelper.ClassifyLevel1TableStatementFailure(failure));
        }
    }
}
