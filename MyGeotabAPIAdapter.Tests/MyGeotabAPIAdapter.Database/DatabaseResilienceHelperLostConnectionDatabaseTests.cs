using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Npgsql;
using Polly;
using Polly.Utilities;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The transaction policy against a real database, on each engine, when connections are lost: a unit of work whose session
    /// is ended from another connection on every attempt, as when its batch crashes its backend every time; and a unit of work
    /// run after every connection in the pool has been ended, as a server restart leaves them, which an ordinary outage must
    /// get through. The cases count attempts, so they replace Polly's clock with one that doesn't wait.
    /// <para>
    /// Opt-in, as <see cref="UnitOfWorkPartialCommitDatabaseTests"/> is: set MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database. The cases
    /// write nothing but a temporary table of their own; each connects with an application name of its own and ends only sessions that carry it. The login must be
    /// able to end its own sessions and see them: on SQL Server, KILL needs ALTER ANY CONNECTION, and seeing another session
    /// needs VIEW SERVER STATE.
    /// </para>
    /// </summary>
    [Collection(nameof(PollyClockTestCollection))]
    public sealed class DatabaseResilienceHelperLostConnectionDatabaseTests : IDisposable
    {
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// A number of attempts far beyond any sensible limit on lost connections in one execution: the delegate stops ending its
        /// session after it, so that a policy without a limit still comes to an end.
        /// </summary>
        const int AttemptsFarBeyondAnySensibleCap = 30;

        /// <summary>
        /// How many connections the pool holds when the outage ends them all.
        /// </summary>
        const int PooledConnections = 20;

        public DatabaseResilienceHelperLostConnectionDatabaseTests()
        {
            SystemClock.SleepAsync = (_, _) => Task.CompletedTask;
        }

        public void Dispose()
        {
            SystemClock.Reset();
        }

        /// <summary>
        /// The scratch database's connection string with an application name unique to this run of the case, so that its
        /// connections have a pool of their own and the case ends only its own sessions.
        /// </summary>
        static string WithOwnApplicationName(string provider, string connectionString, out string applicationName)
        {
            applicationName = $"LostConnectionTest-{Guid.NewGuid():N}".Substring(0, 30);
            DbConnectionStringBuilder builder = provider == "PostgreSQL" ? new NpgsqlConnectionStringBuilder(connectionString) : new SqlConnectionStringBuilder(connectionString);
            builder["Application Name"] = applicationName;
            return builder.ConnectionString;
        }

        /// <summary>
        /// Ends every session of the scratch database that carries <paramref name="applicationName"/>, from a connection of the
        /// test's own, and waits until the server has ended them. Returns how many it ended. The test's connection is not pooled:
        /// taken from the pool the contexts use, it would be one of the pool's connections, spared because it is the one
        /// ending the others, and handed back to the pool alive, for the next unit of work to take.
        /// </summary>
        static async Task<int> EndSessionsAsync(string provider, string connectionString, string applicationName)
        {
            DbConnectionStringBuilder adminBuilder = provider == "PostgreSQL" ? new NpgsqlConnectionStringBuilder(connectionString) : new SqlConnectionStringBuilder(connectionString);
            adminBuilder["Pooling"] = false;
            using var adminConnection = UnitOfWorkPartialCommitDatabaseTests.OpenConnection(provider, adminBuilder.ConnectionString);
            var sessionsSql = provider == "PostgreSQL"
                ? "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND application_name = @ApplicationName AND pid <> pg_backend_pid();"
                : "SELECT session_id FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND program_name = @ApplicationName AND session_id <> @@SPID;";
            var sessionIds = (await adminConnection.QueryAsync<int>(sessionsSql, new { ApplicationName = applicationName })).ToList();
            foreach (var sessionId in sessionIds)
            {
                if (provider == "PostgreSQL")
                {
                    await adminConnection.ExecuteScalarAsync<bool>("SELECT pg_terminate_backend(@SessionId);", new { SessionId = sessionId });
                }
                else
                {
                    await adminConnection.ExecuteAsync($"KILL {sessionId};");
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while ((await adminConnection.QueryAsync<int>(sessionsSql, new { ApplicationName = applicationName })).Any())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Sessions of '{applicationName}' had not ended 30 seconds after they were ended.");
                }
                await Task.Delay(50);
            }
            return sessionIds.Count;
        }

        /// <summary>
        /// One unit of work inside the transaction policy, as the services run one: a statement on the base connection, then
        /// the commit; on failure, log, roll back, rethrow. Before attempt <c>n</c>'s commit, <paramref name="beforeCommit"/>(n) runs.
        /// Returns the attempts made and the failure that ended the execution, if any.
        /// </summary>
        static async Task<(int Attempts, Exception Thrown, List<Exception> Failures)> RunUnitOfWorkAsync(string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, Func<int, Task> beforeCommit)
        {
            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var exceptionHelper = new ExceptionHelper();
            var attempts = 0;
            var failures = new List<Exception>();
            try
            {
                await policy.ExecuteAsync(async _ =>
                {
                    attempts++;
                    using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
                    try
                    {
                        await context.GetConnection().ExecuteScalarAsync<int>("SELECT 1;", transaction: context.GetTransaction());
                        await beforeCommit(attempts);
                        await unitOfWork.CommitAsync();
                    }
                    catch (Exception ex)
                    {
                        failures.Add(ex);
                        exceptionHelper.LogException(ex, NLogLogLevelName.Error, "The test's unit of work caught an exception");
                        await unitOfWork.RollBackAsync();
                        throw;
                    }
                }, new Context());
                return (attempts, null, failures);
            }
            catch (Exception ex)
            {
                return (attempts, ex, failures);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AUnitOfWorkWhoseSessionIsEndedOnEveryAttempt_IsRetriedTenTimesInARow_ThenTheExecutionFails_Marked(string provider)
        {
            var connectionString = WithOwnApplicationName(provider, UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip(provider), out var applicationName);
            var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString);

            // Each attempt's session is ended before its commit, as a backend crash ends it.
            var (attempts, thrown, _) = await RunUnitOfWorkAsync(provider, context, async attempt =>
            {
                if (attempt <= AttemptsFarBeyondAnySensibleCap)
                {
                    await UnitOfWorkPartialCommitDatabaseTests.EndBaseSessionAsync(provider, connectionString, context);
                }
            });

            Assert.True(attempts < AttemptsFarBeyondAnySensibleCap, $"The policy made {attempts} attempts at a unit of work whose session was ended on every attempt.");
            Assert.Equal(DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 1, attempts);
            Assert.NotNull(thrown);
            Assert.True(DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown), $"The failure that ended the execution was not marked: {thrown.GetType().Name}: {thrown.Message}");
            await EndSessionsAsync(provider, connectionString, applicationName);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AfterAnOutageEndedEveryPooledConnection_TheNextUnitOfWorkSucceeds(string provider)
        {
            var connectionString = WithOwnApplicationName(provider, UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip(provider), out var applicationName);

            // Fill the pool: that many units of work open at once, then all returned to it.
            var contexts = Enumerable.Range(0, PooledConnections).Select(_ => UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString)).ToList();
            var unitsOfWork = contexts.Select(context => context.CreateUnitOfWork(Databases.AdapterDatabase)).ToList();
            foreach (var unitOfWork in unitsOfWork)
            {
                await unitOfWork.CommitAsync();
                unitOfWork.Dispose();
            }

            // The outage: every pooled connection's session ends, as a server restart ends them. The server is back at once.
            var ended = await EndSessionsAsync(provider, connectionString, applicationName);
            // Every connection the pool was given is ended (measured: 20 of 20 on both engines; the connection that ends them is
            // not pooled, so it is none of them). What matters is that the pool's connections were ended, and the count is
            // reported below.
            Assert.True(ended >= PooledConnections / 2, $"Only {ended} sessions were found to end, of the {PooledConnections} connections the pool was given.");

            var (attempts, thrown, failures) = await RunUnitOfWorkAsync(provider, UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString), _ => Task.CompletedTask);

            // How many of the pool's dead connections the execution ran into before it got a live one: what a limit on lost
            // connections has to allow for in an ordinary outage.
            TestContext.Current.TestOutputHelper?.WriteLine($"{provider}: {ended} sessions ended; the next unit of work took {attempts} attempt(s); failures: {string.Join(" | ", failures.Select(failure => $"{failure.GetType().Name}: {failure.Message}"))}");
            Assert.Null(thrown);
            await EndSessionsAsync(provider, connectionString, applicationName);
        }

        /// <summary>
        /// Waits until the session <paramref name="sessionId"/> is blocked by another session, as seen from
        /// <paramref name="adminConnection"/>.
        /// </summary>
        static async Task WaitUntilBlockedAsync(DbConnection adminConnection, int sessionId)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await adminConnection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @SessionId AND blocking_session_id <> 0;", new { SessionId = sessionId }) == 0)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Session {sessionId} was not blocked 30 seconds after its update began.");
                }
                await Task.Delay(20);
            }
        }

        /// <summary>
        /// A unit of work chosen as the deadlock victim on every attempt, more times in a row than the limit on lost connections
        /// allows, is retried until the deadlocks stop, and then commits: a deadlock leaves the count of consecutive lost
        /// connections as it was. On SQL Server the policy counts "This SqlTransaction has completed" as a lost connection, and a
        /// rollback can report it. After a deadlock the server has already rolled the victim's transaction back, but SqlClient's
        /// first rollback of it is silent, so the failure that reaches the policy is the deadlock itself, which is not a lost
        /// connection. The case pins that against a change in SqlClient: if the rollback after a deadlock began to report that the
        /// transaction has completed, the policy would count each deadlock as a lost connection and stop this unit of work after
        /// <see cref="DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries"/> + 1 attempts. SQL Server only: the premise
        /// is SqlClient's.
        /// <para>
        /// Each deadlock is set up the same way, on a global temporary table of the case's own with two rows. The unit of work,
        /// at a low deadlock priority, updates row 1; a second connection, at a high deadlock priority and in a transaction of its
        /// own, updates row 2 and then row 1, which waits for the unit of work; once it is seen waiting, the unit of work updates
        /// row 2, which closes the cycle, and the server chooses the unit of work as the victim. The second connection's update
        /// then completes, and its transaction is rolled back.
        /// </para>
        /// </summary>
        [Theory]
        [InlineData("SQLServer")]
        public async Task AUnitOfWorkChosenAsTheDeadlockVictimOnEveryAttempt_IsNotCountedAsLosingItsConnection_AndCommitsOnceTheDeadlocksStop(string provider)
        {
            var connectionString = WithOwnApplicationName(provider, UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip(provider), out var applicationName);
            var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString);
            var deadlockedAttempts = DatabaseResilienceHelper.MaxConsecutiveLostConnectionRetries + 2;
            var tableName = $"##LostConnDeadlock_{Guid.NewGuid():N}";
            var unpooledConnectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var exceptionHelper = new ExceptionHelper();
            var attempts = 0;
            var failures = new List<Exception>();
            Exception thrown = null;
            using (var adminConnection = UnitOfWorkPartialCommitDatabaseTests.OpenConnection(provider, unpooledConnectionString))
            {
                // The table lasts as long as the connection that created it, so the admin connection stays open until it is dropped.
                await adminConnection.ExecuteAsync($"CREATE TABLE {tableName} (id int PRIMARY KEY, v int NOT NULL); INSERT INTO {tableName} (id, v) VALUES (1, 0), (2, 0);");
                var helperConnection = (SqlConnection)UnitOfWorkPartialCommitDatabaseTests.OpenConnection(provider, unpooledConnectionString);
                try
                {
                    await helperConnection.ExecuteAsync("SET DEADLOCK_PRIORITY HIGH;");
                    var helperSessionId = await helperConnection.ExecuteScalarAsync<int>("SELECT @@SPID;");

                    await policy.ExecuteAsync(async _ =>
                    {
                        attempts++;
                        var attempt = attempts;
                        using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
                        DbTransaction helperTransaction = null;
                        Task helperUpdate = null;
                        try
                        {
                            var connection = context.GetConnection();
                            var transaction = context.GetTransaction();
                            await connection.ExecuteAsync("SET DEADLOCK_PRIORITY LOW;", transaction: transaction);
                            await connection.ExecuteAsync($"UPDATE {tableName} SET v = v + 1 WHERE id = 1;", transaction: transaction);
                            if (attempt <= deadlockedAttempts)
                            {
                                helperTransaction = await helperConnection.BeginTransactionAsync();
                                await helperConnection.ExecuteAsync($"UPDATE {tableName} SET v = v + 1 WHERE id = 2;", transaction: helperTransaction);
                                helperUpdate = helperConnection.ExecuteAsync($"UPDATE {tableName} SET v = v + 1 WHERE id = 1;", transaction: helperTransaction);
                                await WaitUntilBlockedAsync(adminConnection, helperSessionId);
                            }
                            await connection.ExecuteAsync($"UPDATE {tableName} SET v = v + 1 WHERE id = 2;", transaction: transaction);
                            await unitOfWork.CommitAsync();
                        }
                        catch (Exception ex)
                        {
                            failures.Add(ex);
                            exceptionHelper.LogException(ex, NLogLogLevelName.Error, "The test's unit of work caught an exception");
                            await unitOfWork.RollBackAsync();
                            throw;
                        }
                        finally
                        {
                            if (helperUpdate != null)
                            {
                                await helperUpdate;
                            }
                            if (helperTransaction != null)
                            {
                                await helperTransaction.RollbackAsync();
                                await helperTransaction.DisposeAsync();
                            }
                        }
                    }, new Context());
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }
                finally
                {
                    await helperConnection.CloseAsync();
                    await helperConnection.DisposeAsync();
                    await adminConnection.ExecuteAsync($"DROP TABLE {tableName};");
                }
            }

            Assert.True(thrown == null, $"The execution failed after {attempts} attempts (marked as lost connection retries exhausted: {thrown != null && DatabaseResilienceHelper.IsFailureAfterLostConnectionRetriesExhausted(thrown)}): {thrown?.GetType().Name}: {thrown?.Message}");
            Assert.Equal(deadlockedAttempts + 1, attempts);
            Assert.Equal(deadlockedAttempts, failures.Count);
            foreach (var failure in failures)
            {
                Assert.True(failure is SqlException { Number: 1205 }, $"An attempt failed with something other than the deadlock: {failure.GetType().Name}: {failure.Message}");
            }
            await EndSessionsAsync(provider, connectionString, applicationName);
        }
    }
}
