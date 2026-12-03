using Dapper;
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Data;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// Opens the publisher's connections to the adapter database, as its own login, and sets the session limits its reads
    /// keep to.
    /// </summary>
    public static class PublisherConnections
    {
        /// <summary>
        /// How long a statement waits for a lock before it fails, in seconds.
        /// </summary>
        public const int LockTimeoutSeconds = 30;

        /// <summary>
        /// Opens a connection of its own. The caller disposes it.
        /// </summary>
        public static async Task<DbConnection> OpenAsync(IDatabaseUnitOfWorkContext context)
        {
            return context.ProviderType switch
            {
                DataAccessProviderType.PostgreSQL => await context.GetStandaloneNpgsqlConnectionAsync(),
                DataAccessProviderType.SQLServer => await context.GetStandaloneSqlConnectionAsync(),
                _ => throw new NotSupportedException($"The '{context.ProviderType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Begins a READ COMMITTED transaction whose statements wait at most <see cref="LockTimeoutSeconds"/> for a lock.
        /// </summary>
        public static async Task<DbTransaction> BeginWithLockTimeoutAsync(DbConnection connection, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(GetLockTimeoutSql(providerType), null, transaction, cancellationToken: cancellationToken));
                return transaction;
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Returns the statement that sets the lock timeout: for the transaction on PostgreSQL, for the session on SQL Server,
        /// whose connection pool resets it when the connection is reused.
        /// </summary>
        internal static string GetLockTimeoutSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL => $"SET LOCAL lock_timeout = '{LockTimeoutSeconds}s';",
                DataAccessProviderType.SQLServer => $"SET LOCK_TIMEOUT {LockTimeoutSeconds * 1000};",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }
    }
}
