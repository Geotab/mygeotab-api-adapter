using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the gcap database tests one at a time, because they share a database.
    /// </summary>
    [CollectionDefinition(nameof(GcapDatabaseTestCollection), DisableParallelization = true)]
    public class GcapDatabaseTestCollection
    {
    }

    /// <summary>
    /// Connections for the opt-in gcap database tests. They use the scratch databases that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING name,
    /// as <see cref="UnitOfWorkPartialCommitDatabaseTests"/> does, and need the gcap schema installed there by the Cloud
    /// Analytics Publisher's cumulative script. Without a connection string, or without gcap, a test is skipped. A test
    /// that needs a second install of the same engine asks for it with <c>secondInstall</c>: the database that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_SECOND_CONNECTIONSTRING or MYGEOTABAPIADAPTER_TEST_SQLSERVER_SECOND_CONNECTIONSTRING
    /// names. A scratch database serves one test run at a time. Several tests save whole tables, such as OServiceTracking2
    /// or the gcap tables, and put them back afterwards, so two runs against the same database undo each other. A test in
    /// one run can fail because the other run deleted rows it was using. Rows that one run put back after the other removed
    /// them stay behind, and later tests fail on them: the publisher refuses to start, and some tests refuse the database
    /// as one that the adapter has used.
    /// </summary>
    static class GcapDatabaseTestSupport
    {
        /// <summary>
        /// Returns the provider type that a test's provider name stands for.
        /// </summary>
        public static DataAccessProviderType ProviderType(string provider)
        {
            return provider == "PostgreSQL" ? DataAccessProviderType.PostgreSQL : DataAccessProviderType.SQLServer;
        }

        /// <summary>
        /// Opens a connection to the scratch database for <paramref name="provider"/>, or skips the test if there's no
        /// connection string or the database has no gcap schema.
        /// </summary>
        public static async Task<DbConnection> OpenGcapDatabaseOrSkipAsync(string provider, bool secondInstall = false)
        {
            var variable = ConnectionStringVariable(provider, secondInstall);
            var connectionString = ConnectionStringOrSkip(provider, secondInstall);

            DbConnection connection = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            var gcapTables = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'gcap' AND TABLE_NAME = 'BatchManifest';");
            if (gcapTables == 0)
            {
                await connection.DisposeAsync();
                Assert.Skip($"The database that {variable} names has no gcap schema. Install it with the Cloud Analytics Publisher's cumulative script to run this test.");
            }
            return connection;
        }

        /// <summary>
        /// Returns the scratch database's connection string for <paramref name="provider"/>, or skips the test if none was
        /// supplied.
        /// </summary>
        public static string ConnectionStringOrSkip(string provider, bool secondInstall = false)
        {
            var variable = ConnectionStringVariable(provider, secondInstall);
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch adapter database with the gcap schema to run this test.");
            }
            return connectionString;
        }

        /// <summary>
        /// Returns a unit of work context on the scratch database for <paramref name="provider"/>, or skips the test as
        /// <see cref="OpenGcapDatabaseOrSkipAsync"/> does. On PostgreSQL, <paramref name="postgreSqlRole"/> makes every
        /// connection the context opens run as that role (the login must be allowed to SET ROLE to it), so a test can
        /// check what that role's grants allow, <paramref name="postgreSqlTimeZone"/> sets every such connection's
        /// session time zone, and <paramref name="postgreSqlDateStyle"/> its date style, as a server or a role can;
        /// <paramref name="postgreSqlOptions"/> are further start-up options, set before the role is taken. On SQL
        /// Server, <paramref name="sqlServerUser"/> makes every standalone connection the context opens, the only kind
        /// the publisher opens, run as that database user (EXECUTE AS USER ... WITH NO REVERT, on a connection that
        /// isn't pooled and has MARS off), so a test can check what that user's grants allow; the login must be allowed
        /// to impersonate it.
        /// </summary>
        public static async Task<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>> CreateContextOrSkipAsync(string provider, string postgreSqlRole = null, string postgreSqlTimeZone = null, string postgreSqlDateStyle = null, bool secondInstall = false, string postgreSqlOptions = null, string sqlServerUser = null)
        {
            await using (await OpenGcapDatabaseOrSkipAsync(provider, secondInstall))
            {
            }
            var connectionString = ConnectionStringOrSkip(provider, secondInstall);
            var options = new List<string>();
            if (postgreSqlOptions != null && provider == "PostgreSQL")
            {
                options.Add(postgreSqlOptions);
            }
            if (postgreSqlRole != null)
            {
                options.Add($"-c role={postgreSqlRole}");
            }
            if (postgreSqlDateStyle != null && provider == "PostgreSQL")
            {
                options.Add($"-c DateStyle={postgreSqlDateStyle}");
            }
            if (options.Count > 0)
            {
                connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Options = string.Join(" ", options) }.ConnectionString;
            }
            if (postgreSqlTimeZone != null && provider == "PostgreSQL")
            {
                connectionString = WithPostgreSqlTimeZone(connectionString, postgreSqlTimeZone);
            }
            if (sqlServerUser != null && provider != "PostgreSQL")
            {
                // Not pooled, so an impersonation can't outlive its connection. Without MARS whatever the test's connection
                // string says: with it, SQL Server can refuse the EXECUTE AS as called while a simultaneous batch on the
                // same connection has called it. This applies to the impersonating test connection only.
                connectionString = new SqlConnectionStringBuilder(connectionString) { Pooling = false, MultipleActiveResultSets = false }.ConnectionString;
            }
            var connectionInfo = new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, 30);
            var context = new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(new AdapterDatabaseUnitOfWorkContext(new TestConnectionInfoContainer(connectionInfo)));
            return sqlServerUser != null && provider != "PostgreSQL" ? new SqlServerUserContext(context, sqlServerUser) : context;
        }

        /// <summary>
        /// A unit of work context whose standalone SQL Server connections run as a database user: each is opened as the
        /// wrapped context opens it, then impersonates the user for good. Everything else is the wrapped context's.
        /// </summary>
        sealed class SqlServerUserContext(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> inner, string user) : IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>
        {
            public Databases Database => inner.Database;

            public string Id => inner.Id;

            public int TimeoutSecondsForDatabaseTasks => inner.TimeoutSecondsForDatabaseTasks;

            public DataAccessProviderType ProviderType => inner.ProviderType;

            public UnitOfWork CreateUnitOfWork(Databases database) => inner.CreateUnitOfWork(database);

            public DbConnection GetConnection() => inner.GetConnection();

            public SqlConnection GetSqlConnection() => inner.GetSqlConnection();

            public NpgsqlConnection GetNpgsqlConnection() => inner.GetNpgsqlConnection();

            public Task<NpgsqlConnection> GetStandaloneNpgsqlConnectionAsync() => inner.GetStandaloneNpgsqlConnectionAsync();

            public async Task<SqlConnection> GetStandaloneSqlConnectionAsync()
            {
                var connection = await inner.GetStandaloneSqlConnectionAsync();
                try
                {
                    // A literal, not a parameter: SQL Server takes WITH NO REVERT only in an ad hoc batch.
                    await connection.ExecuteAsync($"EXECUTE AS USER = N'{user.Replace("'", "''")}' WITH NO REVERT;");
                }
                catch
                {
                    await connection.DisposeAsync();
                    throw;
                }
                return connection;
            }

            public NpgsqlTransaction GetNpgsqlTransaction() => inner.GetNpgsqlTransaction();

            public SqlTransaction GetSqlTransaction() => inner.GetSqlTransaction();

            public DbTransaction GetTransaction() => inner.GetTransaction();

            public string GetUnitOfWorkId() => inner.GetUnitOfWorkId();
        }

        /// <summary>
        /// Returns the adapter's connection information for the scratch database for <paramref name="provider"/>, from
        /// which its own unit of work contexts are built, or skips the test as <see cref="OpenGcapDatabaseOrSkipAsync"/>
        /// does. On PostgreSQL, <paramref name="postgreSqlOptions"/> are start-up options for every connection; the
        /// adapter's database tasks time out after <paramref name="timeoutSeconds"/>.
        /// </summary>
        public static async Task<IAdapterDatabaseConnectionInfoContainer> CreateConnectionInfoOrSkipAsync(string provider, bool secondInstall = false, string postgreSqlOptions = null, int timeoutSeconds = 30)
        {
            await using (await OpenGcapDatabaseOrSkipAsync(provider, secondInstall))
            {
            }
            var connectionString = ConnectionStringOrSkip(provider, secondInstall);
            if (postgreSqlOptions != null && provider == "PostgreSQL")
            {
                connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Options = postgreSqlOptions }.ConnectionString;
            }
            return new TestConnectionInfoContainer(new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, timeoutSeconds));
        }

        /// <summary>
        /// Returns the PostgreSQL <paramref name="connectionString"/> with its connections' session time zone set to
        /// <paramref name="timeZone"/>.
        /// </summary>
        public static string WithPostgreSqlTimeZone(string connectionString, string timeZone)
        {
            return new NpgsqlConnectionStringBuilder(connectionString) { Timezone = timeZone }.ConnectionString;
        }

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        static string ConnectionStringVariable(string provider, bool secondInstall = false)
        {
            var engine = provider == "PostgreSQL" ? "POSTGRESQL" : "SQLSERVER";
            return $"MYGEOTABAPIADAPTER_TEST_{engine}_{(secondInstall ? "SECOND_" : string.Empty)}CONNECTIONSTRING";
        }
    }
}
