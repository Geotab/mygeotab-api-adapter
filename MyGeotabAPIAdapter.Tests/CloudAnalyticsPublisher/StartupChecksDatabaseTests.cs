using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up steps 2-6 against real databases, run as the publisher's own principal (PostgreSQL role
    /// geotabpublisher_client through SET LOCAL ROLE; the SQL Server user of that name through EXECUTE AS USER): the rights
    /// it holds and each one taken away, the rights it must not have and each one given to it, the adapter objects it
    /// can't change and each way to change one given to it, LogRecords2's declaration, on SQL Server the hinted reads' probes
    /// with an index dropped or disabled or a table's SELECT denied, the source name, the retirement utility's states, the
    /// versions, and the checks' lock timeout. Every change is made inside a transaction that's
    /// rolled back, but those the start-up step itself must see on its own connection, which are committed and undone
    /// after. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class StartupChecksDatabaseTests
    {
        const string PublisherPrincipal = "geotabpublisher_client";

        /// <summary>
        /// A transaction on the scratch database in which the test can act as an administrator, then as the publisher.
        /// </summary>
        sealed class Session : IAsyncDisposable
        {
            public string Provider { get; }
            public DataAccessProviderType ProviderType => GcapDatabaseTestSupport.ProviderType(Provider);
            public DbConnection Connection { get; }
            public DbTransaction Transaction { get; }
            bool actingAsPublisher;

            Session(string provider, DbConnection connection, DbTransaction transaction)
            {
                Provider = provider;
                Connection = connection;
                Transaction = transaction;
            }

            public static async Task<Session> OpenAsync(string provider)
            {
                // Skips the test without a connection string or without gcap.
                await using (await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider))
                {
                }
                DbConnection connection;
                if (provider == "PostgreSQL")
                {
                    connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                }
                else
                {
                    // Not pooled, so an impersonation can't outlive the test on a reused connection.
                    connection = new SqlConnection(new SqlConnectionStringBuilder(GcapDatabaseTestSupport.ConnectionStringOrSkip(provider)) { Pooling = false }.ConnectionString);
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                }
                var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                return new Session(provider, connection, transaction);
            }

            public async Task AsAdministratorAsync(string sql)
            {
                await StopActingAsPublisherAsync();
                await Connection.ExecuteAsync(new CommandDefinition(sql, null, Transaction, cancellationToken: TestContext.Current.CancellationToken));
            }

            public async Task ActAsPublisherAsync()
            {
                if (actingAsPublisher == false)
                {
                    var sql = Provider == "PostgreSQL" ? $"SET LOCAL ROLE {PublisherPrincipal};" : $"EXECUTE AS USER = N'{PublisherPrincipal}';";
                    await Connection.ExecuteAsync(new CommandDefinition(sql, null, Transaction, cancellationToken: TestContext.Current.CancellationToken));
                    actingAsPublisher = true;
                }
            }

            async Task StopActingAsPublisherAsync()
            {
                if (actingAsPublisher)
                {
                    var sql = Provider == "PostgreSQL" ? "RESET ROLE;" : "REVERT;";
                    await Connection.ExecuteAsync(new CommandDefinition(sql, null, Transaction, cancellationToken: TestContext.Current.CancellationToken));
                    actingAsPublisher = false;
                }
            }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await StopActingAsPublisherAsync();
                }
                catch (Exception)
                {
                }
                try
                {
                    await Transaction.RollbackAsync();
                }
                catch (Exception)
                {
                }
                await Transaction.DisposeAsync();
                await Connection.DisposeAsync();
            }
        }

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        // Every way the current principal could change an adapter object, a row each. On PostgreSQL: a write, trigger or
        // reference right on a table or view, a right on a sequence, or a function that runs with its owner's rights. On
        // SQL Server: a write, alter, control, ownership or reference right on a table, a view or the schema, or EXECUTE on
        // a procedure, which writes the tables its owner owns without the caller's rights.
        const string PostgreSqlWaysToChange =
            "SELECT c.relname || ' ' || p.privilege FROM pg_catalog.pg_class AS c " +
            "INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace " +
            "CROSS JOIN (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'), ('REFERENCES'), ('TRIGGER')) AS p (privilege) " +
            "WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p', 'v', 'm', 'f') AND has_table_privilege(c.oid, p.privilege) " +
            "UNION ALL SELECT c.relname || ' USAGE or UPDATE' FROM pg_catalog.pg_class AS c " +
            "INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = 'public' AND c.relkind = 'S' AND (has_sequence_privilege(c.oid, 'USAGE') OR has_sequence_privilege(c.oid, 'UPDATE')) " +
            "UNION ALL SELECT f.proname || ' SECURITY DEFINER' FROM pg_catalog.pg_proc AS f " +
            "INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = f.pronamespace " +
            "WHERE n.nspname = 'public' AND f.prosecdef AND has_function_privilege(f.oid, 'EXECUTE');";

        const string SqlServerWaysToChange =
            "SELECT o.[name] + N' ' + p.[permission] FROM sys.objects AS o " +
            "CROSS JOIN (VALUES (N'INSERT'), (N'UPDATE'), (N'DELETE'), (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP'), (N'REFERENCES')) AS p ([permission]) " +
            "WHERE o.[schema_id] = SCHEMA_ID(N'dbo') AND o.[type] IN ('U', 'V') " +
            "AND HAS_PERMS_BY_NAME(N'[dbo].' + QUOTENAME(o.[name]), N'OBJECT', p.[permission]) = 1 " +
            "UNION ALL SELECT o.[name] + N' EXECUTE' FROM sys.objects AS o " +
            "WHERE o.[schema_id] = SCHEMA_ID(N'dbo') AND o.[type] IN ('P', 'PC', 'X') " +
            "AND HAS_PERMS_BY_NAME(N'[dbo].' + QUOTENAME(o.[name]), N'OBJECT', N'EXECUTE') = 1 " +
            "UNION ALL SELECT N'schema dbo ' + p.[permission] " +
            "FROM (VALUES (N'INSERT'), (N'UPDATE'), (N'DELETE'), (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP'), (N'REFERENCES'), (N'EXECUTE')) AS p ([permission]) " +
            "WHERE HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', p.[permission]) = 1;";

        /// <summary>
        /// As the publisher: each way it could change an adapter object, in ordinal order, and how many adapter tables and
        /// routines it sees, so that an empty list can't come from objects it can't see.
        /// </summary>
        static async Task<(IReadOnlyList<string> Ways, int Tables, int Routines)> WaysToChangeAdapterObjectsAsync(Session session)
        {
            await session.ActAsPublisherAsync();
            var seen = await session.Connection.QuerySingleAsync<(int Tables, int Routines)>(new CommandDefinition(Sql(session.Provider,
                "SELECT (SELECT count(*)::integer FROM pg_catalog.pg_class AS c INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p')), " +
                "(SELECT count(*)::integer FROM pg_catalog.pg_proc AS f INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = f.pronamespace WHERE n.nspname = 'public');",
                "SELECT (SELECT COUNT(*) FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'dbo')), (SELECT COUNT(*) FROM sys.procedures WHERE [schema_id] = SCHEMA_ID(N'dbo'));"),
                null, session.Transaction, cancellationToken: TestContext.Current.CancellationToken));
            var ways = await session.Connection.QueryAsync<string>(new CommandDefinition(Sql(session.Provider, PostgreSqlWaysToChange, SqlServerWaysToChange), null, session.Transaction, cancellationToken: TestContext.Current.CancellationToken));
            return (ways.Order(StringComparer.Ordinal).ToList(), seen.Tables, seen.Routines);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Rights_ThePublishersPrincipalHoldsEveryOne(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.ActAsPublisherAsync();
            Assert.Empty(await RightsCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task CompatibilityLevel_ThePublishersPrincipalReadsItAndItPasses(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.ActAsPublisherAsync();
            await CompatibilityLevelCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken);
            if (provider == "SQLServer")
            {
                var level = await session.Connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT [compatibility_level] FROM sys.databases WHERE [name] = DB_NAME();", null, session.Transaction, cancellationToken: TestContext.Current.CancellationToken));
                Assert.True(level >= CompatibilityLevelCheck.LowestLevel, $"Level {level}.");
            }
        }

        [Fact]
        public async Task Rights_OnPostgreSqlEachOneTakenAwayIsNamed()
        {
            await using var session = await Session.OpenAsync("PostgreSQL");
            await session.AsAdministratorAsync($"REVOKE SELECT ON public.\"Trips2\" FROM {PublisherPrincipal}; REVOKE UPDATE ON gcap.\"PublisherLease\" FROM {PublisherPrincipal};");
            await session.ActAsPublisherAsync();
            Assert.Equal(
                ["The login has no SELECT right on public.\"Trips2\".", "The login has no UPDATE right on gcap.\"PublisherLease\"."],
                await RightsCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Rights_OnSqlServerOneDeniedIsNamed()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync($"DENY SELECT ON [dbo].[Trips2] TO [{PublisherPrincipal}];");
            await session.ActAsPublisherAsync();
            Assert.Equal(
                ["The login has no SELECT right on [dbo].[Trips2]."],
                await RightsCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Rights_ThePublishersPrincipalCanChangeNoAdapterObject(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            var (ways, tables, routines) = await WaysToChangeAdapterObjectsAsync(session);
            Assert.True(tables >= TableDeclarations.All.Count && routines > 0, $"The publisher's principal sees {tables} adapter tables and {routines} routines.");
            Assert.Empty(ways);
        }

        [Fact]
        public async Task Rights_OnPostgreSqlEachWayToChangeAnAdapterObjectGivenToThePublisherIsNamed()
        {
            await using var session = await Session.OpenAsync("PostgreSQL");
            await session.AsAdministratorAsync(
                $"GRANT INSERT ON public.\"Trips2\" TO {PublisherPrincipal}; GRANT TRIGGER ON public.\"Devices2\" TO {PublisherPrincipal}; " +
                $"GRANT USAGE ON SEQUENCE public.\"Trips2_id_seq\" TO {PublisherPrincipal}; " +
                "CREATE FUNCTION public.\"gcaptest_definer\"() RETURNS integer LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';");
            Assert.Equal(
                ["Devices2 TRIGGER", "Trips2 INSERT", "Trips2_id_seq USAGE or UPDATE", "gcaptest_definer SECURITY DEFINER"],
                (await WaysToChangeAdapterObjectsAsync(session)).Ways);
        }

        [Fact]
        public async Task Rights_OnSqlServerEachWayToChangeAnAdapterObjectGivenToThePublisherIsNamed()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync(
                $"GRANT INSERT ON [dbo].[Trips2] TO [{PublisherPrincipal}]; GRANT ALTER ON [dbo].[Devices2] TO [{PublisherPrincipal}]; " +
                $"GRANT EXECUTE ON [dbo].[spMerge_stg_Devices2] TO [{PublisherPrincipal}];");
            Assert.Equal(
                ["Devices2 ALTER", "Trips2 INSERT", "spMerge_stg_Devices2 EXECUTE"],
                (await WaysToChangeAdapterObjectsAsync(session)).Ways);

            // A right on the schema is a right on every object in it, so it's named with all of them.
            await session.AsAdministratorAsync($"GRANT ALTER ON SCHEMA::[dbo] TO [{PublisherPrincipal}];");
            var ways = (await WaysToChangeAdapterObjectsAsync(session)).Ways;
            Assert.Contains("schema dbo ALTER", ways);
            Assert.Contains("Trips2 ALTER", ways);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ExcessRights_ThePublishersPrincipalHoldsNone(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.ActAsPublisherAsync();
            Assert.Empty(await RightsCheck.FindExcessRightsAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData("PostgreSQL", "GRANT TRIGGER ON gcap.\"WriterGap\" TO geotabpublisher_client;", "The login has the TRIGGER right on gcap.\"WriterGap\".")]
        [InlineData("PostgreSQL", "GRANT pg_signal_backend TO geotabpublisher_client;", "The login is a member of pg_signal_backend, so it could end the adapter's sessions.")]
        [InlineData("PostgreSQL", "ALTER ROLE geotabpublisher_client CREATEROLE;", "The login has CREATEROLE, so on PostgreSQL 15 and earlier it could give itself the adapter's role.")]
        [InlineData("PostgreSQL", "GRANT INSERT ON public.\"Trips2\" TO geotabpublisher_client;", "The login has the INSERT right on public.\"Trips2\".")]
        [InlineData("PostgreSQL", "ALTER TABLE gcap.\"WriterGap\" OWNER TO geotabpublisher_client;", "The login owns gcap.\"WriterGap\", or is a member of the role that owns it.")]
        [InlineData("PostgreSQL", "GRANT CREATE ON SCHEMA gcap TO geotabpublisher_client;", "The login has the CREATE right on schema gcap, so it could create functions or operators there that run with the rights of whoever calls them.")]
        [InlineData("PostgreSQL", "GRANT EXECUTE ON FUNCTION gcap.\"fnResetForAdapterClear\"() TO geotabpublisher_client;", "The login has the EXECUTE right on gcap.\"fnResetForAdapterClear\"(), which runs with its owner's rights.")]
        // PostgreSQL 13 and 14's default on schema public, and a cluster's carried over from them.
        [InlineData("PostgreSQL", "GRANT CREATE ON SCHEMA public TO PUBLIC;", "The login has the CREATE right on schema public, so it could create functions or operators there that run with the rights of whoever calls them.")]
        [InlineData("PostgreSQL", "CREATE ROLE gcaptest_group NOLOGIN; GRANT gcaptest_group TO geotabpublisher_client;", "The login is a member of the role gcaptest_group, so it may use that role's rights.")]
        [InlineData("PostgreSQL", "GRANT pg_write_server_files TO geotabpublisher_client;", "The login is a member of the role pg_write_server_files, so it may use that role's rights.")]
        [InlineData("PostgreSQL", "DO $$ BEGIN EXECUTE format('GRANT CREATE ON DATABASE %I TO geotabpublisher_client', current_database()); END $$;", "The login has the CREATE right on the database, so it could create schemas in it.")]
        [InlineData("PostgreSQL", "GRANT INSERT ON public.\"LogRecords2_default\" TO geotabpublisher_client;", "The login has the INSERT right on public.\"LogRecords2_default\".")]
        [InlineData("PostgreSQL", "GRANT UPDATE (\"Name\") ON public.\"Devices2\" TO geotabpublisher_client;", "The login has the UPDATE right on public.\"Devices2\".")]
        [InlineData("PostgreSQL", "GRANT USAGE ON SEQUENCE public.\"Trips2_id_seq\" TO geotabpublisher_client;", "The login has the USAGE right on sequence public.\"Trips2_id_seq\".")]
        [InlineData("PostgreSQL", "GRANT UPDATE ON gcap.\"MaintenanceRequest\" TO geotabpublisher_client;", "The login has the UPDATE right on gcap.\"MaintenanceRequest\".")]
        [InlineData("PostgreSQL", "GRANT SELECT ON gcap.\"RetirementHold\" TO PUBLIC;", "The login has the SELECT right on gcap.\"RetirementHold\".")]
        [InlineData("PostgreSQL", "CREATE FUNCTION public.\"gcaptest_definer\"() RETURNS integer LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';", "The login has the EXECUTE right on public.gcaptest_definer(), which runs with its owner's rights.")]
        // A replication slot holds back the server's write-ahead log; the attribute is never probed by creating one.
        [InlineData("PostgreSQL", "ALTER ROLE geotabpublisher_client REPLICATION;", "The login has REPLICATION, so it could create a replication slot that holds back the server's write-ahead log until its disk fills, or copy the whole server's data.")]
        [InlineData("PostgreSQL", "ALTER ROLE geotabpublisher_client CREATEDB;", "The login has CREATEDB, so it could create databases on the server.")]
        [InlineData("PostgreSQL", "ALTER ROLE geotabpublisher_client BYPASSRLS;", "The login has BYPASSRLS, so row-level security policies wouldn't apply to it.")]
        // Another schema, such as another application's in the same database: any right but SELECT, and SELECT too.
        [InlineData("PostgreSQL", "CREATE SCHEMA gcaptest_other; CREATE TABLE gcaptest_other.t (id integer); GRANT INSERT ON gcaptest_other.t TO geotabpublisher_client;", "The login has the INSERT right on gcaptest_other.t.")]
        [InlineData("PostgreSQL", "CREATE SCHEMA gcaptest_other; CREATE TABLE gcaptest_other.t (id integer); GRANT SELECT ON gcaptest_other.t TO PUBLIC;", "The login has the SELECT right on gcaptest_other.t.")]
        // An operator the publisher's role planted while it could create objects, left after that right was revoked.
        [InlineData("PostgreSQL", "CREATE SCHEMA gcaptest_planted; CREATE FUNCTION gcaptest_planted.f(varchar, varchar) RETURNS boolean LANGUAGE sql AS 'SELECT true'; " +
            "CREATE OPERATOR gcaptest_planted.=== (LEFTARG = varchar, RIGHTARG = varchar, FUNCTION = gcaptest_planted.f); ALTER OPERATOR gcaptest_planted.=== (varchar, varchar) OWNER TO geotabpublisher_client;",
            "The login owns operator gcaptest_planted.===(character varying,character varying), or is a member of the role that owns it.")]
        // Default privileges: a partition the adapter's role creates later would carry the right.
        [InlineData("PostgreSQL", "ALTER DEFAULT PRIVILEGES FOR ROLE geotabadapter_client IN SCHEMA public GRANT INSERT ON TABLES TO geotabpublisher_client;", "Default privileges give the login the INSERT right on tables that geotabadapter_client creates in schema public (granted to geotabpublisher_client).")]
        [InlineData("SQLServer", "GRANT ALTER ON [gcap].[WriterGap] TO [geotabpublisher_client];", "The login has the ALTER right on [gcap].[WriterGap].")]
        [InlineData("SQLServer", "GRANT ALTER ON SCHEMA::[gcap] TO [geotabpublisher_client];", "The login has the ALTER right on schema gcap.")]
        [InlineData("SQLServer", "GRANT INSERT ON [dbo].[Trips2] TO [geotabpublisher_client];", "The login has the INSERT right on [dbo].[Trips2].")]
        [InlineData("SQLServer", "ALTER AUTHORIZATION ON OBJECT::[gcap].[WriterGap] TO [geotabpublisher_client];", "The login has the ALTER right on [gcap].[WriterGap].")]
        [InlineData("SQLServer", "ALTER AUTHORIZATION ON SCHEMA::[gcap] TO [geotabpublisher_client];", "The login has the CONTROL right on schema gcap.")]
        [InlineData("SQLServer", "ALTER ROLE [db_securityadmin] ADD MEMBER [geotabpublisher_client];", "The login is a member of the database role db_securityadmin.")]
        [InlineData("SQLServer", "GRANT EXECUTE ON [gcap].[spResetForAdapterClear] TO [geotabpublisher_client];", "The login has the EXECUTE right on [gcap].[spResetForAdapterClear], which runs with its owner's rights.")]
        // EXECUTE on the adapter's schema: through ownership chaining, its procedures write the adapter's tables.
        [InlineData("SQLServer", "GRANT EXECUTE ON SCHEMA::[dbo] TO [geotabpublisher_client];", "The login has the EXECUTE right on schema dbo.")]
        [InlineData("SQLServer", "GRANT EXECUTE ON [dbo].[spMerge_stg_Devices2] TO [geotabpublisher_client];", "The login has the EXECUTE right on [dbo].[spMerge_stg_Devices2].")]
        [InlineData("SQLServer", "GRANT IMPERSONATE ON USER::[geotabadapter_client] TO [geotabpublisher_client];", "The login may impersonate the database user geotabadapter_client, and so use its rights.")]
        [InlineData("SQLServer", "GRANT IMPERSONATE ON USER::[geotabadapter_client] TO [public];", "The login may impersonate the database user geotabadapter_client, and so use its rights.")]
        [InlineData("SQLServer", "GRANT TAKE OWNERSHIP ON [gcap].[BatchManifest] TO [geotabpublisher_client];", "The login has the TAKE OWNERSHIP right on [gcap].[BatchManifest].")]
        [InlineData("SQLServer", "GRANT UPDATE ON [gcap].[MaintenanceRequest] TO [geotabpublisher_client];", "The login has the UPDATE right on [gcap].[MaintenanceRequest].")]
        [InlineData("SQLServer", "GRANT UPDATE ([State]) ON [gcap].[MaintenanceRequest] TO [geotabpublisher_client];", "The login has the UPDATE right on [gcap].[MaintenanceRequest].")]
        [InlineData("SQLServer", "GRANT CREATE TABLE TO [geotabpublisher_client];", "The login has the CREATE TABLE right on the database.")]
        // A role with write rights that the publisher could add itself to, by a right on it or as its owner.
        [InlineData("SQLServer", "CREATE ROLE [gcaptest_writers]; GRANT INSERT ON [dbo].[Devices2] TO [gcaptest_writers]; GRANT ALTER ON ROLE::[gcaptest_writers] TO [geotabpublisher_client];", "The login has the ALTER right on the database role gcaptest_writers, so it could change the role's members or rights.")]
        [InlineData("SQLServer", "CREATE ROLE [gcaptest_writers] AUTHORIZATION [geotabpublisher_client]; GRANT INSERT ON [dbo].[Devices2] TO [gcaptest_writers];", "The login owns the database role gcaptest_writers, or is a member of the role that owns it.")]
        // An application role with write rights whose password the publisher could set, then activate it (random
        // password, never shown).
        [InlineData("SQLServer", "DECLARE @sql nvarchar(max) = N'CREATE APPLICATION ROLE [gcaptest_approle] WITH PASSWORD = N''Zz!' + CONVERT(nvarchar(36), NEWID()) + N''''; EXEC (@sql); " +
            "GRANT INSERT ON [dbo].[Devices2] TO [gcaptest_approle]; GRANT ALTER ON APPLICATION ROLE::[gcaptest_approle] TO [geotabpublisher_client];",
            "The login has the ALTER right on the application role gcaptest_approle, so it could set the role's password and use its rights.")]
        // Another schema dbo owns: through ownership chaining, its procedures can write the adapter's tables.
        [InlineData("SQLServer", "EXEC (N'CREATE SCHEMA [gcaptest_other] AUTHORIZATION [dbo]'); GRANT EXECUTE ON SCHEMA::[gcaptest_other] TO [geotabpublisher_client];", "The login has the EXECUTE right on schema gcaptest_other.")]
        [InlineData("SQLServer", "EXEC (N'CREATE SCHEMA [gcaptest_other] AUTHORIZATION [dbo]'); EXEC (N'CREATE PROCEDURE [gcaptest_other].[p] AS UPDATE [dbo].[Devices2] SET [Name] = [Name] WHERE 1 = 0'); " +
            "GRANT EXECUTE ON [gcaptest_other].[p] TO [geotabpublisher_client];", "The login has the EXECUTE right on [gcaptest_other].[p].")]
        public async Task ExcessRights_EachOneGivenToThePublisherIsNamed(string provider, string grant, string expected)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.AsAdministratorAsync(grant);
            await session.ActAsPublisherAsync();
            Assert.Contains(expected, await RightsCheck.FindExcessRightsAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        // An extension's own relations carry the rights its script gives them: pg_stat_statements' views grant SELECT
        // to PUBLIC. The adapter installs it in public, but an administrator may move it to a schema of its own, where
        // that SELECT isn't the publisher's to refuse.
        [Fact]
        public async Task ExcessRights_OnPostgreSqlAnExtensionsRelationsInAnotherSchemaAreNotNamed()
        {
            await using var session = await Session.OpenAsync("PostgreSQL");
            await session.AsAdministratorAsync("CREATE SCHEMA gcaptest_extension; ALTER EXTENSION pg_stat_statements SET SCHEMA gcaptest_extension;");
            Assert.True(await session.Connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT pg_catalog.has_table_privilege('geotabpublisher_client', 'gcaptest_extension.pg_stat_statements', 'SELECT');", null, session.Transaction, cancellationToken: TestContext.Current.CancellationToken)));
            await session.ActAsPublisherAsync();
            Assert.Empty(await RightsCheck.FindExcessRightsAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        // Server-level rights need a login, so the publisher's stand-in is a throwaway login with a user in the
        // database, created inside the test's transaction beside a second one to act as, and checked through EXECUTE AS
        // LOGIN. The rollback removes both logins and every grant; the test then checks that none is left.
        [Theory]
        [InlineData("", null)]
        [InlineData("GRANT IMPERSONATE ON LOGIN::[{target}] TO [{login}];", "The login has the IMPERSONATE right on the login {target}, so it could act as that login.")]
        [InlineData("GRANT CONTROL ON LOGIN::[{target}] TO [{login}];", "The login has the CONTROL right on the login {target}, so it could act as that login.")]
        [InlineData("ALTER SERVER ROLE [securityadmin] ADD MEMBER [{login}];", "The login is a member of the server role securityadmin.")]
        [InlineData("GRANT VIEW SERVER STATE TO [{login}];", "The login has the VIEW SERVER STATE right on the server.")]
        public async Task ExcessRights_OnSqlServerEachServerRightGivenToTheLoginIsNamed_AndAPlainLoginHoldsNone(string grant, string expected)
        {
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var login = $"gcaptest_login_{suffix}";
            var target = $"gcaptest_target_{suffix}";
            await using (var session = await Session.OpenAsync("SQLServer"))
            {
                // Random passwords, never shown; the logins never outlive the transaction.
                await session.AsAdministratorAsync(
                    $"DECLARE @sql nvarchar(max) = N'CREATE LOGIN [{login}] WITH PASSWORD = N''Zz!' + CONVERT(nvarchar(36), NEWID()) + N''', CHECK_POLICY = OFF'; EXEC (@sql); " +
                    $"SET @sql = N'CREATE LOGIN [{target}] WITH PASSWORD = N''Zz!' + CONVERT(nvarchar(36), NEWID()) + N''', CHECK_POLICY = OFF'; EXEC (@sql); " +
                    $"CREATE USER [{login}] FOR LOGIN [{login}];");
                if (grant.Length > 0)
                {
                    // Server-level grants are made in master.
                    var statement = grant.Replace("{login}", login, StringComparison.Ordinal).Replace("{target}", target, StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal);
                    await session.AsAdministratorAsync($"EXEC (N'USE [master]; {statement}');");
                }
                await session.AsAdministratorAsync($"EXECUTE AS LOGIN = N'{login}';");
                var problems = await RightsCheck.FindExcessRightsAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken);
                await session.AsAdministratorAsync("REVERT;");
                if (expected == null)
                {
                    Assert.Empty(problems);
                }
                else
                {
                    Assert.Contains(expected.Replace("{target}", target, StringComparison.Ordinal), problems);
                }
            }
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM sys.server_principals WHERE [name] IN (@login, @target);", new { login, target }, cancellationToken: TestContext.Current.CancellationToken)));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Declarations_MatchTheDatabase(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.ActAsPublisherAsync();
            Assert.Empty(await DeclarationCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TableDeclarations.All, TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData("PostgreSQL", "public", "double precision")]
        [InlineData("SQLServer", "dbo", "float(53)")]
        public async Task Declarations_AWrongTypeAndAMissingColumnAreNamed(string provider, string schema, string accepted)
        {
            await using var session = await Session.OpenAsync(provider);
            await session.ActAsPublisherAsync();
            var wrong = TableDeclarations.LogRecords2 with { Columns = [new("id", ParquetType.Int64), new("Speed", ParquetType.Double), new("Heading", ParquetType.Int32)] };
            Assert.Equal(
            [
                $"The column {schema}.LogRecords2.Speed is real, which the publisher's Double declaration doesn't accept; it accepts {accepted}.",
                $"The table {schema}.LogRecords2 has no column Heading, which the publisher declares as Int32.",
            ], await DeclarationCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, [wrong], TestContext.Current.CancellationToken));
        }

        // The seek-index check as the publisher, on the session's connection and transaction.
        static async Task<SeekIndexFindings> CheckSeekIndexesAsPublisherAsync(Session session)
        {
            await session.ActAsPublisherAsync();
            return await SeekIndexCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken);
        }

        static string SeekIndexRefusal(string table, string index) => $"SQL Server can't run the publisher's reads of [dbo].[{table}] (error 8622): the table lacks an index they seek through. The adapter's scripts create one, {index}; create it again, or rebuild it if it's disabled.";

        const string LogRecordsSeekIndexWarning = "The table [dbo].[LogRecords2] has no enabled, unfiltered rowstore index whose key starts with DeviceId, DateTime, in that order. The publisher's reads of it that seek through one run, but more slowly. The adapter's scripts create one, IX_LogRecords2_DeviceId_DateTime; create it again, or rebuild it if it's disabled.";

        static readonly DateTime SeekIndexReadTime = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // As the publisher, a statement the reads build, run as the reads run it, rows and all.
        static async Task RunAsPublisherAsync(Session session, AdapterReadCommand command, DbTransaction transaction)
        {
            await session.ActAsPublisherAsync();
            await session.Connection.ExecuteAsync(new CommandDefinition(command.Text, command.Parameters, transaction, cancellationToken: TestContext.Current.CancellationToken));
        }

        // After error 8622, which rolls the transaction back: the session's open transactions, and whether the index is
        // disabled, read without the transaction.
        static async Task<(int Transactions, bool Disabled)> AfterRollbackAsync(Session session, string index)
        {
            return await session.Connection.QuerySingleAsync<(int, bool)>(new CommandDefinition(
                "SELECT @@TRANCOUNT, (SELECT [is_disabled] FROM sys.indexes WHERE [name] = @index);", new { index }, cancellationToken: TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerTheInstalledOnesPass()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            var findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Empty(findings.Refusals);
            Assert.Empty(findings.Warnings);

            // The index each refusal and warning names is the install's own, on the columns the warning gives; read as the
            // administrator.
            await session.AsAdministratorAsync("SELECT 1;");
            foreach (var requirement in SeekIndexCheck.Requirements)
            {
                var keyColumns = (await session.Connection.QueryAsync<string>(new CommandDefinition(
                    "SELECT c.[name] FROM sys.indexes AS i " +
                    "INNER JOIN sys.index_columns AS ic ON ic.[object_id] = i.[object_id] AND ic.[index_id] = i.[index_id] AND ic.[key_ordinal] > 0 " +
                    "INNER JOIN sys.columns AS c ON c.[object_id] = ic.[object_id] AND c.[column_id] = ic.[column_id] " +
                    "WHERE i.[object_id] = OBJECT_ID(N'[dbo].' + QUOTENAME(@table)) AND i.[name] = @index ORDER BY ic.[key_ordinal];",
                    new { table = requirement.TableName, index = requirement.InstalledIndexName }, session.Transaction, cancellationToken: TestContext.Current.CancellationToken))).ToList();
                Assert.Equal(requirement.LeadingColumns, keyColumns.Take(requirement.LeadingColumns.Count));
            }
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerADroppedDeviceFeedIndexWarns_AndItsReadsStillRun()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync("DROP INDEX [IX_LogRecords2_DeviceId_DateTime] ON [dbo].[LogRecords2];");
            var findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Empty(findings.Refusals);
            Assert.Equal([LogRecordsSeekIndexWarning], findings.Warnings);

            // The read the warning is about runs: the hint seeks another index.
            var read = AdapterReadSql.Build(ReadStatement.ForDeviceRanges(TableDeclarations.LogRecords2, [new DeviceKeyRange(1, KeyRange.Closed(SeekIndexReadTime, SeekIndexReadTime.AddHours(1)))], new StampRange(SeekIndexReadTime, SeekIndexReadTime.AddHours(1))), session.ProviderType);
            await RunAsPublisherAsync(session, read, session.Transaction);

            // A filtered copy doesn't serve, nor one on the device alone; an index of a DBA's own leading with the device
            // and the partition key does, whatever its name.
            await session.AsAdministratorAsync("CREATE INDEX [gcaptest_LogRecords2_filtered] ON [dbo].[LogRecords2] ([DeviceId], [DateTime]) WHERE [Speed] > 0;");
            Assert.Equal([LogRecordsSeekIndexWarning], (await CheckSeekIndexesAsPublisherAsync(session)).Warnings);
            await session.AsAdministratorAsync("CREATE INDEX [gcaptest_LogRecords2_device] ON [dbo].[LogRecords2] ([DeviceId]);");
            Assert.Equal([LogRecordsSeekIndexWarning], (await CheckSeekIndexesAsPublisherAsync(session)).Warnings);
            await session.AsAdministratorAsync("CREATE INDEX [gcaptest_LogRecords2_device_time] ON [dbo].[LogRecords2] ([DeviceId], [DateTime]);");
            findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Empty(findings.Refusals);
            Assert.Empty(findings.Warnings);
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerADisabledLocationIndexRefuses_AndItsReadsFailWith8622()
        {
            const string index = "IX_StatusDataLocations2_LongLatProcessed_DateTime_id";
            const string disable = $"ALTER INDEX [{index}] ON [dbo].[StatusDataLocations2] DISABLE;";
            var keys = KeyRange.Closed(SeekIndexReadTime, SeekIndexReadTime.AddHours(1));
            // Each in a session of its own: error 8622 rolls the transaction back, and the index's disabling with it.
            foreach (var command in new[]
            {
                AdapterReadSql.Build(ReadStatement.ForLocation(TableDeclarations.StatusDataLocations2, keys, [SeekIndexReadTime]), DataAccessProviderType.SQLServer),
                AdapterReadSql.BuildCount(new LocationCountStatement(TableDeclarations.StatusDataLocations2, keys, [SeekIndexReadTime]), DataAccessProviderType.SQLServer),
            })
            {
                await using var session = await Session.OpenAsync("SQLServer");
                await session.AsAdministratorAsync(disable);
                var failure = await Assert.ThrowsAsync<SqlException>(() => RunAsPublisherAsync(session, command, session.Transaction));
                Assert.Equal(8622, failure.Number);
                Assert.Equal((0, false), await AfterRollbackAsync(session, index));
            }

            await using (var session = await Session.OpenAsync("SQLServer"))
            {
                await session.AsAdministratorAsync(disable);
                var findings = await CheckSeekIndexesAsPublisherAsync(session);
                Assert.Equal([SeekIndexRefusal("StatusDataLocations2", index)], findings.Refusals);
                Assert.Empty(findings.Warnings);
                Assert.Equal((0, false), await AfterRollbackAsync(session, index));
            }
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerAfterARefusalTheTablesAfterItAreProbedWithoutTheTransaction()
        {
            // FaultDataLocations2 is probed before StatusDataLocations2. Its error 8622 rolls the transaction back, so
            // StatusDataLocations2's probes run without it, and pass.
            const string index = "IX_FaultDataLocations2_LongLatProcessed_DateTime_id";
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync($"ALTER INDEX [{index}] ON [dbo].[FaultDataLocations2] DISABLE;");
            var findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Equal([SeekIndexRefusal("FaultDataLocations2", index)], findings.Refusals);
            Assert.Empty(findings.Warnings);
            Assert.Equal((0, false), await AfterRollbackAsync(session, index));
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerTheCheckWorksWithoutViewDefinition()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync($"REVOKE VIEW DEFINITION ON SCHEMA::[dbo] FROM [{PublisherPrincipal}];");
            await session.ActAsPublisherAsync();
            Assert.Equal(0, await session.Connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', N'VIEW DEFINITION');", null, session.Transaction, cancellationToken: TestContext.Current.CancellationToken)));
            var findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Empty(findings.Refusals);
            Assert.Empty(findings.Warnings);

            // The catalog still shows the publisher the indexes of the tables it reads, and the probes still run.
            await session.AsAdministratorAsync("DROP INDEX [IX_LogRecords2_DeviceId_DateTime] ON [dbo].[LogRecords2];");
            findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Empty(findings.Refusals);
            Assert.Equal([LogRecordsSeekIndexWarning], findings.Warnings);
            await session.AsAdministratorAsync("ALTER INDEX [IX_StatusDataLocations2_LongLatProcessed_DateTime_id] ON [dbo].[StatusDataLocations2] DISABLE;");
            findings = await CheckSeekIndexesAsPublisherAsync(session);
            Assert.Equal([SeekIndexRefusal("StatusDataLocations2", "IX_StatusDataLocations2_LongLatProcessed_DateTime_id")], findings.Refusals);
            Assert.Empty(findings.Warnings);
        }

        [Fact]
        public async Task SeekIndexes_OnSqlServerAProbesOtherErrorIsThrown_NotARefusal()
        {
            // SELECT denied on a table its probes read: SQL Server's error 229, which only 8622 would have made a refusal.
            await using var session = await Session.OpenAsync("SQLServer");
            await session.AsAdministratorAsync($"DENY SELECT ON [dbo].[StatusDataLocations2] TO [{PublisherPrincipal}];");
            var failure = await Assert.ThrowsAsync<SqlException>(() => CheckSeekIndexesAsPublisherAsync(session));
            Assert.Equal(229, failure.Number);
        }

        // Steps 3-6 themselves, as the publisher, on the connection they open: what they must see is committed, so each
        // test undoes it after, failures included. A disabled index is rebuilt, which restores it as the adapter's
        // scripts define it. The step reads only the settings' provider type and the context.
        static async Task<(PublisherStartupSteps Steps, DbConnection Administrator)> CreateStartupStepsAsync()
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync("SQLServer", sqlServerUser: PublisherPrincipal);
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-startup-checks-tests"));
            var settings = PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = "SQLServer",
                ["DatabaseSettings:DatabaseConnectionString"] = GcapDatabaseTestSupport.ConnectionStringOrSkip("SQLServer"),
                ["PublisherSettings:Destination:Type"] = "Local",
                ["PublisherSettings:Destination:Local:RootPath"] = Path.Combine(root, "out"),
            }).Build(), Path.Combine(root, "bin"));
            var steps = new PublisherStartupSteps(settings, context, null, null, null, null, null, null, TimeProvider.System);
            return (steps, await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer"));
        }

        static async Task CommitAsync(DbConnection administrator, string sql, object parameters = null) =>
            await administrator.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: TestContext.Current.CancellationToken));

        static async Task<bool> IsDisabledAsync(DbConnection administrator, string index) =>
            await administrator.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT [is_disabled] FROM sys.indexes WHERE [name] = @index;", new { index }, cancellationToken: TestContext.Current.CancellationToken));

        [Fact]
        public async Task CheckDatabase_OnSqlServerADisabledLocationIndexRefusesTheStart()
        {
            const string index = "IX_StatusDataLocations2_LongLatProcessed_DateTime_id";
            var (steps, administrator) = await CreateStartupStepsAsync();
            await using (administrator)
            {
                Assert.False(await IsDisabledAsync(administrator, index));
                try
                {
                    await CommitAsync(administrator, $"ALTER INDEX [{index}] ON [dbo].[StatusDataLocations2] DISABLE;");
                    var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => steps.CheckDatabaseAsync(TestContext.Current.CancellationToken));
                    Assert.StartsWith("SQL Server can't run some of the publisher's reads, which tell it to seek through an index the adapter database lacks:", refusal.Message, StringComparison.Ordinal);
                    Assert.Equal([SeekIndexRefusal("StatusDataLocations2", index)], refusal.Problems);
                }
                finally
                {
                    await CommitAsync(administrator, $"ALTER INDEX [{index}] ON [dbo].[StatusDataLocations2] REBUILD;");
                }
                Assert.False(await IsDisabledAsync(administrator, index));
            }
        }

        [Fact]
        public async Task CheckDatabase_OnSqlServerADisabledDeviceFeedIndexStartsWithAWarning()
        {
            const string index = "IX_LogRecords2_DeviceId_DateTime";
            var source = $"gcaptest_source_{Guid.NewGuid().ToString("N")[..12]}";
            var (steps, administrator) = await CreateStartupStepsAsync();
            await using (administrator)
            {
                Assert.False(await IsDisabledAsync(administrator, index));
                using var capture = new LogLineCapture(typeof(PublisherStartupSteps));
                try
                {
                    // The source the step returns, which a scratch database lacks.
                    await CommitAsync(administrator,
                        "INSERT INTO [dbo].[MyGeotabVersionInfo2] ([DatabaseName], [Server], [DatabaseVersion], [ApplicationBuild], [ApplicationBranch], [ApplicationCommit], [GoTalkVersion], [RecordCreationTimeUtc]) " +
                        "VALUES (@source, N'gcap', N'gcap', N'gcap', N'gcap', N'gcap', N'gcap', SYSUTCDATETIME());", new { source });
                    await CommitAsync(administrator, $"ALTER INDEX [{index}] ON [dbo].[LogRecords2] DISABLE;");
                    Assert.Equal(source, await steps.CheckDatabaseAsync(TestContext.Current.CancellationToken));
                    Assert.Equal([$"WARN|{LogRecordsSeekIndexWarning}"], capture.Lines.Where(line => line.Contains("rowstore index", StringComparison.Ordinal)));
                }
                finally
                {
                    await CommitAsync(administrator, $"ALTER INDEX [{index}] ON [dbo].[LogRecords2] REBUILD; DELETE FROM [dbo].[MyGeotabVersionInfo2] WHERE [DatabaseName] = @source;", new { source });
                }
                Assert.False(await IsDisabledAsync(administrator, index));
                Assert.Equal(0, await administrator.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM [dbo].[MyGeotabVersionInfo2] WHERE [DatabaseName] = @source;", new { source }, cancellationToken: TestContext.Current.CancellationToken)));
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task SourceName_IsTheNewestRowsNameAndAnEmptyTableRefuses(string provider)
        {
            await using var session = await Session.OpenAsync(provider);
            var table = Sql(provider, "public.\"MyGeotabVersionInfo2\"", "[dbo].[MyGeotabVersionInfo2]");
            string Row(string name, string time) => Sql(provider,
                $"('{name}', 's', 'v', 'b', 'br', 'c', 'g', TIMESTAMP '{time}')",
                $"(N'{name}', N's', N'v', N'b', N'br', N'c', N'g', '{time.Replace(' ', 'T')}')");
            var insert = $"INSERT INTO {table} " + Sql(provider,
                "(\"DatabaseName\", \"Server\", \"DatabaseVersion\", \"ApplicationBuild\", \"ApplicationBranch\", \"ApplicationCommit\", \"GoTalkVersion\", \"RecordCreationTimeUtc\")",
                "([DatabaseName], [Server], [DatabaseVersion], [ApplicationBuild], [ApplicationBranch], [ApplicationCommit], [GoTalkVersion], [RecordCreationTimeUtc])");

            await session.AsAdministratorAsync($"DELETE FROM {table};");
            await session.ActAsPublisherAsync();
            await Assert.ThrowsAsync<StartupRefusedException>(() => SourceNameReader.ReadAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));

            await session.AsAdministratorAsync($"{insert} VALUES {Row("fleet_old", "2026-10-01 00:00:00")}, {Row("fleet_new", "2026-10-14 08:30:00.1234567")}, {Row("fleet_middle", "2026-10-07 00:00:00")};");
            await session.ActAsPublisherAsync();
            Assert.Equal("fleet_new", await SourceNameReader.ReadAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));

            await session.AsAdministratorAsync($"{insert} VALUES {Row("fleet_tie_a", "2026-10-15 00:00:00")}, {Row("fleet_tie_b", "2026-10-15 00:00:00")};");
            await session.ActAsPublisherAsync();
            Assert.Equal("fleet_tie_b", await SourceNameReader.ReadAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task RetirementUtility_OnPostgreSqlTheStateFollowsTheInstalledSignatures()
        {
            await using var session = await Session.OpenAsync("PostgreSQL");
            async Task<RetirementUtilityCheckResult> CheckAsPublisherAsync()
            {
                await session.ActAsPublisherAsync();
                return await RetirementUtilityCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken);
            }
            const string oldSignature = "\"OlderThan\" timestamp without time zone, \"Execute\" boolean DEFAULT false";
            const string newSignature = oldSignature + ", \"AcknowledgeUnpublishedRows\" boolean DEFAULT false";

            await session.AsAdministratorAsync(
                "DROP FUNCTION IF EXISTS public.\"fnAdapterPartitionRetirement\"(timestamp without time zone, boolean, boolean); " +
                "DROP FUNCTION IF EXISTS public.\"fnAdapterPartitionRetirement\"(timestamp without time zone, boolean);");
            Assert.Equal(RetirementUtilityState.NotInstalled, (await CheckAsPublisherAsync()).State);

            await session.AsAdministratorAsync($"CREATE FUNCTION public.\"fnAdapterPartitionRetirement\"({oldSignature}) RETURNS integer LANGUAGE sql AS 'SELECT 1';");
            var old = await CheckAsPublisherAsync();
            Assert.Equal(RetirementUtilityState.Old, old.State);
            Assert.Equal("\"fnAdapterPartitionRetirement\"(timestamp without time zone,boolean)", Assert.Single(old.OldSignatures));

            await session.AsAdministratorAsync($"CREATE FUNCTION public.\"fnAdapterPartitionRetirement\"({newSignature}) RETURNS integer LANGUAGE sql AS 'SELECT 1';");
            Assert.Equal(RetirementUtilityState.Old, (await CheckAsPublisherAsync()).State);

            await session.AsAdministratorAsync("DROP FUNCTION public.\"fnAdapterPartitionRetirement\"(timestamp without time zone, boolean);");
            Assert.Equal(RetirementUtilityState.Current, (await CheckAsPublisherAsync()).State);
        }

        [Fact]
        public async Task RetirementUtility_OnSqlServerTheStateFollowsTheParametersAndViewDefinition()
        {
            await using var session = await Session.OpenAsync("SQLServer");
            async Task<RetirementUtilityCheckResult> CheckAsPublisherAsync()
            {
                await session.ActAsPublisherAsync();
                return await RetirementUtilityCheck.CheckAsync(session.Connection, session.Transaction, session.ProviderType, TestContext.Current.CancellationToken);
            }

            await session.AsAdministratorAsync("DROP PROCEDURE IF EXISTS [dbo].[spAdapterPartitionRetirement_SwitchOut];");
            Assert.Equal(RetirementUtilityState.NotInstalled, (await CheckAsPublisherAsync()).State);

            await session.AsAdministratorAsync("CREATE PROCEDURE [dbo].[spAdapterPartitionRetirement_SwitchOut] @OlderThan datetime2(7), @Execute bit = 0, @AcknowledgeSessionCheckUnavailable bit = 0 AS SELECT 1;");
            Assert.Equal(RetirementUtilityState.Old, (await CheckAsPublisherAsync()).State);

            await session.AsAdministratorAsync("ALTER PROCEDURE [dbo].[spAdapterPartitionRetirement_SwitchOut] @OlderThan datetime2(7), @Execute bit = 0, @AcknowledgeSessionCheckUnavailable bit = 0, @AcknowledgeUnpublishedRows bit = 0 AS SELECT 1;");
            Assert.Equal(RetirementUtilityState.Current, (await CheckAsPublisherAsync()).State);

            await session.AsAdministratorAsync($"DENY VIEW DEFINITION ON SCHEMA::[dbo] TO [{PublisherPrincipal}];");
            Assert.Equal(RetirementUtilityState.CouldNotCheck, (await CheckAsPublisherAsync()).State);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DatabaseVersions_MatchThisRelease(string provider)
        {
            // The validators' connections run as the publisher's role or user.
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "PostgreSQL" ? PublisherPrincipal : null, sqlServerUser: provider == "PostgreSQL" ? null : PublisherPrincipal);
            DatabaseVersionCheck.Check(new DatabaseValidator(new ExceptionHelper(), context), new GcapDatabaseValidator(new ExceptionHelper(), context));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LockTimeout_IsSetForTheChecksTransaction(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var transaction = await PublisherConnections.BeginWithLockTimeoutAsync(connection, GcapDatabaseTestSupport.ProviderType(provider), TestContext.Current.CancellationToken);
            var lockTimeout = await connection.ExecuteScalarAsync<string>(new CommandDefinition(Sql(provider, "SHOW lock_timeout;", "SELECT CAST(@@LOCK_TIMEOUT AS nvarchar(20));"), null, transaction, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(Sql(provider, "30s", "30000"), lockTimeout);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }
    }
}
