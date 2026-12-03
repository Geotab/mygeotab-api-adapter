#nullable enable
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Writes gcap.BatchManifest rows for the adapter's services, on the connection and in the transaction that write the
    /// batch's own rows, so that the two commit together or not at all.
    /// </summary>
    public interface IGcapManifestWriter
    {
        /// <summary>
        /// Inserts <paramref name="entry"/>'s row. The statement uses only the rights the adapter's login holds on gcap:
        /// it names its columns, returns nothing, and leaves the id and RecordCreationTimeUtc to the database. For a
        /// reference table's refresh, it sets BracketMax from the database's clock.
        /// </summary>
        /// <param name="connection">The open connection that writes the batch's rows.</param>
        /// <param name="transaction">The transaction that writes the batch's rows, or null to autocommit (a location
        /// service's intent).</param>
        /// <param name="providerType">The database provider.</param>
        /// <param name="entry">The row to insert.</param>
        /// <param name="commandTimeoutSeconds">The command timeout.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task InsertBatchEntryAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, GcapManifestEntry entry, int commandTimeoutSeconds, CancellationToken cancellationToken);

        /// <summary>
        /// Returns the database's clock in UTC at the moment of the call, with <see cref="DateTimeKind.Unspecified"/>: the
        /// start of a reference table's refresh bracket.
        /// </summary>
        /// <param name="connection">An open connection to the adapter database.</param>
        /// <param name="transaction">The connection's transaction, if it has one.</param>
        /// <param name="providerType">The database provider.</param>
        /// <param name="commandTimeoutSeconds">The command timeout.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task<DateTime> ReadDatabaseUtcNowAsync(DbConnection connection, DbTransaction? transaction, DataAccessProviderType providerType, int commandTimeoutSeconds, CancellationToken cancellationToken);
    }
}
