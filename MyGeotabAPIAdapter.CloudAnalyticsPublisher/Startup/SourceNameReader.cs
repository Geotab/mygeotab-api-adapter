using Dapper;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// Start-up step 5: reads the MyGeotab database's name, which every output row carries as its source: the newest
    /// MyGeotabVersionInfo2 row's DatabaseName. The table has no key, so rows written at the same time are ordered by name
    /// too, and the choice never varies. An empty table refuses the start: the adapter fills it when it first runs.
    /// </summary>
    public static class SourceNameReader
    {
        /// <summary>
        /// The longest source name: MyGeotabVersionInfo2.DatabaseName's length.
        /// </summary>
        public const int MaxSourceNameLength = 58;

        /// <summary>
        /// Reads the source name.
        /// </summary>
        /// <exception cref="StartupRefusedException">There's no name to read, or it isn't usable.</exception>
        public static async Task<string> ReadAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, CancellationToken cancellationToken)
        {
            var databaseNames = (await connection.QueryAsync<string>(new CommandDefinition(GetSql(providerType), null, transaction, cancellationToken: cancellationToken))).ToList();
            return Check(databaseNames.Count == 0 ? null : databaseNames[0], databaseNames.Count > 0, providerType);
        }

        /// <summary>
        /// Returns the statement that reads the newest row's DatabaseName, if any.
        /// </summary>
        internal static string GetSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT \"DatabaseName\" FROM public.\"MyGeotabVersionInfo2\" ORDER BY \"RecordCreationTimeUtc\" DESC, \"DatabaseName\" DESC LIMIT 1;",
                DataAccessProviderType.SQLServer =>
                    "SELECT TOP (1) [DatabaseName] FROM [dbo].[MyGeotabVersionInfo2] ORDER BY [RecordCreationTimeUtc] DESC, [DatabaseName] DESC;",
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };
        }

        /// <summary>
        /// Returns <paramref name="databaseName"/>, or refuses the start when there's no row or the name isn't usable.
        /// </summary>
        internal static string Check(string? databaseName, bool rowFound, DataAccessProviderType providerType)
        {
            var table = providerType == DataAccessProviderType.PostgreSQL ? "public.\"MyGeotabVersionInfo2\"" : "[dbo].[MyGeotabVersionInfo2]";
            if (rowFound == false)
            {
                throw new StartupRefusedException($"The table {table} is empty, so the MyGeotab database's name, which every published row carries, isn't known yet. Start the MyGeotab API Adapter first: it fills the table when it connects to MyGeotab.");
            }
            if (string.IsNullOrWhiteSpace(databaseName))
            {
                throw new StartupRefusedException($"The newest row of {table} has no DatabaseName, which every published row carries as its source.");
            }
            if (databaseName.Length > MaxSourceNameLength)
            {
                throw new StartupRefusedException($"The newest row of {table} has a DatabaseName {databaseName.Length} characters long; the publisher records at most {MaxSourceNameLength}.");
            }
            return databaseName;
        }
    }
}
