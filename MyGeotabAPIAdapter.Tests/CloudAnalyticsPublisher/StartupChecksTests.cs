using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up steps 2-6 without a database: the rights asked for (read-only on every adapter table, row rights in
    /// gcap) and the rights refused, the type rules of the declaration check, the source name's rules, the retirement
    /// utility's states and warnings, the version check's refusals, and the seek-index check's probes, refusals and warnings.
    /// </summary>
    public class StartupChecksTests
    {
        static readonly DataAccessProviderType PostgreSql = DataAccessProviderType.PostgreSQL;
        static readonly DataAccessProviderType SqlServer = DataAccessProviderType.SQLServer;

        // The publisher's rights in gcap, per table, in the order the check asks for them.
        static readonly (string Table, string[] Privileges)[] GcapMatrix =
        [
            ("MiddlewareVersionInfo", ["SELECT"]),
            ("PublisherInstance", ["SELECT", "UPDATE"]),
            ("BatchManifest", ["SELECT", "DELETE"]),
            ("PurgeSummary", ["SELECT", "DELETE"]),
            ("WriterStatus", ["SELECT", "DELETE"]),
            ("MaintenanceRequest", ["SELECT"]),
            ("PublisherLease", ["SELECT", "UPDATE"]),
            ("StreamProgress", ["SELECT", "INSERT", "UPDATE"]),
            ("PublishedTable", ["SELECT", "INSERT", "UPDATE"]),
            ("ExportRun", ["SELECT", "INSERT", "UPDATE"]),
            ("PendingCycle", ["SELECT", "INSERT", "DELETE"]),
            ("PendingFile", ["SELECT", "INSERT", "UPDATE", "DELETE"]),
            ("WriterGap", ["SELECT", "DELETE"]),
        ];

        [Fact]
        public void RequiredRights_AreReadOnlyOnEveryAdapterTableAndRowRightsOnGcap()
        {
            foreach (var providerType in new[] { PostgreSql, SqlServer })
            {
                var adapterSchema = providerType == PostgreSql ? "public" : "dbo";
                var rights = RightsCheck.GetRequiredRights(providerType);
                var adapterRights = rights.Where(right => right.Schema == adapterSchema && right.Kind == RightObjectKind.Table).ToList();
                Assert.Equal(33, adapterRights.Count);
                Assert.All(adapterRights, right => Assert.Equal("SELECT", right.Privilege));
                Assert.Equal(PublishedTables.All.Select(table => table.TableName).Concat(["MiddlewareVersionInfo2", "OServiceTracking2", "MyGeotabVersionInfo2", "DBPartitionInfo2"]), adapterRights.Select(right => right.TableName));

                // Row rights only: no right on gcap's schema beyond USAGE, and none on the reset routine or the view.
                var gcapTableRights = rights.Where(right => right.Schema == "gcap" && right.Kind == RightObjectKind.Table).ToList();
                Assert.Equal(GcapMatrix.SelectMany(table => table.Privileges.Select(privilege => (table.Table, privilege))), gcapTableRights.Select(right => (right.TableName, right.Privilege)));
            }

            // On PostgreSQL also USAGE on both schemas, and SELECT on the manifest's identity sequence, asked for right
            // after the manifest's table rights.
            var postgreSqlRights = RightsCheck.GetRequiredRights(PostgreSql);
            Assert.Equal([("public", "USAGE"), ("gcap", "USAGE")], postgreSqlRights.Where(right => right.Kind == RightObjectKind.Schema).Select(right => (right.Schema, right.Privilege)));
            var sequenceRight = Assert.Single(postgreSqlRights, right => right.Kind == RightObjectKind.Sequence);
            Assert.Equal(("gcap", "BatchManifest", "SELECT"), (sequenceRight.Schema, sequenceRight.TableName, sequenceRight.Privilege));
            var sequenceAt = postgreSqlRights.ToList().IndexOf(sequenceRight);
            Assert.Equal(("BatchManifest", "DELETE"), (postgreSqlRights[sequenceAt - 1].TableName, postgreSqlRights[sequenceAt - 1].Privilege));
            Assert.Equal(("PurgeSummary", "SELECT"), (postgreSqlRights[sequenceAt + 1].TableName, postgreSqlRights[sequenceAt + 1].Privilege));

            // SQL Server has neither: its rights are all on objects.
            Assert.All(RightsCheck.GetRequiredRights(SqlServer), right => Assert.Equal(RightObjectKind.Table, right.Kind));
        }

        [Fact]
        public void RightsCheckSql_AsksEachEngineAboutEveryRightInOrder()
        {
            var postgreSqlRights = RightsCheck.GetRequiredRights(PostgreSql);
            var postgreSql = RightsCheck.GetCheckSql(PostgreSql, postgreSqlRights);
            Assert.Contains("pg_catalog.has_table_privilege(pg_catalog.to_regclass(v.\"Qualified\"), v.\"Privilege\")", postgreSql);
            Assert.Contains("pg_catalog.has_schema_privilege(n.oid, v.\"Privilege\")", postgreSql);
            Assert.Contains("pg_catalog.has_sequence_privilege(pg_catalog.pg_get_serial_sequence(v.\"Qualified\", 'id'), v.\"Privilege\")", postgreSql);
            Assert.Contains($"({postgreSqlRights.Count - 1}, 'table', 'gcap', 'gcap.\"WriterGap\"', 'DELETE')", postgreSql);
            Assert.Contains("(0, 'schema', 'public', NULL, 'USAGE')", postgreSql);
            Assert.Contains("(2, 'table', 'public', 'public.\"LogRecords2\"', 'SELECT')", postgreSql);
            var sequenceAt = postgreSqlRights.ToList().FindIndex(right => right.Kind == RightObjectKind.Sequence);
            Assert.Contains($"({sequenceAt}, 'sequence', 'gcap', 'gcap.\"BatchManifest\"', 'SELECT')", postgreSql);

            var sqlServerRights = RightsCheck.GetRequiredRights(SqlServer);
            var sqlServer = RightsCheck.GetCheckSql(SqlServer, sqlServerRights);
            Assert.Contains("HAS_PERMS_BY_NAME(v.[Securable], N'OBJECT', v.[Privilege])", sqlServer);
            Assert.Contains("(0, N'[dbo].[LogRecords2]', N'SELECT')", sqlServer);
            Assert.Contains($"({sqlServerRights.Count - 1}, N'[gcap].[WriterGap]', N'DELETE')", sqlServer);
        }

        [Fact]
        public void RightsCheck_NamesEachRightMissingAndEachObjectMissing()
        {
            var rights = new List<RequiredRight>
            {
                new("gcap", null, "USAGE", RightObjectKind.Schema),
                new("public", "Trips2", "SELECT"),
                new("gcap", "PublisherLease", "UPDATE"),
                new("public", "Devices2", "SELECT"),
                new("gcap", "BatchManifest", "SELECT", RightObjectKind.Sequence),
                new("gcap", "BatchManifest", "SELECT", RightObjectKind.Sequence),
            };
            var results = new List<RightsCheck.RightResult>
            {
                new() { Ordinal = 0, Granted = null },
                new() { Ordinal = 1, Granted = 0 },
                new() { Ordinal = 2, Granted = 1 },
                new() { Ordinal = 3, Granted = null },
                new() { Ordinal = 4, Granted = 0 },
                new() { Ordinal = 5, Granted = null },
            };
            Assert.Equal(
            [
                "The schema gcap doesn't exist, so the login can't have the USAGE right it needs on it.",
                "The login has no SELECT right on public.\"Trips2\".",
                "The table public.\"Devices2\" doesn't exist, so the login can't have the SELECT right it needs on it.",
                "The login has no SELECT right on the identity sequence of gcap.\"BatchManifest\".",
                "The identity sequence of gcap.\"BatchManifest\" doesn't exist, so the login can't have the SELECT right it needs on it.",
            ], RightsCheck.FindProblems(PostgreSql, rights, results));

            var sqlServerProblems = RightsCheck.FindProblems(SqlServer, [new("dbo", "Trips2", "SELECT"), new("dbo", "Devices2", "SELECT")], [new() { Ordinal = 0, Granted = 0 }]);
            Assert.Equal(
            [
                "The login has no SELECT right on [dbo].[Trips2].",
                "The table [dbo].[Devices2] doesn't exist or isn't visible to the login, which needs the SELECT right on it.",
            ], sqlServerProblems);

            Assert.Empty(RightsCheck.FindProblems(PostgreSql, rights, results.Select(result => new RightsCheck.RightResult { Ordinal = result.Ordinal, Granted = 1 }).ToList()));
        }

        /// <summary>
        /// Asserts that each of <paramref name="fragments"/> is in <paramref name="sql"/>, each after the one before.
        /// </summary>
        static void AssertInOrder(string sql, IEnumerable<string> fragments)
        {
            var from = 0;
            foreach (var fragment in fragments)
            {
                var at = sql.IndexOf(fragment, from, StringComparison.Ordinal);
                Assert.True(at >= 0, $"'{fragment}' isn't in the statement after position {from}:{Environment.NewLine}{sql}");
                from = at + fragment.Length;
            }
        }

        [Fact]
        public void ExcessRightsSql_OnPostgreSqlAsksEveryItemInOrder()
        {
            var sql = RightsCheck.GetExcessRightsSql(PostgreSql);
            AssertInOrder(sql,
            [
                "r.rolsuper, r.rolcreaterole, r.rolreplication, r.rolcreatedb, r.rolbypassrls",
                // Every right each relation of any schema but the system's may carry, a sequence's apart, held
                // directly, through PUBLIC or through a role, on a column too where the right has columns.
                "('SELECT', false), ('INSERT', false), ('UPDATE', false), ('DELETE', false), ('TRUNCATE', false), ('REFERENCES', false), ('TRIGGER', false), ('MAINTAIN', false), ('SELECT', true), ('USAGE', true), ('UPDATE', true)",
                "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'", "c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')",
                "WHEN c.relkind = 'S' THEN pg_catalog.has_sequence_privilege(c.oid, p.privilege)",
                "WHEN p.privilege = 'MAINTAIN' THEN CASE WHEN pg_catalog.current_setting('server_version_num')::integer >= 170000 THEN pg_catalog.has_table_privilege(c.oid, p.privilege) ELSE false END",
                "WHEN p.privilege IN ('SELECT', 'INSERT', 'UPDATE', 'REFERENCES') THEN pg_catalog.has_any_column_privilege(c.oid, p.privilege)",
                "ELSE pg_catalog.has_table_privilege(c.oid, p.privilege) END",
                "SELECT 0 AS \"Ordinal\"", "me.rolsuper",
                "UNION ALL SELECT 1,", "me.rolcreaterole",
                // Membership in any role but its own.
                "UNION ALL SELECT 2,", "r.oid <> me.oid AND pg_catalog.pg_has_role(current_user, r.oid, 'MEMBER')",
                "UNION ALL SELECT 3,", "n.nspname = 'gcap'", "pg_catalog.pg_has_role(current_user, n.nspowner, 'MEMBER')",
                "UNION ALL SELECT 3,", "c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')", "pg_catalog.pg_has_role(current_user, c.relowner, 'MEMBER')",
                "UNION ALL SELECT 3,", "pg_catalog.pg_has_role(current_user, f.proowner, 'MEMBER')",
                // CREATE on any schema but the system's.
                "UNION ALL SELECT 4,", "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)'", "pg_catalog.has_schema_privilege(n.oid, 'CREATE')",
                // In gcap, any right beyond the matrix; the manifest's sequence may be read.
                "UNION ALL SELECT 5,", "held.relnamespace = pg_catalog.to_regnamespace('gcap')",
                "('MiddlewareVersionInfo', 'SELECT'), ('PublisherInstance', 'SELECT'), ('PublisherInstance', 'UPDATE'), ('BatchManifest', 'SELECT'), ('BatchManifest', 'DELETE')",
                "('PendingFile', 'SELECT'), ('PendingFile', 'INSERT'), ('PendingFile', 'UPDATE'), ('PendingFile', 'DELETE'), ('WriterGap', 'SELECT'), ('WriterGap', 'DELETE')",
                "pg_catalog.pg_get_serial_sequence('gcap.\"BatchManifest\"', 'id')",
                // Outside gcap, partitions included, any right but SELECT, and SELECT too outside public; an extension's
                // own relations apart.
                "UNION ALL SELECT 6,", "pg_catalog.quote_ident(held.nspname) || '.' || pg_catalog.quote_ident(held.relname)", "held.nspname <> 'gcap' AND (held.privilege <> 'SELECT' OR held.nspname <> 'public')",
                "NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend AS e WHERE e.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND e.objid = held.oid AND e.deptype = 'e')",
                // EXECUTE on any function that runs with its owner's rights.
                "UNION ALL SELECT 7,", "f.prosecdef AND n.nspname <> 'pg_catalog' AND pg_catalog.has_function_privilege(f.oid, 'EXECUTE')",
                "UNION ALL SELECT 8,", "pg_catalog.has_database_privilege(pg_catalog.current_database(), 'CREATE')",
                "UNION ALL SELECT 9,", "me.rolreplication",
                "UNION ALL SELECT 10,", "me.rolcreatedb",
                "UNION ALL SELECT 11,", "me.rolbypassrls",
                // Every other object in the database it, or a role it's in, owns; gcap's are check 3's.
                "UNION ALL SELECT 12,", "pg_catalog.pg_describe_object(d.classid, d.objid, d.objsubid) FROM pg_catalog.pg_shdepend AS d",
                "d.dbid = (SELECT db.oid FROM pg_catalog.pg_database AS db WHERE db.datname = pg_catalog.current_database()) AND d.deptype = 'o' AND pg_catalog.pg_has_role(current_user, d.refobjid, 'MEMBER')",
                "n.nspname = 'gcap'", "c.relnamespace = pg_catalog.to_regnamespace('gcap')", "f.pronamespace = pg_catalog.to_regnamespace('gcap')",
                // Default privileges beyond SELECT on tables and sequences, and PostgreSQL's own defaults for PUBLIC.
                "UNION ALL SELECT 13,", "FROM pg_catalog.pg_default_acl AS a", "pg_catalog.aclexplode(a.defaclacl) AS x",
                "(x.grantee = 0 OR pg_catalog.pg_has_role(current_user, x.grantee, 'MEMBER')) AND NOT (a.defaclobjtype IN ('r', 'S') AND x.privilege_type = 'SELECT')",
                "AND NOT (x.grantee = 0 AND ((a.defaclobjtype = 'f' AND x.privilege_type = 'EXECUTE') OR (a.defaclobjtype = 'T' AND x.privilege_type = 'USAGE')))",
                "ORDER BY h.\"Ordinal\", h.\"Detail\"",
            ]);
        }

        [Fact]
        public void ExcessRightsSql_OnSqlServerAsksEveryItemInOrder()
        {
            var sql = RightsCheck.GetExcessRightsSql(SqlServer);
            AssertInOrder(sql,
            [
                "SELECT 0 AS [Ordinal]", "IS_SRVROLEMEMBER(N'sysadmin') = 1",
                "UNION ALL SELECT 1,", "IS_SRVROLEMEMBER(N'processadmin') = 1",
                "UNION ALL SELECT 2,", "HAS_PERMS_BY_NAME(NULL, N'SERVER', N'ALTER ANY CONNECTION') = 1",
                "UNION ALL SELECT 3,", "USER_NAME() = N'dbo'",
                "UNION ALL SELECT 4,", "(VALUES (N'db_owner'), (N'db_ddladmin'), (N'db_securityadmin'), (N'db_datawriter'))", "IS_ROLEMEMBER(r.[name]) = 1",
                "UNION ALL SELECT 5,", "(VALUES (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP'))", "HAS_PERMS_BY_NAME(N'gcap', N'SCHEMA', p.[permission]) = 1",
                // In gcap, any right on an object beyond the matrix, then EXECUTE on any of them.
                "UNION ALL SELECT 6,", "FROM gcapRights AS g WHERE g.[permission_name] <> N'EXECUTE'",
                "(N'MiddlewareVersionInfo', N'SELECT'), (N'PublisherInstance', N'SELECT'), (N'PublisherInstance', N'UPDATE')",
                "(N'WriterGap', N'SELECT'), (N'WriterGap', N'DELETE')",
                "UNION ALL SELECT 7,", "FROM gcapRights AS g WHERE g.[permission_name] = N'EXECUTE'",
                // On the database, any right but CONNECT and the two metadata rights every user holds through public.
                "UNION ALL SELECT 8,", "sys.fn_my_permissions(NULL, N'DATABASE')",
                "NOT IN (N'CONNECT', N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION')",
                // On each object of dbo, and on the schema, any right but SELECT and VIEW DEFINITION.
                "UNION ALL SELECT 9,", "FROM dboRights AS d WHERE d.[permission_name] NOT IN (N'SELECT', N'VIEW DEFINITION')",
                "UNION ALL SELECT 10,", "sys.fn_my_permissions(N'dbo', N'SCHEMA')", "NOT IN (N'SELECT', N'VIEW DEFINITION')",
                // IMPERSONATE on any user.
                "UNION ALL SELECT DISTINCT 11,", "HAS_PERMS_BY_NAME(u.[name], N'USER', N'IMPERSONATE') = 1",
                "sys.database_permissions AS p", "p.[permission_name] = N'IMPERSONATE'", "IS_ROLEMEMBER(USER_NAME(p.[grantee_principal_id])) = 1",
                // On the server, any right but the two every login holds through public (and check 2's).
                "UNION ALL SELECT 12,", "sys.fn_my_permissions(NULL, N'SERVER')", "NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE', N'ALTER ANY CONNECTION')",
                // Any other fixed server role.
                "UNION ALL SELECT 13,", "r.[type] = 'R' AND r.[is_fixed_role] = 1 AND r.[name] NOT IN (N'sysadmin', N'processadmin') AND IS_SRVROLEMEMBER(r.[name]) = 1",
                // IMPERSONATE, CONTROL or ALTER on any other login.
                "UNION ALL SELECT 14,", "(VALUES (N'IMPERSONATE'), (N'CONTROL'), (N'ALTER'))", "l.[type] IN ('S', 'U', 'G') AND (SUSER_ID() IS NULL OR l.[principal_id] <> SUSER_ID())", "HAS_PERMS_BY_NAME(l.[name], N'LOGIN', p.[permission]) = 1",
                // ALTER, CONTROL or TAKE OWNERSHIP on a database role or an application role, and owning one.
                "UNION ALL SELECT 15,", "CASE WHEN r.[type] = 'A' THEN N' right on the application role ' ELSE N' right on the database role ' END", "(VALUES (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP'))",
                "r.[type] IN ('R', 'A') AND r.[name] <> N'public' AND HAS_PERMS_BY_NAME(r.[name], CASE WHEN r.[type] = 'A' THEN N'APPLICATION ROLE' ELSE N'ROLE' END, p.[permission]) = 1",
                "UNION ALL SELECT 16,", "r.[type] IN ('R', 'A') AND (r.[owning_principal_id] = DATABASE_PRINCIPAL_ID() OR IS_ROLEMEMBER(USER_NAME(r.[owning_principal_id])) = 1)",
                // Any right on another schema but the system's, or on an object in one.
                "UNION ALL SELECT 17,", "sys.fn_my_permissions(QUOTENAME(s.[name]), N'SCHEMA')", "s.[name] NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA')",
                "UNION ALL SELECT 17,", "FROM otherRights AS o",
                "ORDER BY h.[Ordinal], h.[Detail]",
            ]);
            AssertInOrder(sql,
            [
                "WITH gcapRights AS (", "sys.fn_my_permissions(N'[gcap].' + QUOTENAME(o.[name]), N'OBJECT')", "o.[schema_id] = SCHEMA_ID(N'gcap') AND o.[parent_object_id] = 0",
                "dboRights AS (", "sys.fn_my_permissions(N'[dbo].' + QUOTENAME(o.[name]), N'OBJECT')", "o.[schema_id] = SCHEMA_ID(N'dbo') AND o.[parent_object_id] = 0",
                "otherRights AS (", "sys.fn_my_permissions(QUOTENAME(SCHEMA_NAME(o.[schema_id])) + N'.' + QUOTENAME(o.[name]), N'OBJECT')",
                "SCHEMA_NAME(o.[schema_id]) NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA') AND o.[parent_object_id] = 0",
            ]);
        }

        [Fact]
        public void ExcessRights_EachHitIsNamed()
        {
            Assert.Equal(
            [
                "The login is a superuser.",
                "The login has CREATEROLE, so on PostgreSQL 15 and earlier it could give itself the adapter's role.",
                "The login is a member of pg_signal_backend, so it could end the adapter's sessions.",
                "The login is a member of the role pg_write_server_files, so it may use that role's rights.",
                "The login owns schema gcap, or is a member of the role that owns it.",
                "The login owns gcap.\"WriterGap\", or is a member of the role that owns it.",
                "The login has the CREATE right on schema public, so it could create functions or operators there that run with the rights of whoever calls them.",
                "The login has the TRIGGER right on gcap.\"BatchManifest\".",
                "The login has the UPDATE right on gcap.\"MaintenanceRequest\".",
                "The login has the INSERT right on public.\"Trips2\".",
                "The login has the USAGE right on sequence public.\"Trips2_id_seq\".",
                "The login has the EXECUTE right on gcap.\"fnResetForAdapterClear\"(), which runs with its owner's rights.",
                "The login has the CREATE right on the database, so it could create schemas in it.",
                "The login has REPLICATION, so it could create a replication slot that holds back the server's write-ahead log until its disk fills, or copy the whole server's data.",
                "The login has CREATEDB, so it could create databases on the server.",
                "The login has BYPASSRLS, so row-level security policies wouldn't apply to it.",
                "The login has the INSERT right on gcaptest_other.t.",
                "The login owns operator public.=(character varying,character varying), or is a member of the role that owns it.",
                "Default privileges give the login the INSERT right on tables that geotabadapter_client creates in schema public (granted to geotabpublisher_client).",
            ], RightsCheck.FindExcessProblems(PostgreSql,
            [
                new() { Ordinal = 0 },
                new() { Ordinal = 1 },
                new() { Ordinal = 2, Detail = "pg_signal_backend" },
                new() { Ordinal = 2, Detail = "pg_write_server_files" },
                new() { Ordinal = 3, Detail = "schema gcap" },
                new() { Ordinal = 3, Detail = "gcap.\"WriterGap\"" },
                new() { Ordinal = 4, Detail = "public" },
                new() { Ordinal = 5, Detail = "TRIGGER right on gcap.\"BatchManifest\"" },
                new() { Ordinal = 5, Detail = "UPDATE right on gcap.\"MaintenanceRequest\"" },
                new() { Ordinal = 6, Detail = "INSERT right on public.\"Trips2\"" },
                new() { Ordinal = 6, Detail = "USAGE right on sequence public.\"Trips2_id_seq\"" },
                new() { Ordinal = 7, Detail = "gcap.\"fnResetForAdapterClear\"()" },
                new() { Ordinal = 8 },
                new() { Ordinal = 9 },
                new() { Ordinal = 10 },
                new() { Ordinal = 11 },
                new() { Ordinal = 6, Detail = "INSERT right on gcaptest_other.t" },
                new() { Ordinal = 12, Detail = "operator public.=(character varying,character varying)" },
                new() { Ordinal = 13, Detail = "INSERT right on tables that geotabadapter_client creates in schema public (granted to geotabpublisher_client)" },
            ]));

            Assert.Equal(
            [
                "The login is a member of the server role sysadmin.",
                "The login is a member of the server role processadmin, so it could end the adapter's sessions.",
                "The login has the ALTER ANY CONNECTION right, so it could end the adapter's sessions.",
                "The login is the database's owner (dbo).",
                "The login is a member of the database role db_securityadmin.",
                "The login has the ALTER right on schema gcap.",
                "The login has the ALTER right on [gcap].[ExportRun].",
                "The login has the TAKE OWNERSHIP right on [gcap].[BatchManifest].",
                "The login has the EXECUTE right on [gcap].[spResetForAdapterClear], which runs with its owner's rights.",
                "The login has the ALTER ANY SCHEMA right on the database.",
                "The login has the INSERT right on [dbo].[Trips2].",
                "The login has the EXECUTE right on [dbo].[spMerge_stg_Devices2].",
                "The login has the EXECUTE right on schema dbo.",
                "The login may impersonate the database user geotabadapter_client, and so use its rights.",
                "The login has the VIEW SERVER STATE right on the server.",
                "The login is a member of the server role securityadmin.",
                "The login has the IMPERSONATE right on the login geotabadapter_client, so it could act as that login.",
                "The login has the ALTER right on the database role gcaptest_writers, so it could change the role's members or rights.",
                "The login has the ALTER right on the application role gcaptest_approle, so it could set the role's password and use its rights.",
                "The login owns the database role gcaptest_writers, or is a member of the role that owns it.",
                "The login has the EXECUTE right on schema gda.",
                "The login has the EXECUTE right on [gda].[spMerge].",
            ], RightsCheck.FindExcessProblems(SqlServer,
            [
                new() { Ordinal = 0 },
                new() { Ordinal = 1 },
                new() { Ordinal = 2 },
                new() { Ordinal = 3 },
                new() { Ordinal = 4, Detail = "db_securityadmin" },
                new() { Ordinal = 5, Detail = "ALTER" },
                new() { Ordinal = 6, Detail = "ALTER right on [gcap].[ExportRun]" },
                new() { Ordinal = 6, Detail = "TAKE OWNERSHIP right on [gcap].[BatchManifest]" },
                new() { Ordinal = 7, Detail = "[gcap].[spResetForAdapterClear]" },
                new() { Ordinal = 8, Detail = "ALTER ANY SCHEMA" },
                new() { Ordinal = 9, Detail = "INSERT right on [dbo].[Trips2]" },
                new() { Ordinal = 9, Detail = "EXECUTE right on [dbo].[spMerge_stg_Devices2]" },
                new() { Ordinal = 10, Detail = "EXECUTE" },
                new() { Ordinal = 11, Detail = "geotabadapter_client" },
                new() { Ordinal = 12, Detail = "VIEW SERVER STATE" },
                new() { Ordinal = 13, Detail = "securityadmin" },
                new() { Ordinal = 14, Detail = "IMPERSONATE right on the login geotabadapter_client" },
                new() { Ordinal = 15, Detail = "ALTER right on the database role gcaptest_writers" },
                new() { Ordinal = 15, Detail = "ALTER right on the application role gcaptest_approle" },
                new() { Ordinal = 16, Detail = "gcaptest_writers" },
                new() { Ordinal = 17, Detail = "EXECUTE right on schema gda" },
                new() { Ordinal = 17, Detail = "EXECUTE right on [gda].[spMerge]" },
            ]));

            Assert.Empty(RightsCheck.FindExcessProblems(PostgreSql, []));
            Assert.Empty(RightsCheck.FindExcessProblems(SqlServer, []));
        }

        [Fact]
        public void LogRecords2Declaration_ListsItsColumnsInTheScriptsOrder()
        {
            Assert.Equal(1, TableDeclarations.LogRecords2.SchemaVersion);
            Assert.Equal(
                [("id", ParquetType.Int64), ("GeotabId", ParquetType.String), ("DateTime", ParquetType.Timestamp), ("DeviceId", ParquetType.Int64), ("Latitude", ParquetType.Double), ("Longitude", ParquetType.Double), ("Speed", ParquetType.Float), ("RecordCreationTimeUtc", ParquetType.Timestamp)],
                TableDeclarations.LogRecords2.Columns.Select(column => (column.Name, column.Type)));
            Assert.Contains(TableDeclarations.LogRecords2, TableDeclarations.All);
            Assert.All(TableDeclarations.All, declaration => Assert.True(PublishedTables.TryGet(declaration.TableName, out var table) && table.TableName == declaration.TableName));
        }

        [Theory]
        [InlineData(ParquetType.Int64, "bigint", "bigint")]
        [InlineData(ParquetType.Int32, "integer", "int")]
        [InlineData(ParquetType.Int32, "smallint", "smallint")]
        [InlineData(ParquetType.Int32, "smallint", "tinyint")]
        [InlineData(ParquetType.Int16, "smallint", "tinyint")]
        [InlineData(ParquetType.Boolean, "boolean", "bit")]
        [InlineData(ParquetType.Float, "real", "real")]
        [InlineData(ParquetType.String, "character varying", "nvarchar")]
        [InlineData(ParquetType.String, "text", "varchar")]
        [InlineData(ParquetType.Uuid, "uuid", "uniqueidentifier")]
        [InlineData(ParquetType.Bytes, "bytea", "varbinary")]
        [InlineData(ParquetType.Timestamp, "timestamp without time zone", "datetime2")]
        public void DeclarationCheck_AcceptsEachEnginesTypesForTheDeclaredType(ParquetType parquetType, string postgreSqlType, string sqlServerType)
        {
            Assert.True(DeclarationCheck.IsCompatible(parquetType, PostgreSql, postgreSqlType, null));
            Assert.True(DeclarationCheck.IsCompatible(parquetType, SqlServer, sqlServerType, null));
        }

        [Theory]
        [InlineData(ParquetType.Int32, "bigint", "bigint")]
        [InlineData(ParquetType.Int16, "integer", "int")]
        [InlineData(ParquetType.Float, "double precision", "float")]
        [InlineData(ParquetType.Timestamp, "timestamp with time zone", "datetime")]
        [InlineData(ParquetType.Timestamp, "date", "datetimeoffset")]
        [InlineData(ParquetType.Uuid, "character varying", "nvarchar")]
        [InlineData(ParquetType.Boolean, "smallint", "tinyint")]
        [InlineData(ParquetType.String, "uuid", "uniqueidentifier")]
        public void DeclarationCheck_RefusesATypeWiderThanOrDifferentFromTheDeclaredType(ParquetType parquetType, string postgreSqlType, string sqlServerType)
        {
            Assert.False(DeclarationCheck.IsCompatible(parquetType, PostgreSql, postgreSqlType, null));
            Assert.False(DeclarationCheck.IsCompatible(parquetType, SqlServer, sqlServerType, 53));
        }

        [Fact]
        public void DeclarationCheck_ADoubleOnSqlServerMustBeFloat53()
        {
            Assert.True(DeclarationCheck.IsCompatible(ParquetType.Double, SqlServer, "float", 53));
            Assert.False(DeclarationCheck.IsCompatible(ParquetType.Double, SqlServer, "float", 24));
            Assert.False(DeclarationCheck.IsCompatible(ParquetType.Double, SqlServer, "real", 24));
            Assert.True(DeclarationCheck.IsCompatible(ParquetType.Double, PostgreSql, "double precision", 53));
        }

        [Fact]
        public void DeclarationCheck_NamesAMissingTableAMissingColumnAndAWrongType()
        {
            var declarations = new[]
            {
                TableDeclarations.LogRecords2 with { Columns = [new("id", ParquetType.Int64), new("Speed", ParquetType.Double), new("Heading", ParquetType.Int32), new("devicEid", ParquetType.Int64)] },
                TableDeclarations.LogRecords2 with { TableName = "Trips2", Columns = [new("id", ParquetType.Int64)] },
            };
            var columns = new List<DeclarationCheck.CatalogColumn>
            {
                new() { TableName = "LogRecords2", ColumnName = "id", DataType = "bigint", NumericPrecision = 64 },
                new() { TableName = "LogRecords2", ColumnName = "Speed", DataType = "real", NumericPrecision = 24 },
                new() { TableName = "LogRecords2", ColumnName = "DeviceId", DataType = "bigint", NumericPrecision = 64 },
            };
            Assert.Equal(
            [
                "The column public.LogRecords2.Speed is real, which the publisher's Double declaration doesn't accept; it accepts double precision.",
                "The table public.LogRecords2 has no column Heading, which the publisher declares as Int32.",
                "The table public.LogRecords2 has no column devicEid, which the publisher declares as Int64.",
                "The table public.Trips2 doesn't exist, or the login can't see it.",
            ], DeclarationCheck.FindProblems(PostgreSql, declarations, columns));
        }

        [Fact]
        public void DeclarationCheckSql_ReadsInformationSchemaForTheNamedTables()
        {
            Assert.Contains("FROM information_schema.columns WHERE table_schema = 'public' AND CAST(table_name AS text) = ANY(@TableNames)", DeclarationCheck.GetCatalogSql(PostgreSql));
            Assert.Contains("FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = N'dbo' AND TABLE_NAME IN @TableNames", DeclarationCheck.GetCatalogSql(SqlServer));
        }

        [Fact]
        public void SourceName_IsTheNewestRowsNameWithTiesBrokenByName()
        {
            Assert.Equal("SELECT \"DatabaseName\" FROM public.\"MyGeotabVersionInfo2\" ORDER BY \"RecordCreationTimeUtc\" DESC, \"DatabaseName\" DESC LIMIT 1;", SourceNameReader.GetSql(PostgreSql));
            Assert.Equal("SELECT TOP (1) [DatabaseName] FROM [dbo].[MyGeotabVersionInfo2] ORDER BY [RecordCreationTimeUtc] DESC, [DatabaseName] DESC;", SourceNameReader.GetSql(SqlServer));
            Assert.Equal("my_fleet", SourceNameReader.Check("my_fleet", true, PostgreSql));
            Assert.Equal(new string('a', 58), SourceNameReader.Check(new string('a', 58), true, SqlServer));
        }

        [Fact]
        public void SourceName_RefusesAnEmptyTableAMissingNameAndAnOverlongOne()
        {
            var empty = Assert.Throws<StartupRefusedException>(() => SourceNameReader.Check(null, false, PostgreSql));
            Assert.Contains("public.\"MyGeotabVersionInfo2\" is empty", empty.Message);
            Assert.Contains("Start the MyGeotab API Adapter first", empty.Message);
            Assert.Contains("has no DatabaseName", Assert.Throws<StartupRefusedException>(() => SourceNameReader.Check("  ", true, SqlServer)).Message);
            Assert.Contains("59 characters long", Assert.Throws<StartupRefusedException>(() => SourceNameReader.Check(new string('a', 59), true, SqlServer)).Message);
        }

        [Fact]
        public void RetirementUtility_OnPostgreSqlAnyOverloadWithoutTheGuardIsOld()
        {
            RetirementUtilityCheck.PostgreSqlOverload Overload(string signature, bool hasGuard) => new() { Signature = signature, HasGuard = hasGuard };
            const string oldSignature = "\"fnAdapterPartitionRetirement\"(timestamp without time zone,boolean)";
            const string newSignature = "\"fnAdapterPartitionRetirement\"(timestamp without time zone,boolean,boolean)";

            Assert.Equal(RetirementUtilityState.NotInstalled, RetirementUtilityCheck.ToResult(new List<RetirementUtilityCheck.PostgreSqlOverload>()).State);
            Assert.Equal(RetirementUtilityState.Current, RetirementUtilityCheck.ToResult([Overload(newSignature, true)]).State);
            var old = RetirementUtilityCheck.ToResult([Overload(oldSignature, false)]);
            Assert.Equal((RetirementUtilityState.Old, oldSignature), (old.State, Assert.Single(old.OldSignatures)));
            var both = RetirementUtilityCheck.ToResult([Overload(oldSignature, false), Overload(newSignature, true)]);
            Assert.Equal((RetirementUtilityState.Old, oldSignature), (both.State, Assert.Single(both.OldSignatures)));
        }

        [Fact]
        public void RetirementUtility_OnSqlServerSaysItCouldNotCheckWithoutViewDefinition()
        {
            RetirementUtilityCheck.SqlServerProcedure Procedure(int canView, int exists, int hasGuard) => new() { CanViewDefinitions = canView, Exists = exists, HasGuard = hasGuard };
            Assert.Equal(RetirementUtilityState.CouldNotCheck, RetirementUtilityCheck.ToResult(Procedure(0, 0, 0)).State);
            Assert.Equal(RetirementUtilityState.NotInstalled, RetirementUtilityCheck.ToResult(Procedure(1, 0, 0)).State);
            Assert.Equal(RetirementUtilityState.Old, RetirementUtilityCheck.ToResult(Procedure(1, 1, 0)).State);
            Assert.Equal(RetirementUtilityState.Current, RetirementUtilityCheck.ToResult(Procedure(1, 1, 1)).State);
        }

        [Fact]
        public void CompatibilityLevel_RefusesOnlyALevelWithoutOpenJson()
        {
            Assert.Null(CompatibilityLevelCheck.GetProblem(150));
            Assert.Null(CompatibilityLevelCheck.GetProblem(130));
            var problem = CompatibilityLevelCheck.GetProblem(120);
            Assert.StartsWith("The adapter database's compatibility level is 120. The publisher reads it with OPENJSON, which needs level 130 or later.", problem);
            Assert.Contains("SET COMPATIBILITY_LEVEL", problem);
        }

        [Fact]
        public void RetirementUtility_WarnsOnlyAboutAnOldCopyOrACheckItCouldNotMake()
        {
            Assert.Null(RetirementUtilityCheck.GetWarning(new(RetirementUtilityState.NotInstalled, []), PostgreSql));
            Assert.Null(RetirementUtilityCheck.GetWarning(new(RetirementUtilityState.Current, []), SqlServer));
            var postgreSqlWarning = RetirementUtilityCheck.GetWarning(new(RetirementUtilityState.Old, ["\"fnAdapterPartitionRetirement\"(timestamp without time zone,boolean)"]), PostgreSql);
            Assert.Contains("\"fnAdapterPartitionRetirement\"(timestamp without time zone,boolean) has no \"AcknowledgeUnpublishedRows\" parameter", postgreSqlWarning);
            Assert.Contains("PG_PartitionRetirementUtility.sql", postgreSqlWarning);
            Assert.Contains("has no @AcknowledgeUnpublishedRows parameter", RetirementUtilityCheck.GetWarning(new(RetirementUtilityState.Old, []), SqlServer));
            Assert.Contains("no VIEW DEFINITION right on schema dbo", RetirementUtilityCheck.GetWarning(new(RetirementUtilityState.CouldNotCheck, []), SqlServer));
        }

        // An index's key columns as the catalog query returns them, one row per column, in its key's order.
        static IEnumerable<SeekIndexCheck.CatalogIndexColumn> Index(string table, int indexId, string name, string[] keyColumns, int type = 2, bool disabled = false, bool hypothetical = false, bool filtered = false) =>
            keyColumns.Select((column, at) => new SeekIndexCheck.CatalogIndexColumn
            {
                TableName = table, IndexId = indexId, IndexName = name, IndexType = type, IsDisabled = disabled, IsHypothetical = hypothetical, HasFilter = filtered, KeyOrdinal = at + 1, ColumnName = column,
            });

        // The five tables' indexes as the cumulative script creates them, but those on the named tables.
        static List<SeekIndexCheck.CatalogIndexColumn> InstalledIndexesExcept(params string[] tables)
        {
            var rows = new List<SeekIndexCheck.CatalogIndexColumn>();
            foreach (var table in new[] { "LogRecords2", "StatusData2", "FaultData2" }.Except(tables))
            {
                rows.AddRange(Index(table, 1, $"PK_{table}", ["id", "DateTime"], type: 1));
                rows.AddRange(Index(table, 2, $"IX_{table}_DateTime", ["DateTime"]));
                rows.AddRange(Index(table, 3, $"IX_{table}_DeviceId_DateTime", ["DeviceId", "DateTime"]));
                rows.AddRange(Index(table, 4, $"UI_{table}_Id", ["id"]));
            }
            foreach (var table in new[] { "FaultDataLocations2", "StatusDataLocations2" }.Except(tables))
            {
                rows.AddRange(Index(table, 1, $"PK_{table}", ["id", "DateTime"], type: 1));
                rows.AddRange(Index(table, 2, $"IX_{table}_DateTime_DeviceId_Filtered", ["DateTime", "DeviceId"], filtered: true));
                rows.AddRange(Index(table, 3, $"IX_{table}_id_LongLatProcessed", ["id", "LongLatProcessed"]));
                rows.AddRange(Index(table, 4, $"IX_{table}_LongLatProcessed_DateTime_id", ["LongLatProcessed", "DateTime", "id"]));
                rows.AddRange(Index(table, 5, $"UI_{table}_Id", ["id"]));
            }
            return rows;
        }

        // LogRecords2's indexes but its (DeviceId, DateTime) one.
        static IEnumerable<SeekIndexCheck.CatalogIndexColumn> LogRecordsWithoutItsDeviceIndex() =>
            Index("LogRecords2", 1, "PK_LogRecords2", ["id", "DateTime"], type: 1)
                .Concat(Index("LogRecords2", 2, "IX_LogRecords2_DateTime", ["DateTime"]))
                .Concat(Index("LogRecords2", 4, "UI_LogRecords2_Id", ["id"]));

        static IReadOnlyList<string> SeekIndexWarnings(IEnumerable<SeekIndexCheck.CatalogIndexColumn> rows) => SeekIndexCheck.FindWarnings(SeekIndexCheck.Requirements, rows.ToList());

        static string SeekIndexRefusal(string table, string index) => $"SQL Server can't run the publisher's reads of [dbo].[{table}] (error 8622): the table lacks an index they seek through. The adapter's scripts create one, {index}; create it again, or rebuild it if it's disabled.";

        const string LogRecordsWarning = "The table [dbo].[LogRecords2] has no enabled, unfiltered rowstore index whose key starts with DeviceId, DateTime, in that order. The publisher's reads of it that seek through one run, but more slowly. The adapter's scripts create one, IX_LogRecords2_DeviceId_DateTime; create it again, or rebuild it if it's disabled.";
        const string StatusDataLocationsWarning = "The table [dbo].[StatusDataLocations2] has no enabled, unfiltered rowstore index whose key starts with LongLatProcessed, DateTime, in that order. The publisher's reads of it that seek through one run, but more slowly. The adapter's scripts create one, IX_StatusDataLocations2_LongLatProcessed_DateTime_id; create it again, or rebuild it if it's disabled.";

        /// <summary>
        /// The database's side of the seek-index check: the probes of the named tables can't run, as SQL Server's error
        /// 8622 says; the catalog holds the given index columns.
        /// </summary>
        sealed class SeekIndexDatabase(IEnumerable<SeekIndexCheck.CatalogIndexColumn> columns, params string[] tablesThatCantRun) : SeekIndexCheck.ISeekIndexDatabase
        {
            /// <summary>The table each probe read, in order.</summary>
            public List<string> Probed { get; } = [];

            public int CatalogReads { get; private set; }

            public Task<bool> CanRunAsync(AdapterReadCommand probe, CancellationToken cancellationToken)
            {
                var table = SeekIndexCheck.Requirements.Single(requirement => probe.Text.Contains($"[dbo].[{requirement.TableName}] AS x", StringComparison.Ordinal)).TableName;
                Probed.Add(table);
                return Task.FromResult(tablesThatCantRun.Contains(table) == false);
            }

            public Task<IReadOnlyList<SeekIndexCheck.CatalogIndexColumn>> ReadIndexColumnsAsync(IReadOnlyList<string> tableNames, CancellationToken cancellationToken)
            {
                CatalogReads++;
                Assert.Equal(SeekIndexCheck.Requirements.Select(requirement => requirement.TableName), tableNames);
                return Task.FromResult<IReadOnlyList<SeekIndexCheck.CatalogIndexColumn>>(columns.ToList());
            }
        }

        [Fact]
        public void SeekIndexes_AreTheDeviceFeedsAndTheLocationTables()
        {
            Assert.Equal(
            [
                ("LogRecords2", ReadShape.DeviceRanges, "DeviceId, DateTime", "IX_LogRecords2_DeviceId_DateTime"),
                ("StatusData2", ReadShape.DeviceRanges, "DeviceId, DateTime", "IX_StatusData2_DeviceId_DateTime"),
                ("FaultData2", ReadShape.DeviceRanges, "DeviceId, DateTime", "IX_FaultData2_DeviceId_DateTime"),
                ("FaultDataLocations2", ReadShape.Location, "LongLatProcessed, DateTime", "IX_FaultDataLocations2_LongLatProcessed_DateTime_id"),
                ("StatusDataLocations2", ReadShape.Location, "LongLatProcessed, DateTime", "IX_StatusDataLocations2_LongLatProcessed_DateTime_id"),
            ], SeekIndexCheck.Requirements.Select(requirement => (requirement.TableName, requirement.Shape, string.Join(", ", requirement.LeadingColumns), requirement.InstalledIndexName)));
        }

        [Fact]
        public void SeekIndexes_TheProbesAreTheHintedReadsOverEmptyLists()
        {
            // The text the reads build, whatever the values, behind a comment that keeps the probe's cached plan apart.
            var time = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            foreach (var requirement in SeekIndexCheck.Requirements)
            {
                var table = TableDeclarations.All.Single(declaration => declaration.TableName == requirement.TableName);
                var probes = SeekIndexCheck.ProbeCommands(requirement);
                if (requirement.Shape == ReadShape.DeviceRanges)
                {
                    var probe = Assert.Single(probes);
                    Assert.Equal(SeekIndexCheck.ProbeMarker + AdapterReadSql.Build(ReadStatement.ForDeviceRanges(table, [], new StampRange(time, time)), SqlServer).Text, probe.Text);
                    Assert.Equal("[]", probe.Parameters.Get<string>("ranges"));
                }
                else
                {
                    Assert.Equal(2, probes.Count);
                    Assert.Equal(SeekIndexCheck.ProbeMarker + AdapterReadSql.Build(ReadStatement.ForLocation(table, KeyRange.Closed(time, time), []), SqlServer).Text, probes[0].Text);
                    Assert.Equal(SeekIndexCheck.ProbeMarker + AdapterReadSql.BuildCount(new LocationCountStatement(table, KeyRange.Closed(time, time), []), SqlServer).Text, probes[1].Text);
                    Assert.All(probes, probe => Assert.Equal("[]", probe.Parameters.Get<string>("stamps")));
                }
                Assert.All(probes, probe => Assert.Contains($"[dbo].[{requirement.TableName}] AS x WITH (FORCESEEK)", probe.Text, StringComparison.Ordinal));
            }
        }

        [Fact]
        public void SeekIndexes_TheProbesAreTheStatementsTheReadPlannerBuilds()
        {
            // A device feed's device-range read, planned from a batch whose device range lies before its window, and a
            // location table's read and count, planned from an intent: each a first read, as the probe is, with no resume.
            var stamp = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            var keyMax = new DateTime(2024, 5, 6, 11, 0, 0, DateTimeKind.Utc);
            foreach (var requirement in SeekIndexCheck.Requirements)
            {
                var table = TableDeclarations.All.Single(declaration => declaration.TableName == requirement.TableName);
                var stream = GcapStreamCatalog.GetByTableName(requirement.TableName);
                var probes = SeekIndexCheck.ProbeCommands(requirement);
                Assert.All(probes, probe => Assert.StartsWith(SeekIndexCheck.ProbeMarker, probe.Text, StringComparison.Ordinal));
                var probeTexts = probes.Select(probe => probe.Text[SeekIndexCheck.ProbeMarker.Length..]).ToList();
                if (requirement.Shape == ReadShape.DeviceRanges)
                {
                    var locator = GcapLocator.ForDeviceRanges([new GcapDeviceRange(3, keyMax.AddHours(-2), keyMax.AddHours(-2).AddMinutes(30))]);
                    var batch = new ManifestEntry(1, table.TableName, stream.ServiceId, GcapManifestEntry.BatchEntryKind, null, 2, stamp, stamp, null, null, keyMax.AddHours(-2), keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), stamp);
                    var read = Assert.Single(ReadPlanner.PlanInsertOnlyFeed(table, stream, [batch]).Statements, statement => statement.Shape == ReadShape.DeviceRanges);
                    Assert.Equal([AdapterReadSql.Build(read, SqlServer).Text], probeTexts);
                }
                else
                {
                    var intent = new ManifestEntry(1, table.TableName, stream.ServiceId, GcapManifestEntry.LocationIntentEntryKind, null, 2, stamp, stamp, null, null, keyMax.AddMinutes(-30), keyMax, GcapLocator.None.Kind, GcapLocatorCodec.Encode(GcapLocator.None), stamp);
                    var read = Assert.Single(ReadPlanner.PlanLocation(table, [intent]).Statements);
                    var count = Assert.Single(ReadPlanner.PlanLocationCounts(table, [intent]));
                    Assert.Equal([AdapterReadSql.Build(read, SqlServer).Text, AdapterReadSql.BuildCount(count, SqlServer).Text], probeTexts);
                }
            }
        }

        [Fact]
        public void SeekIndexes_AProbeWaitsAsLongAsTheReadsDo()
        {
            var probe = SeekIndexCheck.ProbeCommands(SeekIndexCheck.Requirements[0])[0];
            var definition = SeekIndexCheck.ProbeDefinition(probe, null, TestContext.Current.CancellationToken);
            Assert.Equal(300, AdapterReadLimits.Default.StatementTimeoutSeconds);
            Assert.Equal(AdapterReadLimits.Default.StatementTimeoutSeconds, definition.CommandTimeout);
            Assert.Equal(probe.Text, definition.CommandText);
            Assert.Same(probe.Parameters, definition.Parameters);
        }

        [Fact]
        public async Task SeekIndexes_AReadThatCantRunRefusesNamingTheTable_AndTheCatalogIsNotRead()
        {
            var database = new SeekIndexDatabase(InstalledIndexesExcept("StatusDataLocations2"), "StatusDataLocations2");
            var findings = await SeekIndexCheck.CheckAsync(database, TestContext.Current.CancellationToken);
            Assert.Equal([SeekIndexRefusal("StatusDataLocations2", "IX_StatusDataLocations2_LongLatProcessed_DateTime_id")], findings.Refusals);
            Assert.Empty(findings.Warnings);
            Assert.Equal(0, database.CatalogReads);
        }

        [Fact]
        public async Task SeekIndexes_EachTableWhoseReadsCantRunIsNamed_AndTheOthersAreStillProbed()
        {
            var database = new SeekIndexDatabase(InstalledIndexesExcept(), "LogRecords2", "FaultDataLocations2");
            var findings = await SeekIndexCheck.CheckAsync(database, TestContext.Current.CancellationToken);
            Assert.Equal(
            [
                SeekIndexRefusal("LogRecords2", "IX_LogRecords2_DeviceId_DateTime"),
                SeekIndexRefusal("FaultDataLocations2", "IX_FaultDataLocations2_LongLatProcessed_DateTime_id"),
            ], findings.Refusals);
            Assert.Empty(findings.Warnings);
            // A location table's count isn't probed once its read can't run.
            Assert.Equal(["LogRecords2", "StatusData2", "FaultData2", "FaultDataLocations2", "StatusDataLocations2", "StatusDataLocations2"], database.Probed);
        }

        [Fact]
        public async Task SeekIndexes_WhenEveryReadRunsAMissingIndexWarns()
        {
            var database = new SeekIndexDatabase(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex()));
            var findings = await SeekIndexCheck.CheckAsync(database, TestContext.Current.CancellationToken);
            Assert.Empty(findings.Refusals);
            Assert.Equal([LogRecordsWarning], findings.Warnings);
            Assert.Equal(1, database.CatalogReads);
            Assert.Equal(["LogRecords2", "StatusData2", "FaultData2", "FaultDataLocations2", "FaultDataLocations2", "StatusDataLocations2", "StatusDataLocations2"], database.Probed);
        }

        [Fact]
        public async Task SeekIndexes_WhenEveryReadRunsAndEveryIndexIsThere_NothingIsFound()
        {
            var findings = await SeekIndexCheck.CheckAsync(new SeekIndexDatabase(InstalledIndexesExcept()), TestContext.Current.CancellationToken);
            Assert.Empty(findings.Refusals);
            Assert.Empty(findings.Warnings);
        }

        [Fact]
        public async Task SeekIndexes_AnyOtherFailureOfAProbeIsThrown()
        {
            var failure = new InvalidOperationException("The connection broke.");
            var database = new FailingSeekIndexDatabase(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => SeekIndexCheck.CheckAsync(database, TestContext.Current.CancellationToken)));
        }

        sealed class FailingSeekIndexDatabase(Exception failure) : SeekIndexCheck.ISeekIndexDatabase
        {
            public Task<bool> CanRunAsync(AdapterReadCommand probe, CancellationToken cancellationToken) => Task.FromException<bool>(failure);

            public Task<IReadOnlyList<SeekIndexCheck.CatalogIndexColumn>> ReadIndexColumnsAsync(IReadOnlyList<string> tableNames, CancellationToken cancellationToken) => throw new InvalidOperationException("Not reached.");
        }

        [Fact]
        public void SeekIndexWarnings_ADisabledHypotheticalFilteredOrColumnstoreIndexDoesNotServe()
        {
            Assert.Equal([StatusDataLocationsWarning], SeekIndexWarnings(InstalledIndexesExcept("StatusDataLocations2")
                .Concat(Index("StatusDataLocations2", 4, "IX_StatusDataLocations2_LongLatProcessed_DateTime_id", ["LongLatProcessed", "DateTime", "id"], disabled: true))));
            Assert.Equal([StatusDataLocationsWarning], SeekIndexWarnings(InstalledIndexesExcept("StatusDataLocations2")
                .Concat(Index("StatusDataLocations2", 4, "_dta_index_StatusDataLocations2", ["LongLatProcessed", "DateTime", "id"], hypothetical: true))));
            Assert.Equal([LogRecordsWarning], SeekIndexWarnings(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "IX_LogRecords2_DeviceId_DateTime", ["DeviceId", "DateTime"], filtered: true))));
            Assert.Equal([LogRecordsWarning], SeekIndexWarnings(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "NCCI_LogRecords2", ["DeviceId", "DateTime"], type: 6))));
        }

        [Fact]
        public void SeekIndexWarnings_TheColumnsMustLead()
        {
            // The device column after another, the device column alone or before another, and a location table's columns
            // in another order or too few of them: a seek on the device alone reads the device's every row in the partitions
            // a range touches.
            Assert.Equal([LogRecordsWarning], SeekIndexWarnings(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "IX_LogRecords2_DateTime_DeviceId", ["DateTime", "DeviceId"]))));
            Assert.Equal([LogRecordsWarning], SeekIndexWarnings(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "IX_LogRecords2_DeviceId", ["DeviceId"]))));
            Assert.Equal([LogRecordsWarning], SeekIndexWarnings(InstalledIndexesExcept("LogRecords2").Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "IX_LogRecords2_DeviceId_id", ["DeviceId", "id", "DateTime"]))));
            Assert.Equal([StatusDataLocationsWarning], SeekIndexWarnings(InstalledIndexesExcept("StatusDataLocations2")
                .Concat(Index("StatusDataLocations2", 4, "IX_StatusDataLocations2_LongLatProcessed_id_DateTime", ["LongLatProcessed", "id", "DateTime"]))));
            Assert.Equal([StatusDataLocationsWarning], SeekIndexWarnings(InstalledIndexesExcept("StatusDataLocations2")
                .Concat(Index("StatusDataLocations2", 4, "IX_StatusDataLocations2_LongLatProcessed", ["LongLatProcessed"]))));
        }

        [Fact]
        public void SeekIndexWarnings_AnIndexOnTheLeadingColumnsServesWhateverItsNameOrItsOtherColumns()
        {
            // The adapter's indexes gone, a DBA's in their place: the device columns, alone and with id after them, the
            // location columns without id, a clustered one with more columns after them, and a disabled copy of the adapter's
            // beside one.
            Assert.Empty(SeekIndexWarnings(InstalledIndexesExcept("LogRecords2", "StatusData2", "FaultDataLocations2", "StatusDataLocations2")
                .Concat(LogRecordsWithoutItsDeviceIndex())
                .Concat(Index("LogRecords2", 3, "IX_LogRecords2_DeviceId_DateTime", ["DeviceId", "DateTime"], disabled: true))
                .Concat(Index("LogRecords2", 7, "IX_dba_LogRecords2_device", ["DeviceId", "DateTime"]))
                .Concat(Index("StatusData2", 7, "IX_dba_StatusData2_device", ["DeviceId", "DateTime", "id"]))
                .Concat(Index("FaultDataLocations2", 7, "IX_dba_FaultDataLocations2", ["LongLatProcessed", "DateTime"]))
                .Concat(Index("StatusDataLocations2", 1, "CX_dba_StatusDataLocations2", ["LongLatProcessed", "DateTime", "id", "DeviceId"], type: 1))));
        }

        [Fact]
        public async Task SeekIndexes_OnPostgreSqlNothingIsChecked()
        {
            // No connection: PostgreSQL has no hints, so the check neither probes nor reads the catalog.
            Assert.Same(SeekIndexFindings.None, await SeekIndexCheck.CheckAsync(null, null, PostgreSql, TestContext.Current.CancellationToken));
        }

        sealed class Validator(Exception failure = null) : IDatabaseValidator, IGcapDatabaseValidator
        {
            public int Calls { get; private set; }

            public void ValidateDatabaseVersion()
            {
                Calls++;
                if (failure != null)
                {
                    throw failure;
                }
            }
        }

        [Fact]
        public void DatabaseVersionCheck_RefusesWithTheValidatorsReasonAndChecksTheAdapterFirst()
        {
            DatabaseVersionCheck.Check(new Validator(), new Validator());

            var gcapValidator = new Validator();
            var adapterRefusal = Assert.Throws<StartupRefusedException>(() => DatabaseVersionCheck.Check(new Validator(new Exception("The middleware database version is '5.2.0.0', but the required version is '5.3.0.0'.")), gcapValidator));
            Assert.Equal("The adapter database's version couldn't be confirmed: The middleware database version is '5.2.0.0', but the required version is '5.3.0.0'.", adapterRefusal.Message);
            Assert.Equal(0, gcapValidator.Calls);

            var gcapRefusal = Assert.Throws<StartupRefusedException>(() => DatabaseVersionCheck.Check(new Validator(), new Validator(new Exception("The 'gcap.MiddlewareVersionInfo' table could not be read.", new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.", new TimeoutException("timed out"))))));
            Assert.Equal("The gcap schema's version couldn't be confirmed: The 'gcap.MiddlewareVersionInfo' table could not be read. (cause: timed out)", gcapRefusal.Message);
        }

        [Fact]
        public void LockTimeout_IsThirtySecondsOnEachEngine()
        {
            Assert.Equal("SET LOCAL lock_timeout = '30s';", PublisherConnections.GetLockTimeoutSql(PostgreSql));
            Assert.Equal("SET LOCK_TIMEOUT 30000;", PublisherConnections.GetLockTimeoutSql(SqlServer));
        }
    }
}
