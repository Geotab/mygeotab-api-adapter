using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// gcap belongs to the adapter's principal (the PostgreSQL role geotabadapter_client; dbo on SQL Server), and the
    /// publisher's principal has row rights only. Run as the publisher (SET LOCAL ROLE; EXECUTE AS USER), each way to
    /// change gcap's objects, or to run code that others call, fails with a permission error and changes nothing: a
    /// trigger on the manifest, a column added to a table, the retirement view or the reset routine replaced, the reset
    /// routine run, a table dropped. Every attempt runs inside a transaction that's rolled back. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapOwnershipDatabaseTests
    {
        const string PublisherPrincipal = "geotabpublisher_client";

        // What an attempt could change: gcap's owners, the triggers on its tables, ExportRun's columns, the view's and
        // the reset routine's definitions, WriterGap's existence, and the mark the reset leaves.
        const string PostgreSqlFingerprint =
            "SELECT concat_ws('|', " +
            "(SELECT pg_catalog.pg_get_userbyid(n.nspowner) FROM pg_catalog.pg_namespace AS n WHERE n.nspname = 'gcap'), " +
            "(SELECT string_agg(c.relname || '=' || pg_catalog.pg_get_userbyid(c.relowner), ',' ORDER BY c.relname) FROM pg_catalog.pg_class AS c WHERE c.relnamespace = 'gcap'::regnamespace), " +
            "(SELECT count(*) FROM pg_catalog.pg_trigger AS t INNER JOIN pg_catalog.pg_class AS c ON c.oid = t.tgrelid WHERE c.relnamespace = 'gcap'::regnamespace AND NOT t.tgisinternal), " +
            "(SELECT count(*) FROM pg_catalog.pg_attribute AS a WHERE a.attrelid = pg_catalog.to_regclass('gcap.\"ExportRun\"') AND a.attnum > 0 AND NOT a.attisdropped), " +
            "md5(pg_catalog.pg_get_viewdef(pg_catalog.to_regclass('gcap.\"RetirementHold\"'))), " +
            "(SELECT md5(f.prosrc) || ' ' || pg_catalog.pg_get_userbyid(f.proowner) || ' ' || f.prosecdef FROM pg_catalog.pg_proc AS f WHERE f.oid = pg_catalog.to_regprocedure('gcap.\"fnResetForAdapterClear\"()')), " +
            "CASE WHEN pg_catalog.to_regclass('gcap.\"WriterGap\"') IS NULL THEN 'WriterGap dropped' ELSE 'WriterGap kept' END, " +
            "(SELECT i.\"ResetPending\"::text FROM gcap.\"PublisherInstance\" AS i));";

        const string SqlServerFingerprint =
            "SELECT CONCAT_WS(N'|', " +
            "(SELECT USER_NAME(s.[principal_id]) FROM sys.schemas AS s WHERE s.[name] = N'gcap'), " +
            "(SELECT STRING_AGG(CAST(o.[name] + N'=' + COALESCE(USER_NAME(o.[principal_id]), N'(the schema''s owner)') AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY o.[name]) FROM sys.objects AS o WHERE o.[schema_id] = SCHEMA_ID(N'gcap') AND o.[parent_object_id] = 0), " +
            "(SELECT COUNT(*) FROM sys.triggers AS t INNER JOIN sys.objects AS o ON o.[object_id] = t.[parent_id] WHERE o.[schema_id] = SCHEMA_ID(N'gcap')), " +
            "(SELECT COUNT(*) FROM sys.columns AS c WHERE c.[object_id] = OBJECT_ID(N'[gcap].[ExportRun]')), " +
            "CONVERT(varchar(64), HASHBYTES('SHA2_256', OBJECT_DEFINITION(OBJECT_ID(N'[gcap].[RetirementHold]'))), 2), " +
            "CONVERT(varchar(64), HASHBYTES('SHA2_256', OBJECT_DEFINITION(OBJECT_ID(N'[gcap].[spResetForAdapterClear]'))), 2), " +
            "CASE WHEN OBJECT_ID(N'[gcap].[WriterGap]', N'U') IS NULL THEN N'WriterGap dropped' ELSE N'WriterGap kept' END, " +
            "(SELECT CAST(i.[ResetPending] AS nvarchar(1)) FROM [gcap].[PublisherInstance] AS i));";

        // SQL Server names a missing right in several ways, some of them as an object it can't find: 229 and 230 (the
        // right was denied on an object or column), 262 (in the database), 297 (the user can't do it), 300 (a right
        // on an object), 1088 (an object it can't find or has no right on), 2104 (no right to create the trigger),
        // 3701 (can't drop it, for either reason), 4902 (the same, for ALTER TABLE), 15151 and 15247 (the same, for
        // ALTER and for a right).
        static readonly int[] SqlServerPermissionErrors = [229, 230, 262, 297, 300, 1088, 2104, 3701, 4902, 15151, 15247];

        public static TheoryData<string, string, string, string> Attempts => new()
        {
            {
                "PostgreSQL", "create a trigger on BatchManifest",
                "CREATE FUNCTION pg_temp.\"gcaptest_trigger\"() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END';",
                "CREATE TRIGGER \"gcaptest_trigger\" BEFORE INSERT ON gcap.\"BatchManifest\" FOR EACH ROW EXECUTE FUNCTION pg_temp.\"gcaptest_trigger\"();"
            },
            { "PostgreSQL", "add a column to ExportRun", null, "ALTER TABLE gcap.\"ExportRun\" ADD COLUMN \"gcaptest\" integer;" },
            {
                "PostgreSQL", "replace the RetirementHold view", null,
                "CREATE OR REPLACE VIEW gcap.\"RetirementHold\" AS SELECT CAST(NULL AS varchar(100)) AS \"TableName\", CAST(NULL AS timestamp without time zone) AS \"HoldFrom\", CAST(NULL AS varchar(100)) AS \"Reason\" WHERE false;"
            },
            {
                "PostgreSQL", "replace the reset function", null,
                "CREATE OR REPLACE FUNCTION gcap.\"fnResetForAdapterClear\"() RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = gcap, pg_temp AS 'BEGIN END';"
            },
            { "PostgreSQL", "run the reset function", null, "SELECT gcap.\"fnResetForAdapterClear\"();" },
            { "PostgreSQL", "drop WriterGap", null, "DROP TABLE gcap.\"WriterGap\" CASCADE;" },
            { "SQLServer", "create a trigger on BatchManifest", null, "CREATE TRIGGER [gcap].[gcaptest_trigger] ON [gcap].[BatchManifest] AFTER INSERT AS SET NOCOUNT ON;" },
            { "SQLServer", "add a column to ExportRun", null, "ALTER TABLE [gcap].[ExportRun] ADD [gcaptest] int NULL;" },
            {
                "SQLServer", "alter the RetirementHold view", null,
                "ALTER VIEW [gcap].[RetirementHold] AS SELECT CAST(NULL AS nvarchar(100)) AS [TableName], CAST(NULL AS datetime2(7)) AS [HoldFrom], CAST(NULL AS nvarchar(100)) AS [Reason] WHERE 1 = 0;"
            },
            { "SQLServer", "alter the reset procedure", null, "ALTER PROCEDURE [gcap].[spResetForAdapterClear] AS SET NOCOUNT ON;" },
            { "SQLServer", "run the reset procedure", null, "EXEC [gcap].[spResetForAdapterClear];" },
            { "SQLServer", "drop WriterGap", null, "DROP TABLE [gcap].[WriterGap];" },
        };

        [Theory]
        [MemberData(nameof(Attempts))]
        public async Task ThePublishersPrincipal_CantChangeGcapOrRunItsReset(string provider, string attempt, string preparation, string statement)
        {
            var postgreSql = provider == "PostgreSQL";
            await using var connection = await OpenAsync(provider);
            await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var before = await FingerprintAsync(connection, transaction, provider);

            Exception refusal = null;
            var transactionOpen = true;
            if (postgreSql)
            {
                await ExecuteAsync(connection, transaction, $"SAVEPOINT gcaptest_attempt; SET LOCAL ROLE {PublisherPrincipal};");
                if (preparation != null)
                {
                    await ExecuteAsync(connection, transaction, preparation);
                }
                try
                {
                    await ExecuteAsync(connection, transaction, statement);
                }
                catch (PostgresException exception)
                {
                    refusal = exception;
                    await ExecuteAsync(connection, transaction, "ROLLBACK TO SAVEPOINT gcaptest_attempt;");
                }
                await ExecuteAsync(connection, transaction, "RESET ROLE;");
            }
            else
            {
                var sqlTransaction = (SqlTransaction)transaction;
                await sqlTransaction.SaveAsync("gcaptest_attempt", TestContext.Current.CancellationToken);
                await ExecuteAsync(connection, transaction, $"EXECUTE AS USER = N'{PublisherPrincipal}';");
                try
                {
                    await ExecuteAsync(connection, transaction, statement);
                }
                catch (SqlException exception)
                {
                    refusal = exception;
                }
                // A denied change to an object ends the whole transaction on SQL Server, so nothing it held is left;
                // the impersonation outlives it.
                transactionOpen = sqlTransaction.Connection != null;
                await ExecuteAsync(connection, transactionOpen ? transaction : null, "REVERT;");
                if (refusal != null && transactionOpen)
                {
                    await sqlTransaction.RollbackAsync("gcaptest_attempt", TestContext.Current.CancellationToken);
                }
            }
            var after = await FingerprintAsync(connection, transactionOpen ? transaction : null, provider);

            Assert.True(refusal != null, $"The publisher's principal was allowed to {attempt}.");
            if (refusal is PostgresException postgresException)
            {
                Assert.True(postgresException.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"Refused with SQLSTATE {postgresException.SqlState}, not a permission error: {postgresException.MessageText}");
            }
            else
            {
                var sqlException = (SqlException)refusal;
                Assert.True(Array.IndexOf(SqlServerPermissionErrors, sqlException.Number) >= 0, $"Refused with error {sqlException.Number}, not a permission error: {sqlException.Message}");
            }
            Assert.Equal(before, after);
            if (transactionOpen)
            {
                await transaction.RollbackAsync(TestContext.Current.CancellationToken);
            }
        }

        static async Task<DbConnection> OpenAsync(string provider)
        {
            // Skips the test without a connection string or without gcap.
            if (provider == "PostgreSQL")
            {
                return await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            }
            await using (await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider))
            {
            }
            // Not pooled, so an impersonation can't outlive the test on a reused connection.
            var connection = new SqlConnection(new SqlConnectionStringBuilder(GcapDatabaseTestSupport.ConnectionStringOrSkip(provider)) { Pooling = false }.ConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        static Task<string> FingerprintAsync(DbConnection connection, DbTransaction transaction, string provider)
        {
            return connection.ExecuteScalarAsync<string>(new CommandDefinition(provider == "PostgreSQL" ? PostgreSqlFingerprint : SqlServerFingerprint, null, transaction, cancellationToken: TestContext.Current.CancellationToken));
        }

        static Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql)
        {
            return connection.ExecuteAsync(new CommandDefinition(sql, null, transaction, cancellationToken: TestContext.Current.CancellationToken));
        }
    }
}
