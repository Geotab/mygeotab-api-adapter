#nullable enable
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The connections the adapter's gcap writes use, taken from a unit of work context.
    /// </summary>
    static class GcapConnections
    {
        /// <summary>
        /// Opens a standalone connection to the adapter database, outside any unit of work. The caller disposes it.
        /// </summary>
        public static async Task<DbConnection> OpenStandaloneAsync(IDatabaseUnitOfWorkContext context)
        {
            return context.ProviderType switch
            {
                DataAccessProviderType.PostgreSQL => await context.GetStandaloneNpgsqlConnectionAsync(),
                DataAccessProviderType.SQLServer => await context.GetStandaloneSqlConnectionAsync(),
                _ => throw new NotSupportedException($"The '{context.ProviderType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns the current unit of work's bulk connection and transaction: where the entity persisters write a batch's
        /// rows and the service tracker writes its tracking rows.
        /// </summary>
        public static (DbConnection Connection, DbTransaction Transaction) GetBulk(IDatabaseUnitOfWorkContext context)
        {
            return context.ProviderType switch
            {
                DataAccessProviderType.PostgreSQL => (context.GetNpgsqlConnection(), context.GetNpgsqlTransaction()),
                DataAccessProviderType.SQLServer => (context.GetSqlConnection(), context.GetSqlTransaction()),
                _ => throw new NotSupportedException($"The '{context.ProviderType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns the current unit of work's base connection and transaction: where the merge procedures run.
        /// </summary>
        public static (DbConnection Connection, DbTransaction Transaction) GetBase(IDatabaseUnitOfWorkContext context)
        {
            return (context.GetConnection(), context.GetTransaction());
        }
    }
}
