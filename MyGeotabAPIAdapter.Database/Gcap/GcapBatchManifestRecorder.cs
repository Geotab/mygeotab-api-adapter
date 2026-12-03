#nullable enable
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Interface for a class that records the adapter's batches in gcap.BatchManifest, each on the connection that writes
    /// the batch's own rows, so that the manifest row commits exactly when its batch does. The services call it only with
    /// the batch manifest switched on.
    /// </summary>
    public interface IGcapBatchManifestRecorder
    {
        /// <summary>
        /// Records an insert-only feed's batch on the current unit of work's bulk connection and transaction, where the
        /// entity persisters write the batch's rows and the tracking update. Call it after both, before the commit.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work writes the batch.</param>
        /// <param name="entry">An <see cref="GcapTableClass.InsertOnlyFeed"/> entry.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task RecordInsertOnlyFeedBatchAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default);

        /// <summary>
        /// Records a merge's batch, partitioned upsert or reference, on the current unit of work's base connection and
        /// transaction, where the merge procedure runs. Call it right after the merge, before the commit.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work runs the merge.</param>
        /// <param name="entry">A <see cref="GcapTableClass.PartitionedUpsert"/> or <see cref="GcapTableClass.Reference"/>
        /// entry.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task RecordMergeAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default);

        /// <summary>
        /// Returns the database's clock in UTC, read on the current unit of work's base connection: a reference refresh's
        /// bracket start, read just before its merge.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work runs the merge.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task<DateTime> ReadDatabaseUtcNowAsync(IDatabaseUnitOfWorkContext context, CancellationToken cancellationToken = default);

        /// <summary>
        /// Records a location service's intent, autocommitted on a connection of its own, so that it is durable before the
        /// update it announces can commit. Call it after the update's entities are built, before the update starts.
        /// </summary>
        /// <param name="context">The location service's unit of work context.</param>
        /// <param name="entry">A <see cref="GcapTableClass.Location"/> entry.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task RecordLocationIntentAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The <see cref="IGcapBatchManifestRecorder"/>.
    /// </summary>
    public class GcapBatchManifestRecorder : IGcapBatchManifestRecorder
    {
        readonly IGcapManifestWriter manifestWriter;

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapBatchManifestRecorder"/> class.
        /// </summary>
        public GcapBatchManifestRecorder(IGcapManifestWriter manifestWriter)
        {
            this.manifestWriter = manifestWriter;
        }

        /// <inheritdoc/>
        public async Task RecordInsertOnlyFeedBatchAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default)
        {
            RequireClass(entry, GcapTableClass.InsertOnlyFeed);
            var (connection, transaction) = GcapConnections.GetBulk(context);
            // No command wrap on these three commands: the transaction policy that runs the unit of work owns the retries, and allows each command on its transaction longer on a retry for a timeout.
            // A timeout is recorded for that policy, as a command wrap would record it, so that a failed rollback that replaces it doesn't make it a lost connection.
            await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(() =>
                manifestWriter.InsertBatchEntryAsync(connection, transaction, context.ProviderType, entry, DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true), cancellationToken));
        }

        /// <inheritdoc/>
        public async Task RecordMergeAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default)
        {
            RequireClass(entry, GcapTableClass.PartitionedUpsert, GcapTableClass.Reference);
            var (connection, transaction) = GcapConnections.GetBase(context);
            await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(() =>
                manifestWriter.InsertBatchEntryAsync(connection, transaction, context.ProviderType, entry, DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true), cancellationToken));
        }

        /// <inheritdoc/>
        public async Task<DateTime> ReadDatabaseUtcNowAsync(IDatabaseUnitOfWorkContext context, CancellationToken cancellationToken = default)
        {
            var (connection, transaction) = GcapConnections.GetBase(context);
            return await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(() =>
                manifestWriter.ReadDatabaseUtcNowAsync(connection, transaction, context.ProviderType, DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true), cancellationToken));
        }

        /// <inheritdoc/>
        public async Task RecordLocationIntentAsync(IDatabaseUnitOfWorkContext context, GcapManifestEntry entry, CancellationToken cancellationToken = default)
        {
            RequireClass(entry, GcapTableClass.Location);
            await using var connection = await GcapConnections.OpenStandaloneAsync(context);
            await manifestWriter.InsertBatchEntryAsync(connection, null, context.ProviderType, entry, context.TimeoutSecondsForDatabaseTasks, cancellationToken);
        }

        static void RequireClass(GcapManifestEntry entry, params GcapTableClass[] tableClasses)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (Array.IndexOf(tableClasses, entry.Stream.TableClass) < 0)
            {
                throw new ArgumentException($"A {entry.Stream.TableClass} entry ({entry.Stream.TableName}) is written on another connection: this method records {string.Join(" or ", tableClasses)} entries.", nameof(entry));
            }
        }
    }
}
