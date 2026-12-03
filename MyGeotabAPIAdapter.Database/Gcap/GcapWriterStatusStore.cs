#nullable enable
using Dapper;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Interface for a class that keeps the adapter's rows in gcap.WriterStatus, one per writer service per copy of the
    /// adapter (keyed by the machine name), and records in gcap.WriterGap any tracking write that no copy announced. The
    /// adapter calls it only with the batch manifest switched on. Every time it writes comes from the database's clock, and
    /// every write to a row sets the row's RecordLastChangedUtc.
    /// </summary>
    public interface IGcapWriterStatusStore
    {
        /// <summary>
        /// Records a service's start, in one transaction on a connection of its own. First the check: if the service has
        /// any writer status row, on any machine, and its tracking row's RecordLastChangedUtc matches none of their
        /// LastTrackingUtc values, something wrote the tracking row without announcing it, and one gcap.WriterGap row is
        /// inserted for each of <paramref name="tableNames"/>. Then this copy's row is inserted or updated: AdapterVersion,
        /// Enabled, StartedUtc and HeartbeatUtc set, StoppedUtc cleared, LastTrackingUtc kept. The tracking row is locked
        /// against writes during the check, so that a write another copy commits meanwhile can't pass for an unannounced
        /// one. With no table names (a service that writes no streamed table) there's no check.
        /// </summary>
        /// <param name="serviceId">The service's name, as in OServiceTracking2.ServiceId.</param>
        /// <param name="machineName">This copy's machine name, as it writes to OServiceTracking2.AdapterMachineName.</param>
        /// <param name="adapterVersion">This copy's version.</param>
        /// <param name="enabled">Whether the service is enabled in this copy.</param>
        /// <param name="tableNames">The streamed tables the service writes.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of gcap.WriterGap rows inserted.</returns>
        Task<int> RecordStartAsync(string serviceId, string machineName, string adapterVersion, bool enabled, IReadOnlyCollection<string> tableNames, CancellationToken cancellationToken = default);

        /// <summary>
        /// Announces a tracking write: copies the tracking row's RecordLastChangedUtc, as stored, into the LastTrackingUtc
        /// of this copy's row for the service, on the unit of work's bulk connection and in its transaction, where the
        /// tracking write runs. Call it right after the tracking write, so that the two commit or roll back together.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work writes the tracking row.</param>
        /// <param name="serviceId">The service whose tracking row was written.</param>
        /// <param name="machineName">This copy's machine name.</param>
        /// <param name="trackingId">The id of the tracking row that was written.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of rows updated: 0 if this copy has no row for the service.</returns>
        Task<int> AnnounceTrackingWriteAsync(IDatabaseUnitOfWorkContext context, string serviceId, string machineName, long trackingId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Refreshes HeartbeatUtc on this copy's rows for <paramref name="serviceIds"/> that aren't marked stopped, on a
        /// connection of its own, one autocommitted statement per row, so that the refresh never holds one row while it
        /// waits for a batch that holds another.
        /// </summary>
        /// <param name="machineName">This copy's machine name.</param>
        /// <param name="serviceIds">The services whose rows to refresh.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of rows refreshed.</returns>
        Task<int> RefreshHeartbeatsAsync(string machineName, IReadOnlyCollection<string> serviceIds, CancellationToken cancellationToken = default);

        /// <summary>
        /// Marks this copy's rows for <paramref name="serviceIds"/> stopped, setting StoppedUtc on those not already
        /// marked, on a connection of its own.
        /// </summary>
        /// <param name="machineName">This copy's machine name.</param>
        /// <param name="serviceIds">The services whose rows to mark.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of rows marked.</returns>
        Task<int> MarkStoppedAsync(string machineName, IReadOnlyCollection<string> serviceIds, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The <see cref="IGcapWriterStatusStore"/>. On SQL Server, each statement compares a string column with a parameter,
    /// never with another table's column: gcap's columns have a case-sensitive collation, while the adapter's take the
    /// database's default, and comparing the two would fail. Each statement whose row count matters reads it with
    /// <c>@@ROWCOUNT</c>, which SET NOCOUNT ON doesn't hide.
    /// </summary>
    public class GcapWriterStatusStore : IGcapWriterStatusStore
    {
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapWriterStatusStore"/> class.
        /// </summary>
        /// <param name="adapterContext">The context whose standalone connections the store opens.</param>
        public GcapWriterStatusStore(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext)
        {
            this.adapterContext = adapterContext;
        }

        /// <inheritdoc/>
        public async Task<int> RecordStartAsync(string serviceId, string machineName, string adapterVersion, bool enabled, IReadOnlyCollection<string> tableNames, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(serviceId);
            ArgumentException.ThrowIfNullOrEmpty(machineName);
            ArgumentNullException.ThrowIfNull(tableNames);
            var providerType = adapterContext.ProviderType;
            var timeoutSeconds = adapterContext.TimeoutSecondsForDatabaseTasks;

            await using var connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

            var gapCount = 0;
            if (tableNames.Count != 0)
            {
                // Writers update the tracking row before they announce it, so with the row locked, no announced write can
                // commit between the check's reads of the tracking row and of the writer status rows.
                await connection.ExecuteAsync(new CommandDefinition(GetLockTrackingRowSql(providerType), new { ServiceId = serviceId }, transaction, timeoutSeconds, cancellationToken: cancellationToken));

                var gapParameters = new DynamicParameters();
                gapParameters.Add("ServiceId", serviceId);
                var tableNumber = 0;
                foreach (var tableName in tableNames)
                {
                    gapParameters.Add($"TableName{tableNumber++}", tableName);
                }
                gapCount = await ExecuteCountingRowsAsync(connection, providerType, new CommandDefinition(GetInsertWriterGapsSql(providerType, tableNames.Count), gapParameters, transaction, timeoutSeconds, cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(new CommandDefinition(GetUpsertSql(providerType), new { ServiceId = serviceId, MachineName = machineName, AdapterVersion = adapterVersion, Enabled = enabled }, transaction, timeoutSeconds, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return gapCount;
        }

        /// <inheritdoc/>
        public async Task<int> AnnounceTrackingWriteAsync(IDatabaseUnitOfWorkContext context, string serviceId, string machineName, long trackingId, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentException.ThrowIfNullOrEmpty(serviceId);
            ArgumentException.ThrowIfNullOrEmpty(machineName);
            var (connection, transaction) = GcapConnections.GetBulk(context);
            // A timeout is recorded for the transaction policy, as a command wrap would record it, so that a failed rollback that replaces it doesn't make it a lost connection.
            return await DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync(() =>
                ExecuteCountingRowsAsync(connection, context.ProviderType, CreateAnnounceCommand(context, transaction, serviceId, machineName, trackingId, cancellationToken)));
        }

        /// <summary>
        /// The command that announces a tracking write, on the unit of work's bulk transaction. No command wrap: the transaction policy that runs the unit of work owns the retries, and allows each command on its transaction longer on a retry for a timeout. <see cref="AnnounceTrackingWriteAsync"/> runs it through <see cref="DatabaseResilienceHelper.RunCommandsOnUnitOfWorkTransactionAsync{TResult}(Func{Task{TResult}})"/>, which records a timeout for that policy.
        /// </summary>
        internal static CommandDefinition CreateAnnounceCommand(IDatabaseUnitOfWorkContext context, DbTransaction transaction, string serviceId, string machineName, long trackingId, CancellationToken cancellationToken)
        {
            return new CommandDefinition(GetAnnounceSql(context.ProviderType), new { ServiceId = serviceId, MachineName = machineName, TrackingId = trackingId }, transaction, DatabaseResilienceHelper.GetCommandTimeoutSeconds(context.TimeoutSecondsForDatabaseTasks, true), cancellationToken: cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<int> RefreshHeartbeatsAsync(string machineName, IReadOnlyCollection<string> serviceIds, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(machineName);
            ArgumentNullException.ThrowIfNull(serviceIds);
            if (serviceIds.Count == 0)
            {
                return 0;
            }
            var providerType = adapterContext.ProviderType;
            var sql = GetRefreshHeartbeatSql(providerType);

            await using var connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            var refreshedCount = 0;
            foreach (var serviceId in serviceIds)
            {
                refreshedCount += await ExecuteCountingRowsAsync(connection, providerType, new CommandDefinition(sql, new { ServiceId = serviceId, MachineName = machineName }, null, adapterContext.TimeoutSecondsForDatabaseTasks, cancellationToken: cancellationToken));
            }
            return refreshedCount;
        }

        /// <inheritdoc/>
        public async Task<int> MarkStoppedAsync(string machineName, IReadOnlyCollection<string> serviceIds, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(machineName);
            ArgumentNullException.ThrowIfNull(serviceIds);
            if (serviceIds.Count == 0)
            {
                return 0;
            }
            var providerType = adapterContext.ProviderType;
            var parameters = new DynamicParameters();
            parameters.Add("MachineName", machineName);
            var serviceNumber = 0;
            foreach (var serviceId in serviceIds)
            {
                parameters.Add($"ServiceId{serviceNumber++}", serviceId);
            }

            await using var connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            return await ExecuteCountingRowsAsync(connection, providerType, new CommandDefinition(GetMarkStoppedSql(providerType, serviceIds.Count), parameters, null, adapterContext.TimeoutSecondsForDatabaseTasks, cancellationToken: cancellationToken));
        }

        /// <summary>
        /// Runs <paramref name="command"/> and returns the rows its statement changed: on SQL Server the statement ends by
        /// selecting <c>@@ROWCOUNT</c>.
        /// </summary>
        static async Task<int> ExecuteCountingRowsAsync(DbConnection connection, DataAccessProviderType providerType, CommandDefinition command)
        {
            return providerType == DataAccessProviderType.SQLServer
                ? await connection.ExecuteScalarAsync<int>(command)
                : await connection.ExecuteAsync(command);
        }

        /// <summary>
        /// Returns the statement that locks the service's tracking row against writes until the transaction ends.
        /// </summary>
        internal static string GetLockTrackingRowSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL => "SELECT 1 FROM public.\"OServiceTracking2\" WHERE \"ServiceId\" = @ServiceId FOR SHARE;",
                DataAccessProviderType.SQLServer => "SELECT COUNT(*) FROM [dbo].[OServiceTracking2] WITH (REPEATABLEREAD) WHERE [ServiceId] = @ServiceId;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that inserts one gcap.WriterGap row per table (parameters @TableName0 onwards) when the
        /// service has writer status rows and its tracking row's stamp matches none of their announced stamps. It copies
        /// both stamps in the database: AnnouncedUtc is the highest announced stamp, UnannouncedUtc the tracking row's.
        /// </summary>
        internal static string GetInsertWriterGapsSql(DataAccessProviderType providerType, int tableCount)
        {
            if (tableCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(tableCount), tableCount, "There must be at least one table.");
            }
            var tableValues = string.Join(", ", Enumerable.Range(0, tableCount).Select(tableNumber => $"(@TableName{tableNumber})"));
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "INSERT INTO gcap.\"WriterGap\" (\"ServiceId\", \"TableName\", \"MachineName\", \"AnnouncedUtc\", \"UnannouncedUtc\") " +
                    "SELECT @ServiceId, g.\"TableName\", COALESCE(t.\"AdapterMachineName\", ''), " +
                    "(SELECT MAX(s.\"LastTrackingUtc\") FROM gcap.\"WriterStatus\" s WHERE s.\"ServiceId\" = @ServiceId), t.\"RecordLastChangedUtc\" " +
                    $"FROM public.\"OServiceTracking2\" t CROSS JOIN (VALUES {tableValues}) AS g(\"TableName\") " +
                    "WHERE t.\"ServiceId\" = @ServiceId " +
                    "AND EXISTS (SELECT 1 FROM gcap.\"WriterStatus\" s WHERE s.\"ServiceId\" = @ServiceId) " +
                    "AND NOT EXISTS (SELECT 1 FROM gcap.\"WriterStatus\" s WHERE s.\"ServiceId\" = @ServiceId AND s.\"LastTrackingUtc\" = t.\"RecordLastChangedUtc\");",
                DataAccessProviderType.SQLServer =>
                    "INSERT INTO [gcap].[WriterGap] ([ServiceId], [TableName], [MachineName], [AnnouncedUtc], [UnannouncedUtc]) " +
                    "SELECT @ServiceId, g.[TableName], COALESCE(t.[AdapterMachineName], N''), " +
                    "(SELECT MAX(s.[LastTrackingUtc]) FROM [gcap].[WriterStatus] s WHERE s.[ServiceId] = @ServiceId), t.[RecordLastChangedUtc] " +
                    $"FROM [dbo].[OServiceTracking2] t CROSS JOIN (VALUES {tableValues}) AS g([TableName]) " +
                    "WHERE t.[ServiceId] = @ServiceId " +
                    "AND EXISTS (SELECT 1 FROM [gcap].[WriterStatus] s WHERE s.[ServiceId] = @ServiceId) " +
                    "AND NOT EXISTS (SELECT 1 FROM [gcap].[WriterStatus] s WHERE s.[ServiceId] = @ServiceId AND s.[LastTrackingUtc] = t.[RecordLastChangedUtc]); " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that inserts or updates this copy's row at a service's start. It keeps LastTrackingUtc:
        /// clearing it would make the copy's last announced write look unannounced until the start's tracking refresh.
        /// </summary>
        internal static string GetUpsertSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "INSERT INTO gcap.\"WriterStatus\" (\"ServiceId\", \"MachineName\", \"AdapterVersion\", \"Enabled\", \"StartedUtc\", \"HeartbeatUtc\", \"RecordLastChangedUtc\") " +
                    "SELECT @ServiceId, @MachineName, @AdapterVersion, @Enabled, c.\"NowUtc\", c.\"NowUtc\", c.\"NowUtc\" " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c " +
                    "ON CONFLICT (\"ServiceId\", \"MachineName\") DO UPDATE SET " +
                    "\"AdapterVersion\" = EXCLUDED.\"AdapterVersion\", \"Enabled\" = EXCLUDED.\"Enabled\", \"StartedUtc\" = EXCLUDED.\"StartedUtc\", " +
                    "\"HeartbeatUtc\" = EXCLUDED.\"HeartbeatUtc\", \"StoppedUtc\" = NULL, \"RecordLastChangedUtc\" = EXCLUDED.\"RecordLastChangedUtc\";",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "UPDATE [gcap].[WriterStatus] WITH (UPDLOCK, SERIALIZABLE) " +
                    "SET [AdapterVersion] = @AdapterVersion, [Enabled] = @Enabled, [StartedUtc] = @NowUtc, [HeartbeatUtc] = @NowUtc, [StoppedUtc] = NULL, [RecordLastChangedUtc] = @NowUtc " +
                    "WHERE [ServiceId] = @ServiceId AND [MachineName] = @MachineName; " +
                    "IF @@ROWCOUNT = 0 " +
                    "INSERT INTO [gcap].[WriterStatus] ([ServiceId], [MachineName], [AdapterVersion], [Enabled], [StartedUtc], [HeartbeatUtc], [RecordLastChangedUtc]) " +
                    "VALUES (@ServiceId, @MachineName, @AdapterVersion, @Enabled, @NowUtc, @NowUtc, @NowUtc);",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that copies the tracking row's stamp (found by its id, the row just written) into this
        /// copy's announced stamp.
        /// </summary>
        internal static string GetAnnounceSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"WriterStatus\" " +
                    "SET \"LastTrackingUtc\" = (SELECT t.\"RecordLastChangedUtc\" FROM public.\"OServiceTracking2\" t WHERE t.id = @TrackingId), " +
                    "\"RecordLastChangedUtc\" = clock_timestamp() AT TIME ZONE 'UTC' " +
                    "WHERE \"ServiceId\" = @ServiceId AND \"MachineName\" = @MachineName;",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[WriterStatus] " +
                    "SET [LastTrackingUtc] = (SELECT t.[RecordLastChangedUtc] FROM [dbo].[OServiceTracking2] t WHERE t.[id] = @TrackingId), " +
                    "[RecordLastChangedUtc] = SYSUTCDATETIME() " +
                    "WHERE [ServiceId] = @ServiceId AND [MachineName] = @MachineName; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that refreshes one row's heartbeat, unless the row is marked stopped.
        /// </summary>
        internal static string GetRefreshHeartbeatSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"WriterStatus\" SET \"HeartbeatUtc\" = c.\"NowUtc\", \"RecordLastChangedUtc\" = c.\"NowUtc\" " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c " +
                    "WHERE \"ServiceId\" = @ServiceId AND \"MachineName\" = @MachineName AND \"StoppedUtc\" IS NULL;",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "UPDATE [gcap].[WriterStatus] SET [HeartbeatUtc] = @NowUtc, [RecordLastChangedUtc] = @NowUtc " +
                    "WHERE [ServiceId] = @ServiceId AND [MachineName] = @MachineName AND [StoppedUtc] IS NULL; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that marks this copy's rows for the services (parameters @ServiceId0 onwards) stopped.
        /// </summary>
        internal static string GetMarkStoppedSql(DataAccessProviderType providerType, int serviceCount)
        {
            if (serviceCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(serviceCount), serviceCount, "There must be at least one service.");
            }
            var serviceIds = string.Join(", ", Enumerable.Range(0, serviceCount).Select(serviceNumber => $"@ServiceId{serviceNumber}"));
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"WriterStatus\" SET \"StoppedUtc\" = c.\"NowUtc\", \"RecordLastChangedUtc\" = c.\"NowUtc\" " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c " +
                    $"WHERE \"MachineName\" = @MachineName AND \"ServiceId\" IN ({serviceIds}) AND \"StoppedUtc\" IS NULL;",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "UPDATE [gcap].[WriterStatus] SET [StoppedUtc] = @NowUtc, [RecordLastChangedUtc] = @NowUtc " +
                    $"WHERE [MachineName] = @MachineName AND [ServiceId] IN ({serviceIds}) AND [StoppedUtc] IS NULL; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        static NotSupportedException UnsupportedProvider(DataAccessProviderType providerType)
        {
            return new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
        }
    }
}
