using Dapper;
using System.Data.Common;
using System.Globalization;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// On SQL Server, the adapter database's compatibility level: the publisher's reads join device ranges through
    /// <c>OPENJSON</c>, which needs level 130 or later. A database created on the SQL Server versions the adapter supports
    /// has that level; one restored from an older server keeps its old level, and every such read would fail.
    /// </summary>
    public static class CompatibilityLevelCheck
    {
        /// <summary>
        /// The lowest compatibility level with <c>OPENJSON</c>.
        /// </summary>
        public const int LowestLevel = 130;

        /// <summary>
        /// Refuses a SQL Server adapter database below <see cref="LowestLevel"/>.
        /// </summary>
        /// <exception cref="StartupRefusedException">The level is lower.</exception>
        public static async Task CheckAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            if (providerType != DataAccessProviderType.SQLServer)
            {
                return;
            }
            // A login always sees its own database's row; without one there's nothing to judge, and the reads will say.
            var level = await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT [compatibility_level] FROM sys.databases WHERE [name] = DB_NAME();", null, transaction, cancellationToken: cancellationToken));
            if (level is int found && GetProblem(found) is string problem)
            {
                throw new StartupRefusedException(problem, null);
            }
        }

        /// <summary>
        /// The refusal for a compatibility level, or null if it's high enough.
        /// </summary>
        internal static string? GetProblem(int level) => level >= LowestLevel
            ? null
            : $"The adapter database's compatibility level is {level.ToString(CultureInfo.InvariantCulture)}. The publisher reads it with OPENJSON, which needs level {LowestLevel.ToString(CultureInfo.InvariantCulture)} or later. Raise the level (ALTER DATABASE ... SET COMPATIBILITY_LEVEL), once you've checked that the adapter runs at it, then restart the publisher.";
    }
}
