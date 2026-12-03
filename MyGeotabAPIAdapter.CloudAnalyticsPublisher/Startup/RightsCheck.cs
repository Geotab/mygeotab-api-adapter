using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.Database;
using System.Data.Common;
using System.Text;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// What a <see cref="RequiredRight"/> is a right on.
    /// </summary>
    public enum RightObjectKind
    {
        /// <summary>
        /// A table (or view).
        /// </summary>
        Table,

        /// <summary>
        /// A schema; the right's table name is null.
        /// </summary>
        Schema,

        /// <summary>
        /// The identity sequence of the table's id column (PostgreSQL only).
        /// </summary>
        Sequence,
    }

    /// <summary>
    /// A right the publisher's login needs: a privilege on a table, on a schema (<see cref="TableName"/> null), or on a
    /// table's identity sequence.
    /// </summary>
    public sealed record RequiredRight(string Schema, string? TableName, string Privilege, RightObjectKind Kind = RightObjectKind.Table)
    {
        /// <summary>
        /// The object, quoted as the engine writes it.
        /// </summary>
        public string Describe(DataAccessProviderType providerType)
        {
            if (Kind == RightObjectKind.Schema || TableName == null)
            {
                return $"schema {Schema}";
            }
            var table = providerType == DataAccessProviderType.PostgreSQL ? $"{Schema}.\"{TableName}\"" : $"[{Schema}].[{TableName}]";
            return Kind == RightObjectKind.Sequence ? $"identity sequence of {table}" : table;
        }
    }

    /// <summary>
    /// Start-up step 3: checks every right the publisher's login needs, and names each one missing; then checks the
    /// rights it must not have, and names each one held. It reads the adapter's tables, and only reads them: the 29 it
    /// publishes and the four it consults. In gcap, which the adapter's login owns, it has row rights on its own tables
    /// and nothing more: no right to change an object there, or to run the reset routine, which runs with its owner's
    /// rights. A missing table is named too, since the login can't have a right on it.
    /// </summary>
    public static class RightsCheck
    {
        /// <summary>
        /// The adapter's tables the publisher reads besides those it publishes.
        /// </summary>
        internal static readonly string[] ConsultedAdapterTables = ["MiddlewareVersionInfo2", "OServiceTracking2", "MyGeotabVersionInfo2", "DBPartitionInfo2"];

        /// <summary>
        /// The publisher's rights on each gcap table, from its statements; the same on both engines. The schema scripts
        /// grant exactly these.
        /// </summary>
        internal static readonly (string TableName, string[] Privileges)[] GcapTableRights =
        [
            (GcapDatabaseObjectNames.MiddlewareVersionInfoTableName, ["SELECT"]),
            (GcapDatabaseObjectNames.PublisherInstanceTableName, ["SELECT", "UPDATE"]),
            (GcapDatabaseObjectNames.BatchManifestTableName, ["SELECT", "DELETE"]),
            (GcapDatabaseObjectNames.PurgeSummaryTableName, ["SELECT", "DELETE"]),
            (GcapDatabaseObjectNames.WriterStatusTableName, ["SELECT", "DELETE"]),
            (GcapDatabaseObjectNames.MaintenanceRequestTableName, ["SELECT"]),
            (GcapDatabaseObjectNames.PublisherLeaseTableName, ["SELECT", "UPDATE"]),
            (GcapDatabaseObjectNames.StreamProgressTableName, ["SELECT", "INSERT", "UPDATE"]),
            (GcapDatabaseObjectNames.PublishedTableTableName, ["SELECT", "INSERT", "UPDATE"]),
            (GcapDatabaseObjectNames.ExportRunTableName, ["SELECT", "INSERT", "UPDATE"]),
            (GcapDatabaseObjectNames.PendingCycleTableName, ["SELECT", "INSERT", "DELETE"]),
            (GcapDatabaseObjectNames.PendingFileTableName, ["SELECT", "INSERT", "UPDATE", "DELETE"]),
            (GcapDatabaseObjectNames.WriterGapTableName, ["SELECT", "DELETE"]),
        ];

        /// <summary>
        /// Returns every right the publisher needs on <paramref name="providerType"/>, in a fixed order.
        /// </summary>
        public static IReadOnlyList<RequiredRight> GetRequiredRights(DataAccessProviderType providerType)
        {
            var postgreSql = providerType == DataAccessProviderType.PostgreSQL;
            var adapterSchema = postgreSql ? "public" : "dbo";
            var rights = new List<RequiredRight>();
            if (postgreSql)
            {
                rights.Add(new RequiredRight(adapterSchema, null, "USAGE", RightObjectKind.Schema));
                rights.Add(new RequiredRight(GcapDatabaseObjectNames.SchemaName, null, "USAGE", RightObjectKind.Schema));
            }
            foreach (var tableName in AdapterTablesRead())
            {
                rights.Add(new RequiredRight(adapterSchema, tableName, "SELECT"));
            }
            foreach (var (tableName, privileges) in GcapTableRights)
            {
                foreach (var privilege in privileges)
                {
                    rights.Add(new RequiredRight(GcapDatabaseObjectNames.SchemaName, tableName, privilege));
                }
                // The manifest's purge reads its sequence's last value (pg_sequence_last_value).
                if (postgreSql && tableName == GcapDatabaseObjectNames.BatchManifestTableName)
                {
                    rights.Add(new RequiredRight(GcapDatabaseObjectNames.SchemaName, tableName, "SELECT", RightObjectKind.Sequence));
                }
            }
            return rights;
        }

        /// <summary>
        /// Checks the rights of the connection's current login (or role), and returns a problem for each one missing; empty
        /// when every right is held.
        /// </summary>
        public static async Task<IReadOnlyList<string>> CheckAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            var rights = GetRequiredRights(providerType);
            var results = (await connection.QueryAsync<RightResult>(new CommandDefinition(GetCheckSql(providerType, rights), null, transaction, cancellationToken: cancellationToken))).ToList();
            return FindProblems(providerType, rights, results);
        }

        /// <summary>
        /// The result for one right: <see cref="Granted"/> is 1, 0, or null when the object doesn't exist (or, on SQL Server,
        /// isn't visible to the login).
        /// </summary>
        internal sealed class RightResult
        {
            public int Ordinal { get; set; }
            public int? Granted { get; set; }
        }

        /// <summary>
        /// Returns the statement that checks <paramref name="rights"/>, one row per right: its ordinal and whether it's held.
        /// </summary>
        internal static string GetCheckSql(DataAccessProviderType providerType, IReadOnlyList<RequiredRight> rights)
        {
            var values = new StringBuilder();
            for (var ordinal = 0; ordinal < rights.Count; ordinal++)
            {
                var right = rights[ordinal];
                if (ordinal > 0)
                {
                    values.Append(", ");
                }
                if (providerType == DataAccessProviderType.PostgreSQL)
                {
                    var kind = right.Kind switch
                    {
                        RightObjectKind.Schema => "schema",
                        RightObjectKind.Sequence => "sequence",
                        _ => "table"
                    };
                    var qualified = right.Kind == RightObjectKind.Schema || right.TableName == null
                        ? "NULL"
                        : Literal($"{right.Schema}.\"{right.TableName}\"");
                    values.Append($"({ordinal}, '{kind}', {Literal(right.Schema)}, {qualified}, {Literal(right.Privilege)})");
                }
                else
                {
                    values.Append($"({ordinal}, N{Literal(right.Describe(providerType))}, N{Literal(right.Privilege)})");
                }
            }
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT v.\"Ordinal\", CASE v.\"Kind\" " +
                    "WHEN 'schema' THEN (CASE WHEN n.oid IS NULL THEN NULL WHEN pg_catalog.has_schema_privilege(n.oid, v.\"Privilege\") THEN 1 ELSE 0 END) " +
                    // An identity sequence: the id column's.
                    "WHEN 'sequence' THEN (CASE WHEN pg_catalog.to_regclass(v.\"Qualified\") IS NULL THEN NULL WHEN pg_catalog.pg_get_serial_sequence(v.\"Qualified\", 'id') IS NULL THEN NULL " +
                    "WHEN pg_catalog.has_sequence_privilege(pg_catalog.pg_get_serial_sequence(v.\"Qualified\", 'id'), v.\"Privilege\") THEN 1 ELSE 0 END) " +
                    "ELSE (CASE WHEN pg_catalog.to_regclass(v.\"Qualified\") IS NULL THEN NULL WHEN pg_catalog.has_table_privilege(pg_catalog.to_regclass(v.\"Qualified\"), v.\"Privilege\") THEN 1 ELSE 0 END) END AS \"Granted\" " +
                    $"FROM (VALUES {values}) AS v(\"Ordinal\", \"Kind\", \"Schema\", \"Qualified\", \"Privilege\") " +
                    "LEFT JOIN pg_catalog.pg_namespace n ON n.nspname = v.\"Schema\" ORDER BY v.\"Ordinal\";",
                DataAccessProviderType.SQLServer =>
                    "SELECT v.[Ordinal], HAS_PERMS_BY_NAME(v.[Securable], N'OBJECT', v.[Privilege]) AS [Granted] " +
                    $"FROM (VALUES {values}) AS v([Ordinal], [Securable], [Privilege]) ORDER BY v.[Ordinal];",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns a problem for each right not held.
        /// </summary>
        internal static IReadOnlyList<string> FindProblems(DataAccessProviderType providerType, IReadOnlyList<RequiredRight> rights, IReadOnlyList<RightResult> results)
        {
            var resultsByOrdinal = results.ToDictionary(result => result.Ordinal);
            var problems = new List<string>();
            for (var ordinal = 0; ordinal < rights.Count; ordinal++)
            {
                var right = rights[ordinal];
                resultsByOrdinal.TryGetValue(ordinal, out var result);
                if (result?.Granted == 1)
                {
                    continue;
                }
                var described = right.Describe(providerType);
                var subject = right.Kind == RightObjectKind.Table && right.TableName != null ? $"table {described}" : described;
                var target = right.Kind == RightObjectKind.Sequence ? $"the {described}" : described;
                problems.Add(result?.Granted == 0
                    ? $"The login has no {right.Privilege} right on {target}."
                    : providerType == DataAccessProviderType.PostgreSQL
                        ? $"The {subject} doesn't exist, so the login can't have the {right.Privilege} right it needs on it."
                        : $"The {subject} doesn't exist or isn't visible to the login, which needs the {right.Privilege} right on it.");
            }
            return problems;
        }

        /// <summary>
        /// Checks the rights the connection's current login (or role) must not have, and returns a problem for each one
        /// held; empty when it holds none. The rights on objects are checked against what the publisher is given, so
        /// any other is named. On PostgreSQL: a superuser; CREATEROLE; a member of any role but its own
        /// (pg_signal_backend, the adapter's role, a superuser role or one that reads or writes the server's files
        /// among them); the owner, or a member of the owner, of schema gcap or anything in it; CREATE on any schema but
        /// the system's, so on public too, where it could create a function or operator that the adapter's routines
        /// would find and run with the adapter's rights; in gcap, any right on a table, view or sequence beyond
        /// <see cref="GcapTableRights"/> and SELECT on the manifest's sequence; in every other schema but the system's,
        /// partitions included, any right on a table, view or sequence but SELECT, and SELECT too outside public, an
        /// extension's own relations apart; EXECUTE on any function outside pg_catalog that runs with its owner's
        /// rights; CREATE on the database; REPLICATION, CREATEDB or BYPASSRLS; the owner, or a member of the owner, of
        /// any other object in the database (a function, operator, type or schema planted outside gcap among them);
        /// default privileges that give it, PUBLIC or a role it's in any right on objects created later but SELECT on
        /// tables and sequences, EXECUTE on functions and USAGE on types for PUBLIC, PostgreSQL's own defaults, apart.
        /// On SQL Server: sysadmin or processadmin; ALTER ANY CONNECTION; the database's owner; a member of db_owner,
        /// db_ddladmin, db_securityadmin or db_datawriter; ALTER, CONTROL or TAKE OWNERSHIP on schema gcap; in gcap,
        /// any right on an object beyond <see cref="GcapTableRights"/>, and EXECUTE on any; any right on the database
        /// but CONNECT and the two metadata rights every user holds through public (VIEW ANY COLUMN ENCRYPTION KEY
        /// DEFINITION and VIEW ANY COLUMN MASTER KEY DEFINITION); any right on an object of dbo, or on the schema, but
        /// SELECT and VIEW DEFINITION, so EXECUTE on the adapter's procedures, which write its tables through ownership
        /// chaining, is named; IMPERSONATE on any user; any right on the server but CONNECT SQL and VIEW ANY DATABASE,
        /// the two a login holds through the server role public; a member of any other fixed server role; IMPERSONATE,
        /// CONTROL or ALTER on any other login; ALTER, CONTROL or TAKE OWNERSHIP on any database role or application
        /// role, or owning one; any right on a schema but dbo, gcap and the system's, or on an object in one, so
        /// EXECUTE on a procedure there, which writes the adapter's tables through ownership chaining when dbo owns
        /// that schema too, is named.
        /// </summary>
        public static async Task<IReadOnlyList<string>> FindExcessRightsAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            var hits = (await connection.QueryAsync<ExcessHit>(new CommandDefinition(GetExcessRightsSql(providerType), null, transaction, cancellationToken: cancellationToken))).ToList();
            return FindExcessProblems(providerType, hits);
        }

        /// <summary>
        /// A right the login must not have and holds: the check's ordinal and, for a check that names objects or
        /// rights, which one.
        /// </summary>
        internal sealed class ExcessHit
        {
            public int Ordinal { get; set; }
            public string? Detail { get; set; }
        }

        /// <summary>
        /// Returns the statement that finds the rights the login must not have: a row per hit, in the order of the
        /// checks, then by detail.
        /// </summary>
        internal static string GetExcessRightsSql(DataAccessProviderType providerType)
        {
            var postgreSql = providerType == DataAccessProviderType.PostgreSQL;
            // The publisher's rights in gcap, a row per table and right.
            var matrix = string.Join(", ", GcapTableRights.SelectMany(table => table.Privileges.Select(privilege => postgreSql
                ? $"({Literal(table.TableName)}, {Literal(privilege)})"
                : $"(N{Literal(table.TableName)}, N{Literal(privilege)})")));
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "WITH me AS (SELECT r.oid, r.rolsuper, r.rolcreaterole, r.rolreplication, r.rolcreatedb, r.rolbypassrls FROM pg_catalog.pg_roles AS r WHERE r.rolname = current_user), " +
                    // Every right a relation of any schema but the system's may carry, a sequence's apart, as the login
                    // holds it: directly, through PUBLIC or through a role, on a column too where the right has
                    // columns. MAINTAIN exists from PostgreSQL 17 on.
                    "privileges AS (SELECT * FROM (VALUES ('SELECT', false), ('INSERT', false), ('UPDATE', false), ('DELETE', false), ('TRUNCATE', false), ('REFERENCES', false), ('TRIGGER', false), ('MAINTAIN', false), ('SELECT', true), ('USAGE', true), ('UPDATE', true)) AS p (privilege, sequence)), " +
                    "held AS (SELECT c.oid, c.relnamespace, n.nspname, c.relname, c.relkind, p.privilege FROM pg_catalog.pg_class AS c " +
                    "INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace INNER JOIN privileges AS p ON p.sequence = (c.relkind = 'S') " +
                    "WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)' AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S') AND CASE " +
                    "WHEN c.relkind = 'S' THEN pg_catalog.has_sequence_privilege(c.oid, p.privilege) " +
                    "WHEN p.privilege = 'MAINTAIN' THEN CASE WHEN pg_catalog.current_setting('server_version_num')::integer >= 170000 THEN pg_catalog.has_table_privilege(c.oid, p.privilege) ELSE false END " +
                    "WHEN p.privilege IN ('SELECT', 'INSERT', 'UPDATE', 'REFERENCES') THEN pg_catalog.has_any_column_privilege(c.oid, p.privilege) " +
                    "ELSE pg_catalog.has_table_privilege(c.oid, p.privilege) END) " +
                    "SELECT h.\"Ordinal\", h.\"Detail\" FROM (" +
                    "SELECT 0 AS \"Ordinal\", CAST(NULL AS text) AS \"Detail\" FROM me WHERE me.rolsuper " +
                    "UNION ALL SELECT 1, NULL FROM me WHERE me.rolcreaterole " +
                    "UNION ALL SELECT 2, pg_catalog.quote_ident(r.rolname) FROM pg_catalog.pg_roles AS r CROSS JOIN me WHERE r.oid <> me.oid AND pg_catalog.pg_has_role(current_user, r.oid, 'MEMBER') " +
                    "UNION ALL SELECT 3, 'schema gcap' FROM pg_catalog.pg_namespace AS n WHERE n.nspname = 'gcap' AND pg_catalog.pg_has_role(current_user, n.nspowner, 'MEMBER') " +
                    "UNION ALL SELECT 3, 'gcap.' || pg_catalog.quote_ident(c.relname) FROM pg_catalog.pg_class AS c " +
                    "WHERE c.relnamespace = pg_catalog.to_regnamespace('gcap') AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S') AND pg_catalog.pg_has_role(current_user, c.relowner, 'MEMBER') " +
                    "UNION ALL SELECT 3, 'gcap.' || pg_catalog.quote_ident(f.proname) || '(' || pg_catalog.pg_get_function_identity_arguments(f.oid) || ')' FROM pg_catalog.pg_proc AS f " +
                    "WHERE f.pronamespace = pg_catalog.to_regnamespace('gcap') AND pg_catalog.pg_has_role(current_user, f.proowner, 'MEMBER') " +
                    "UNION ALL SELECT 4, pg_catalog.quote_ident(n.nspname) FROM pg_catalog.pg_namespace AS n " +
                    "WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(temp_|toast)' AND pg_catalog.has_schema_privilege(n.oid, 'CREATE') " +
                    "UNION ALL SELECT 5, held.privilege || ' right on ' || CASE WHEN held.relkind = 'S' THEN 'sequence ' ELSE '' END || 'gcap.' || pg_catalog.quote_ident(held.relname) FROM held " +
                    "WHERE held.relnamespace = pg_catalog.to_regnamespace('gcap') " +
                    $"AND NOT (held.relkind <> 'S' AND (held.relname, held.privilege) IN (VALUES {matrix})) " +
                    "AND NOT (held.relkind = 'S' AND held.privilege = 'SELECT' AND held.oid = pg_catalog.to_regclass(CASE WHEN pg_catalog.to_regclass('gcap.\"BatchManifest\"') IS NULL THEN NULL " +
                    "ELSE pg_catalog.pg_get_serial_sequence('gcap.\"BatchManifest\"', 'id') END)) " +
                    // Outside gcap: any right but SELECT, and SELECT too outside public. An extension's own relations
                    // apart: they carry the rights its script gives them, such as pg_stat_statements' SELECT for
                    // PUBLIC, wherever the extension is installed.
                    "UNION ALL SELECT 6, held.privilege || ' right on ' || CASE WHEN held.relkind = 'S' THEN 'sequence ' ELSE '' END || pg_catalog.quote_ident(held.nspname) || '.' || pg_catalog.quote_ident(held.relname) FROM held " +
                    "WHERE held.nspname <> 'gcap' AND (held.privilege <> 'SELECT' OR held.nspname <> 'public') " +
                    "AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend AS e WHERE e.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND e.objid = held.oid AND e.deptype = 'e') " +
                    "UNION ALL SELECT 7, pg_catalog.quote_ident(n.nspname) || '.' || pg_catalog.quote_ident(f.proname) || '(' || pg_catalog.pg_get_function_identity_arguments(f.oid) || ')' " +
                    "FROM pg_catalog.pg_proc AS f INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = f.pronamespace " +
                    "WHERE f.prosecdef AND n.nspname <> 'pg_catalog' AND pg_catalog.has_function_privilege(f.oid, 'EXECUTE') " +
                    "UNION ALL SELECT 8, NULL WHERE pg_catalog.has_database_privilege(pg_catalog.current_database(), 'CREATE') " +
                    "UNION ALL SELECT 9, NULL FROM me WHERE me.rolreplication " +
                    "UNION ALL SELECT 10, NULL FROM me WHERE me.rolcreatedb " +
                    "UNION ALL SELECT 11, NULL FROM me WHERE me.rolbypassrls " +
                    // Every other object in the database the login, or a role it's in, owns: its owner rows in
                    // pg_shdepend. Those in gcap are check 3's.
                    "UNION ALL SELECT 12, pg_catalog.pg_describe_object(d.classid, d.objid, d.objsubid) FROM pg_catalog.pg_shdepend AS d " +
                    "WHERE d.dbid = (SELECT db.oid FROM pg_catalog.pg_database AS db WHERE db.datname = pg_catalog.current_database()) AND d.deptype = 'o' AND pg_catalog.pg_has_role(current_user, d.refobjid, 'MEMBER') " +
                    "AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace AS n WHERE d.classid = 'pg_catalog.pg_namespace'::pg_catalog.regclass AND n.oid = d.objid AND n.nspname = 'gcap') " +
                    "AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class AS c WHERE d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND c.oid = d.objid AND c.relnamespace = pg_catalog.to_regnamespace('gcap') AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')) " +
                    "AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc AS f WHERE d.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass AND f.oid = d.objid AND f.pronamespace = pg_catalog.to_regnamespace('gcap')) " +
                    // Default privileges that give the login, PUBLIC or a role it's in a right on objects created
                    // later: any but SELECT on tables and sequences, EXECUTE on functions and USAGE on types for
                    // PUBLIC, PostgreSQL's own defaults, apart.
                    "UNION ALL SELECT 13, x.privilege_type || ' right on ' || CASE a.defaclobjtype WHEN 'r' THEN 'tables' WHEN 'S' THEN 'sequences' WHEN 'f' THEN 'functions' WHEN 'T' THEN 'types' WHEN 'n' THEN 'schemas' ELSE 'objects' END " +
                    "|| ' that ' || pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(a.defaclrole)) || ' creates' || CASE WHEN a.defaclnamespace = 0 THEN '' ELSE ' in schema ' || pg_catalog.quote_ident(n.nspname) END " +
                    "|| ' (granted to ' || CASE WHEN x.grantee = 0 THEN 'PUBLIC' ELSE pg_catalog.quote_ident(pg_catalog.pg_get_userbyid(x.grantee)) END || ')' " +
                    "FROM pg_catalog.pg_default_acl AS a LEFT JOIN pg_catalog.pg_namespace AS n ON n.oid = a.defaclnamespace CROSS JOIN LATERAL pg_catalog.aclexplode(a.defaclacl) AS x " +
                    "WHERE (x.grantee = 0 OR pg_catalog.pg_has_role(current_user, x.grantee, 'MEMBER')) AND NOT (a.defaclobjtype IN ('r', 'S') AND x.privilege_type = 'SELECT') " +
                    "AND NOT (x.grantee = 0 AND ((a.defaclobjtype = 'f' AND x.privilege_type = 'EXECUTE') OR (a.defaclobjtype = 'T' AND x.privilege_type = 'USAGE')))" +
                    ") AS h ORDER BY h.\"Ordinal\", h.\"Detail\";",
                DataAccessProviderType.SQLServer =>
                    // Each right the login holds on each object of gcap and dbo, however it was given, in the
                    // database's collation.
                    "WITH gcapRights AS (SELECT o.[name], p.[permission_name] FROM sys.objects AS o " +
                    "CROSS APPLY (SELECT DISTINCT x.[permission_name] COLLATE DATABASE_DEFAULT AS [permission_name] FROM sys.fn_my_permissions(N'[gcap].' + QUOTENAME(o.[name]), N'OBJECT') AS x) AS p " +
                    "WHERE o.[schema_id] = SCHEMA_ID(N'gcap') AND o.[parent_object_id] = 0), " +
                    "dboRights AS (SELECT o.[name], p.[permission_name] FROM sys.objects AS o " +
                    "CROSS APPLY (SELECT DISTINCT x.[permission_name] COLLATE DATABASE_DEFAULT AS [permission_name] FROM sys.fn_my_permissions(N'[dbo].' + QUOTENAME(o.[name]), N'OBJECT') AS x) AS p " +
                    "WHERE o.[schema_id] = SCHEMA_ID(N'dbo') AND o.[parent_object_id] = 0), " +
                    // And on each object of every other schema but the system's.
                    "otherRights AS (SELECT SCHEMA_NAME(o.[schema_id]) AS [schema], o.[name], p.[permission_name] FROM sys.objects AS o " +
                    "CROSS APPLY (SELECT DISTINCT x.[permission_name] COLLATE DATABASE_DEFAULT AS [permission_name] FROM sys.fn_my_permissions(QUOTENAME(SCHEMA_NAME(o.[schema_id])) + N'.' + QUOTENAME(o.[name]), N'OBJECT') AS x) AS p " +
                    "WHERE SCHEMA_NAME(o.[schema_id]) NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA') AND o.[parent_object_id] = 0) " +
                    "SELECT h.[Ordinal], h.[Detail] FROM (" +
                    "SELECT 0 AS [Ordinal], CAST(NULL AS nvarchar(400)) AS [Detail] WHERE IS_SRVROLEMEMBER(N'sysadmin') = 1 " +
                    "UNION ALL SELECT 1, NULL WHERE IS_SRVROLEMEMBER(N'processadmin') = 1 " +
                    "UNION ALL SELECT 2, NULL WHERE HAS_PERMS_BY_NAME(NULL, N'SERVER', N'ALTER ANY CONNECTION') = 1 " +
                    "UNION ALL SELECT 3, NULL WHERE USER_NAME() = N'dbo' " +
                    "UNION ALL SELECT 4, r.[name] FROM (VALUES (N'db_owner'), (N'db_ddladmin'), (N'db_securityadmin'), (N'db_datawriter')) AS r ([name]) WHERE IS_ROLEMEMBER(r.[name]) = 1 " +
                    "UNION ALL SELECT 5, p.[permission] FROM (VALUES (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP')) AS p ([permission]) WHERE HAS_PERMS_BY_NAME(N'gcap', N'SCHEMA', p.[permission]) = 1 " +
                    "UNION ALL SELECT 6, g.[permission_name] + N' right on [gcap].' + QUOTENAME(g.[name]) FROM gcapRights AS g WHERE g.[permission_name] <> N'EXECUTE' " +
                    $"AND NOT EXISTS (SELECT 1 FROM (VALUES {matrix}) AS m ([name], [permission_name]) WHERE m.[name] = g.[name] AND m.[permission_name] = g.[permission_name]) " +
                    "UNION ALL SELECT 7, N'[gcap].' + QUOTENAME(g.[name]) FROM gcapRights AS g WHERE g.[permission_name] = N'EXECUTE' " +
                    "UNION ALL SELECT 8, x.[permission_name] COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, N'DATABASE') AS x " +
                    "WHERE x.[permission_name] NOT IN (N'CONNECT', N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION') " +
                    "UNION ALL SELECT 9, d.[permission_name] + N' right on [dbo].' + QUOTENAME(d.[name]) FROM dboRights AS d WHERE d.[permission_name] NOT IN (N'SELECT', N'VIEW DEFINITION') " +
                    "UNION ALL SELECT 10, x.[permission_name] COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(N'dbo', N'SCHEMA') AS x WHERE x.[permission_name] NOT IN (N'SELECT', N'VIEW DEFINITION') " +
                    // A user the login may impersonate, by the right's effect and by its grant to the login or a role
                    // it's in.
                    "UNION ALL SELECT DISTINCT 11, i.[name] FROM (" +
                    "SELECT u.[name] FROM sys.database_principals AS u WHERE u.[type] IN ('S', 'U', 'G', 'E', 'X', 'C', 'K') AND u.[principal_id] <> DATABASE_PRINCIPAL_ID() " +
                    "AND HAS_PERMS_BY_NAME(u.[name], N'USER', N'IMPERSONATE') = 1 " +
                    "UNION SELECT USER_NAME(p.[major_id]) FROM sys.database_permissions AS p WHERE p.[class] = 4 AND p.[permission_name] = N'IMPERSONATE' AND p.[state] IN ('G', 'W') " +
                    "AND (p.[grantee_principal_id] = DATABASE_PRINCIPAL_ID() OR IS_ROLEMEMBER(USER_NAME(p.[grantee_principal_id])) = 1)" +
                    ") AS i ([name]) " +
                    // On the server, any right but the two every login holds through the server role public (CONNECT
                    // SQL and VIEW ANY DATABASE, all a new login holds on SQL Server 2019); ALTER ANY CONNECTION is
                    // check 2's.
                    "UNION ALL SELECT 12, x.[permission_name] COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, N'SERVER') AS x " +
                    "WHERE x.[permission_name] NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE', N'ALTER ANY CONNECTION') " +
                    "UNION ALL SELECT 13, r.[name] COLLATE DATABASE_DEFAULT FROM sys.server_principals AS r " +
                    "WHERE r.[type] = 'R' AND r.[is_fixed_role] = 1 AND r.[name] NOT IN (N'sysadmin', N'processadmin') AND IS_SRVROLEMEMBER(r.[name]) = 1 " +
                    // A login it could act as, its own apart.
                    "UNION ALL SELECT 14, p.[permission] + N' right on the login ' + l.[name] COLLATE DATABASE_DEFAULT FROM sys.server_principals AS l " +
                    "CROSS JOIN (VALUES (N'IMPERSONATE'), (N'CONTROL'), (N'ALTER')) AS p ([permission]) " +
                    "WHERE l.[type] IN ('S', 'U', 'G') AND (SUSER_ID() IS NULL OR l.[principal_id] <> SUSER_ID()) AND HAS_PERMS_BY_NAME(l.[name], N'LOGIN', p.[permission]) = 1 " +
                    // Database roles and application roles: ALTER on an application role lets the login set its
                    // password, and so use its rights.
                    "UNION ALL SELECT 15, p.[permission] + CASE WHEN r.[type] = 'A' THEN N' right on the application role ' ELSE N' right on the database role ' END + r.[name] FROM sys.database_principals AS r " +
                    "CROSS JOIN (VALUES (N'ALTER'), (N'CONTROL'), (N'TAKE OWNERSHIP')) AS p ([permission]) " +
                    "WHERE r.[type] IN ('R', 'A') AND r.[name] <> N'public' AND HAS_PERMS_BY_NAME(r.[name], CASE WHEN r.[type] = 'A' THEN N'APPLICATION ROLE' ELSE N'ROLE' END, p.[permission]) = 1 " +
                    "UNION ALL SELECT 16, r.[name] FROM sys.database_principals AS r " +
                    "WHERE r.[type] IN ('R', 'A') AND (r.[owning_principal_id] = DATABASE_PRINCIPAL_ID() OR IS_ROLEMEMBER(USER_NAME(r.[owning_principal_id])) = 1) " +
                    "UNION ALL SELECT 17, x.[permission_name] COLLATE DATABASE_DEFAULT + N' right on schema ' + s.[name] FROM sys.schemas AS s " +
                    "CROSS APPLY sys.fn_my_permissions(QUOTENAME(s.[name]), N'SCHEMA') AS x WHERE s.[name] NOT IN (N'dbo', N'gcap', N'sys', N'INFORMATION_SCHEMA') " +
                    "UNION ALL SELECT 17, o.[permission_name] + N' right on ' + QUOTENAME(o.[schema]) + N'.' + QUOTENAME(o.[name]) FROM otherRights AS o" +
                    ") AS h ORDER BY h.[Ordinal], h.[Detail];",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns a problem for each hit, in the order given.
        /// </summary>
        internal static IReadOnlyList<string> FindExcessProblems(DataAccessProviderType providerType, IReadOnlyList<ExcessHit> hits)
        {
            return hits.Select(hit => providerType == DataAccessProviderType.PostgreSQL ? DescribePostgreSqlHit(hit) : DescribeSqlServerHit(hit)).ToList();
        }

        static string DescribePostgreSqlHit(ExcessHit hit) => hit.Ordinal switch
        {
            0 => "The login is a superuser.",
            1 => "The login has CREATEROLE, so on PostgreSQL 15 and earlier it could give itself the adapter's role.",
            2 => hit.Detail == "pg_signal_backend"
                ? "The login is a member of pg_signal_backend, so it could end the adapter's sessions."
                : $"The login is a member of the role {hit.Detail}, so it may use that role's rights.",
            3 => $"The login owns {hit.Detail}, or is a member of the role that owns it.",
            4 => $"The login has the CREATE right on schema {hit.Detail}, so it could create functions or operators there that run with the rights of whoever calls them.",
            5 or 6 => $"The login has the {hit.Detail}.",
            7 => $"The login has the EXECUTE right on {hit.Detail}, which runs with its owner's rights.",
            8 => "The login has the CREATE right on the database, so it could create schemas in it.",
            9 => "The login has REPLICATION, so it could create a replication slot that holds back the server's write-ahead log until its disk fills, or copy the whole server's data.",
            10 => "The login has CREATEDB, so it could create databases on the server.",
            11 => "The login has BYPASSRLS, so row-level security policies wouldn't apply to it.",
            12 => $"The login owns {hit.Detail}, or is a member of the role that owns it.",
            13 => $"Default privileges give the login the {hit.Detail}.",
            _ => $"The login has a right it must not have (check {hit.Ordinal}: {hit.Detail})."
        };

        static string DescribeSqlServerHit(ExcessHit hit) => hit.Ordinal switch
        {
            0 => "The login is a member of the server role sysadmin.",
            1 => "The login is a member of the server role processadmin, so it could end the adapter's sessions.",
            2 => "The login has the ALTER ANY CONNECTION right, so it could end the adapter's sessions.",
            3 => "The login is the database's owner (dbo).",
            4 => $"The login is a member of the database role {hit.Detail}.",
            5 => $"The login has the {hit.Detail} right on schema gcap.",
            6 or 9 => $"The login has the {hit.Detail}.",
            7 => $"The login has the EXECUTE right on {hit.Detail}, which runs with its owner's rights.",
            8 => $"The login has the {hit.Detail} right on the database.",
            10 => $"The login has the {hit.Detail} right on schema dbo.",
            11 => $"The login may impersonate the database user {hit.Detail}, and so use its rights.",
            12 => $"The login has the {hit.Detail} right on the server.",
            13 => $"The login is a member of the server role {hit.Detail}.",
            14 => $"The login has the {hit.Detail}, so it could act as that login.",
            15 => hit.Detail?.Contains(" right on the application role ", StringComparison.Ordinal) == true
                ? $"The login has the {hit.Detail}, so it could set the role's password and use its rights."
                : $"The login has the {hit.Detail}, so it could change the role's members or rights.",
            16 => $"The login owns the database role {hit.Detail}, or is a member of the role that owns it.",
            17 => $"The login has the {hit.Detail}.",
            _ => $"The login has a right it must not have (check {hit.Ordinal}: {hit.Detail})."
        };

        /// <summary>
        /// The adapter's tables the publisher reads: those it publishes, then those it consults.
        /// </summary>
        static IEnumerable<string> AdapterTablesRead() => PublishedTables.All.Select(table => table.TableName).Concat(ConsultedAdapterTables);

        static string Literal(string value) => $"'{value.Replace("'", "''")}'";
    }
}
