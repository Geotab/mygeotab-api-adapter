using Dapper;
using Microsoft.Data.SqlClient;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;
using Npgsql;
using Polly;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="StoredFeedRecordIdReader"/> runs its queries on the unit of work's bulk transaction without a command wrap.
    /// On SQL Server a command timeout can break the connection, and the service's rollback then fails and replaces the
    /// timeout. The reader records its timeout, as a command wrap does, so that the transaction policy still counts the attempt
    /// as a command timeout, and gives every command on the transaction 300 seconds more on its retry, rather than counting a
    /// lost connection and giving the same timeout again. Each case makes the reader's query time out for real, waiting for a
    /// lock that another connection holds on LogRecords2 under a lock timeout, inside a transaction that is then rolled back.
    /// Opt-in: the scratch adapter database that MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING or
    /// MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names; without one, a case is skipped.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class StoredFeedRecordIdReaderCommandTimeoutDatabaseTests
    {
        const int BaseTimeoutSeconds = 30;
        static readonly Logger TestLogger = LogManager.GetCurrentClassLogger();
        static readonly DateTime T = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        static DbConnection NewConnection(string provider, string connectionString) =>
            provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);

        [Theory(Timeout = 120000)]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task GetStoredIdsAsync_ATimeoutThatTheRollbackReplaces_IsCountedAsATimeout(string provider)
        {
            var connectionString = GcapDatabaseTestSupport.ConnectionStringOrSkip(provider);
            var isPostgreSql = provider == "PostgreSQL";

            // Another session holds LogRecords2 exclusively for the whole case.
            await using var holder = NewConnection(provider, connectionString);
            await holder.OpenAsync(TestContext.Current.CancellationToken);
            await using var holderTransaction = await holder.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await holder.ExecuteAsync(isPostgreSql
                ? @"LOCK TABLE public.""LogRecords2"" IN ACCESS EXCLUSIVE MODE;"
                : "SELECT TOP (0) id FROM dbo.LogRecords2 WITH (TABLOCKX, HOLDLOCK);", transaction: holderTransaction);

            // The unit of work's bulk connection and transaction, whose waits for a lock end after one second.
            await using var connection = NewConnection(provider, connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await connection.ExecuteAsync(isPostgreSql ? "SET LOCAL lock_timeout = '1s';" : "SET LOCK_TIMEOUT 1000;", transaction: transaction);
            var context = new Mock<IDatabaseUnitOfWorkContext>();
            context.SetupGet(c => c.ProviderType).Returns(GcapDatabaseTestSupport.ProviderType(provider));
            context.SetupGet(c => c.TimeoutSecondsForDatabaseTasks).Returns(BaseTimeoutSeconds);
            if (isPostgreSql)
            {
                context.Setup(c => c.GetNpgsqlConnection()).Returns((NpgsqlConnection)connection);
                context.Setup(c => c.GetNpgsqlTransaction()).Returns((NpgsqlTransaction)transaction);
            }
            else
            {
                context.Setup(c => c.GetSqlConnection()).Returns((SqlConnection)connection);
                context.Setup(c => c.GetSqlTransaction()).Returns((SqlTransaction)transaction);
            }
            var reader = new StoredFeedRecordIdReader();

            var policy = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(TestLogger);
            var attempts = 0;
            var timeoutInSecondAttempt = 0;
            await policy.ExecuteAsync(async _ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    try
                    {
                        await reader.GetStoredIdsAsync(context.Object, StoredFeedRecordTable.LogRecords2, new[] { (990200001L, T) }, TestContext.Current.CancellationToken);
                    }
                    catch (Exception exception)
                    {
                        Assert.True(DatabaseResilienceHelper.IsCommandTimeout(exception), $"The reader's query should have timed out: {exception}");
                        // As a service does when its rollback fails after the timeout broke the connection: the rollback's failure
                        // replaces the timeout, and the transaction policy takes it for a lost connection.
                        throw new InvalidOperationException("This SqlTransaction has completed; it is no longer usable.");
                    }
                    Assert.Fail("The reader's query should have timed out.");
                }
                timeoutInSecondAttempt = DatabaseResilienceHelper.GetCommandTimeoutSeconds(BaseTimeoutSeconds, true);
            }, new Context());

            Assert.Equal(2, attempts);
            Assert.Equal(BaseTimeoutSeconds + DatabaseResilienceHelper.TimeoutSecondsToAddOnEachCommandRetryAttempt, timeoutInSecondAttempt);
        }
    }
}
