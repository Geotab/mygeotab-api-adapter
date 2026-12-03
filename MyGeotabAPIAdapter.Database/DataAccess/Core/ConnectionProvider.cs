using Microsoft.Data.SqlClient;
using Npgsql;
using System;
using System.Data.Common;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Database.DataAccess
{
    /// <summary>
    /// A utility class that creates and provides <see cref="DbConnection"/> objects using the information supplied in a <see cref="ConnectionInfo"/> object. 
    /// </summary>
    public class ConnectionProvider
    {
        DbConnection connection;
        readonly string connectionString;
        readonly DbProviderFactory factory;
        NpgsqlConnection npgsqlConnection;
        SqlConnection sqlConnection;

        /// <summary>
        /// Creates a new <see cref="ConnectionProvider"/> instance.
        /// </summary>
        /// <param name="connectionInfo">The <see cref="ConnectionInfo"/> containing database connection information to be used for instantiating an internal <see cref="DbProviderFactory"/> that will be used for creating <see cref="DbConnection"/> instances.</param>
        public ConnectionProvider(ConnectionInfo connectionInfo)
        {
            try
            {
                connectionString = connectionInfo.ConnectionString;
                factory = DbProviderFactories.GetFactory(connectionInfo.ConnectionProviderType);
            }
            catch (System.Exception)
            {
                throw;
            }

        }

        /// <summary>
        /// The connection string for a new connection: for a PostgreSQL one (<paramref name="isPostgreSQL"/>), <paramref name="connectionString"/> with its command timeout raised, if it is shorter, to <see cref="DatabaseResilienceHelper.MaxTimeoutSeconds"/>; otherwise <paramref name="connectionString"/> unchanged. Npgsql applies a connection's command timeout to what has no timeout of its own - the start of a COPY, before its importer's timeout can be set, and each COMMIT and ROLLBACK - where the default of 30 seconds can be shorter than a database command is given (<see cref="DatabaseResilienceHelper.GetCommandTimeoutSeconds(int, bool)"/>), and a timeout there would end the attempt like a command's. A COMMIT on a connection that the network dropped without closing it can then wait that long; the connection string's Tcp Keepalive Time and Tcp Keepalive Interval detect such a connection sooner. Every command the adapter runs sets its own timeout. A connection string's own longer timeout, or 0 (no limit), is kept. Every connection gets the same value, so they all share one pool.
        /// </summary>
        /// <param name="connectionString">The connection string from the configuration.</param>
        /// <param name="isPostgreSQL">Whether the connection is a PostgreSQL one.</param>
        internal static string ConnectionStringWithCommandTimeout(string connectionString, bool isPostgreSQL)
        {
            if (isPostgreSQL == false)
            {
                return connectionString;
            }
            var connectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString);
            if (connectionStringBuilder.CommandTimeout == 0 || connectionStringBuilder.CommandTimeout >= DatabaseResilienceHelper.MaxTimeoutSeconds)
            {
                return connectionString;
            }
            connectionStringBuilder.CommandTimeout = DatabaseResilienceHelper.MaxTimeoutSeconds;
            return connectionStringBuilder.ConnectionString;
        }

        /// <summary>
        /// Creates, opens and returns a new <see cref="DbConnection"/>.
        /// </summary>
        /// <returns></returns>
        public async Task<DbConnection> GetOpenConnectionAsync()
        {
            connection = factory.CreateConnection();
            connection.ConnectionString = ConnectionStringWithCommandTimeout(this.connectionString, connection is NpgsqlConnection);
            try
            {
                await connection.OpenAsync();
            }
            catch(Exception e)
            {
                throw new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", e);
            }

            return connection;
        }

        /// <summary>
        /// Creates, opens and returns a new <see cref="NpgsqlConnection"/>. Intended for use with PostgreSQL bulk operations.
        /// </summary>
        /// <returns></returns>
        public async Task<NpgsqlConnection> GetOpenNpgsqlConnectionAsync()
        {
            npgsqlConnection = (NpgsqlConnection)factory.CreateConnection();
            npgsqlConnection.ConnectionString = ConnectionStringWithCommandTimeout(this.connectionString, true);
            try
            {
                await npgsqlConnection.OpenAsync();
            }
            catch (Exception e)
            {
                throw new DatabaseConnectionException("An exception occurred while attempting to get an open PostgreSQL database connection.", e);
            }

            return npgsqlConnection;
        }

        /// <summary>
        /// Creates, opens and returns a new <see cref="SqlConnection"/>. Intended for use with SQL Server bulk operations.
        /// </summary>
        /// <returns></returns>
        public async Task<SqlConnection> GetOpenSqlConnectionAsync()
        {
            sqlConnection = (SqlConnection)factory.CreateConnection();
            sqlConnection.ConnectionString = this.connectionString;
            try
            {
                await sqlConnection.OpenAsync();
            }
            catch (Exception e)
            {
                throw new DatabaseConnectionException("An exception occurred while attempting to get an open SQL Server database connection.", e);
            }

            return sqlConnection;
        }
    }
}
