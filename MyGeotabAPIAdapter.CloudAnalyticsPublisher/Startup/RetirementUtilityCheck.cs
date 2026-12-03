using Dapper;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// The installed partition-retirement utility, as start-up step 6 finds it.
    /// </summary>
    public enum RetirementUtilityState
    {
        /// <summary>Not installed: nothing to say.</summary>
        NotInstalled,

        /// <summary>Installed with the guard that refuses to retire partitions the publisher still needs.</summary>
        Current,

        /// <summary>Installed without that guard: a copy from before it, which can retire rows the publisher hasn't published.</summary>
        Old,

        /// <summary>The login can't see the procedure's parameters, so the check couldn't tell.</summary>
        CouldNotCheck
    }

    /// <summary>
    /// What start-up step 6 found.
    /// </summary>
    /// <param name="State">The utility's state.</param>
    /// <param name="OldSignatures">On PostgreSQL, each installed signature without the guard's parameter.</param>
    public sealed record RetirementUtilityCheckResult(RetirementUtilityState State, IReadOnlyList<string> OldSignatures);

    /// <summary>
    /// Start-up step 6: finds whether the installed partition-retirement utility predates the guard that refuses to retire
    /// a partition the publisher still needs. A copy without the guard's parameter (AcknowledgeUnpublishedRows) is old. On
    /// PostgreSQL any overload without it is a way round the guard, so one is enough. On SQL Server the login sees a
    /// procedure's parameters only with VIEW DEFINITION; without it the check says it couldn't tell rather than warn
    /// falsely. Never a refusal: the utility runs only when an operator runs it.
    /// </summary>
    public static class RetirementUtilityCheck
    {
        /// <summary>
        /// The guard's parameter, as each engine names it.
        /// </summary>
        internal const string PostgreSqlGuardParameter = "AcknowledgeUnpublishedRows";
        internal const string SqlServerGuardParameter = "@AcknowledgeUnpublishedRows";

        /// <summary>
        /// Finds the utility's state.
        /// </summary>
        public static async Task<RetirementUtilityCheckResult> CheckAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            var command = new CommandDefinition(GetSql(providerType), null, transaction, cancellationToken: cancellationToken);
            if (providerType == DataAccessProviderType.PostgreSQL)
            {
                var overloads = (await connection.QueryAsync<PostgreSqlOverload>(command)).ToList();
                return ToResult(overloads);
            }
            var procedure = await connection.QuerySingleAsync<SqlServerProcedure>(command);
            return ToResult(procedure);
        }

        /// <summary>
        /// One PostgreSQL overload of the retirement function.
        /// </summary>
        internal sealed class PostgreSqlOverload
        {
            public string Signature { get; set; } = string.Empty;
            public bool HasGuard { get; set; }
        }

        /// <summary>
        /// What the SQL Server login can see of the SwitchOut procedure.
        /// </summary>
        internal sealed class SqlServerProcedure
        {
            public int CanViewDefinitions { get; set; }
            public int Exists { get; set; }
            public int HasGuard { get; set; }
        }

        /// <summary>
        /// Returns the statement that reads what the check needs.
        /// </summary>
        internal static string GetSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT p.oid::regprocedure::text AS \"Signature\", " +
                    $"COALESCE('{PostgreSqlGuardParameter}' = ANY(p.proargnames), false) AS \"HasGuard\" " +
                    "FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace " +
                    "WHERE n.nspname = 'public' AND p.proname = 'fnAdapterPartitionRetirement' ORDER BY 1;",
                DataAccessProviderType.SQLServer =>
                    "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', N'VIEW DEFINITION'), 0) AS [CanViewDefinitions], " +
                    "CASE WHEN OBJECT_ID(N'[dbo].[spAdapterPartitionRetirement_SwitchOut]', N'P') IS NULL THEN 0 ELSE 1 END AS [Exists], " +
                    "CASE WHEN EXISTS (SELECT 1 FROM sys.parameters WHERE [object_id] = OBJECT_ID(N'[dbo].[spAdapterPartitionRetirement_SwitchOut]', N'P') " +
                    $"AND [name] = N'{SqlServerGuardParameter}') THEN 1 ELSE 0 END AS [HasGuard];",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }

        internal static RetirementUtilityCheckResult ToResult(IReadOnlyList<PostgreSqlOverload> overloads)
        {
            if (overloads.Count == 0)
            {
                return new RetirementUtilityCheckResult(RetirementUtilityState.NotInstalled, []);
            }
            var oldSignatures = overloads.Where(overload => overload.HasGuard == false).Select(overload => overload.Signature).ToList();
            return new RetirementUtilityCheckResult(oldSignatures.Count == 0 ? RetirementUtilityState.Current : RetirementUtilityState.Old, oldSignatures);
        }

        internal static RetirementUtilityCheckResult ToResult(SqlServerProcedure procedure)
        {
            if (procedure.CanViewDefinitions != 1)
            {
                return new RetirementUtilityCheckResult(RetirementUtilityState.CouldNotCheck, []);
            }
            if (procedure.Exists != 1)
            {
                return new RetirementUtilityCheckResult(RetirementUtilityState.NotInstalled, []);
            }
            return new RetirementUtilityCheckResult(procedure.HasGuard == 1 ? RetirementUtilityState.Current : RetirementUtilityState.Old, []);
        }

        /// <summary>
        /// Returns the warning to log for <paramref name="result"/>, or null when there's nothing to warn about.
        /// </summary>
        public static string? GetWarning(RetirementUtilityCheckResult result, DataAccessProviderType providerType)
        {
            return result.State switch
            {
                RetirementUtilityState.Old when providerType == DataAccessProviderType.PostgreSQL =>
                    $"The installed partition-retirement utility predates the guard that refuses to retire partitions holding rows the publisher hasn't published yet ({string.Join("; ", result.OldSignatures)} has no \"{PostgreSqlGuardParameter}\" parameter). Run this release's PG_PartitionRetirementUtility.sql to replace it before retiring partitions; it drops the old function.",
                RetirementUtilityState.Old =>
                    $"The installed partition-retirement utility predates the guard that refuses to retire partitions holding rows the publisher hasn't published yet ([dbo].[spAdapterPartitionRetirement_SwitchOut] has no {SqlServerGuardParameter} parameter). Run this release's MSSQL_PartitionRetirementUtility.sql to replace it before retiring partitions.",
                RetirementUtilityState.CouldNotCheck =>
                    "The publisher couldn't check whether the installed partition-retirement utility has the guard that refuses to retire partitions the publisher still needs: its login has no VIEW DEFINITION right on schema dbo. Grant it, or make sure the utility installed is this release's.",
                _ => null
            };
        }
    }
}
