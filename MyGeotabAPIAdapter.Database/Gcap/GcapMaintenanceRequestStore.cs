#nullable enable
using Dapper;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The maintenance runs that ask the Cloud Analytics Publisher to pause, as written to gcap.MaintenanceRequest.Operation.
    /// </summary>
    public static class GcapMaintenanceOperation
    {
        /// <summary>
        /// Level 2 database maintenance.
        /// </summary>
        public const string Level2 = "Level2";

        /// <summary>
        /// The periodic partition run.
        /// </summary>
        public const string Partition = "Partition";

        /// <summary>
        /// The partition run at the adapter's start.
        /// </summary>
        public const string StartupPartition = "StartupPartition";
    }

    /// <summary>
    /// The Cloud Analytics Publisher's state, as the adapter's maintenance handshake reads it against the database's clock.
    /// </summary>
    /// <param name="IsPresent">Whether a publisher is present: its lease's heartbeat is within 120 seconds and it hasn't
    /// said that its acknowledgement is overdue.</param>
    /// <param name="IsAcknowledged">Whether the publisher has acknowledged the request whose id was given, live: the request
    /// is still that one, and the acknowledgement names it with a refresh time no more than 2 minutes older than the
    /// request's latest.</param>
    /// <param name="MachineName">The machine named in the publisher's lease, if any.</param>
    public sealed record GcapPublisherState(bool IsPresent, bool IsAcknowledged, string? MachineName);

    /// <summary>
    /// Interface for the database side of the adapter's half of the maintenance handshake: gcap.PublisherLease, which the
    /// publisher writes, and gcap.MaintenanceRequest, which the adapter writes. Every statement runs alone, autocommitted, on
    /// a connection of its own, and every time it writes comes from the database's clock. The adapter calls it only with
    /// the batch manifest switched on.
    /// </summary>
    public interface IGcapMaintenanceRequestStore
    {
        /// <summary>
        /// Reads the publisher's state. With no row in either table, no publisher is present.
        /// </summary>
        /// <param name="requestId">The request whose acknowledgement to look for, or null for none.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task<GcapPublisherState> ReadPublisherStateAsync(Guid? requestId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes a new request: a new RequestId, the operation, State requested, this copy's machine name, and
        /// RequestedUtc and RefreshedUtc from the database's clock.
        /// </summary>
        /// <param name="operation">The run, one of <see cref="GcapMaintenanceOperation"/>'s values.</param>
        /// <param name="machineName">This copy's machine name.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The new request's id.</returns>
        /// <exception cref="InvalidOperationException">gcap.MaintenanceRequest has no row.</exception>
        Task<Guid> WriteRequestAsync(string operation, string machineName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Refreshes the request's RefreshedUtc, if it's still <paramref name="requestId"/> and requested, so that a late
        /// refresh can't revive a released request.
        /// </summary>
        /// <param name="requestId">The request to refresh.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the request was refreshed.</returns>
        Task<bool> RefreshRequestAsync(Guid requestId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Releases the request, if it's still <paramref name="requestId"/> and requested: sets State to released.
        /// </summary>
        /// <param name="requestId">The request to release.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Whether the request was released.</returns>
        Task<bool> ReleaseAsync(Guid requestId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The <see cref="IGcapMaintenanceRequestStore"/>. On SQL Server, each statement whose row count matters reads it with
    /// <c>@@ROWCOUNT</c>, which SET NOCOUNT ON doesn't hide.
    /// </summary>
    public class GcapMaintenanceRequestStore : IGcapMaintenanceRequestStore
    {
        /// <summary>
        /// A publisher whose lease's heartbeat is older than this is gone.
        /// </summary>
        internal const int PresenceWindowSeconds = 120;

        /// <summary>
        /// An acknowledgement whose refresh time is older than the request's latest by more than this is an old one.
        /// </summary>
        internal const int AcknowledgementWindowMinutes = 2;

        /// <summary>
        /// gcap.MaintenanceRequest.State for a request in place.
        /// </summary>
        internal const short StateRequested = 1;

        /// <summary>
        /// gcap.MaintenanceRequest.State for none: idle or released.
        /// </summary>
        internal const short StateReleased = 0;

        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapMaintenanceRequestStore"/> class.
        /// </summary>
        /// <param name="adapterContext">The context whose standalone connections the store opens.</param>
        public GcapMaintenanceRequestStore(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext)
        {
            this.adapterContext = adapterContext;
        }

        /// <inheritdoc/>
        public async Task<GcapPublisherState> ReadPublisherStateAsync(Guid? requestId, CancellationToken cancellationToken = default)
        {
            await using var connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            var state = await connection.QuerySingleOrDefaultAsync<GcapPublisherState>(new CommandDefinition(GetReadPublisherStateSql(adapterContext.ProviderType), new { RequestId = requestId }, null, adapterContext.TimeoutSecondsForDatabaseTasks, cancellationToken: cancellationToken));
            return state ?? new GcapPublisherState(false, false, null);
        }

        /// <inheritdoc/>
        public async Task<Guid> WriteRequestAsync(string operation, string machineName, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrEmpty(operation);
            ArgumentException.ThrowIfNullOrEmpty(machineName);
            var requestId = Guid.NewGuid();
            var writtenCount = await ExecuteCountingRowsAsync(GetWriteRequestSql(adapterContext.ProviderType), new { RequestId = requestId, Operation = operation, MachineName = machineName }, cancellationToken);
            if (writtenCount != 1)
            {
                throw new InvalidOperationException("gcap.MaintenanceRequest has no row to write the request to. Its cumulative or upgrade script seeds it.");
            }
            return requestId;
        }

        /// <inheritdoc/>
        public async Task<bool> RefreshRequestAsync(Guid requestId, CancellationToken cancellationToken = default)
        {
            return await ExecuteCountingRowsAsync(GetRefreshRequestSql(adapterContext.ProviderType), new { RequestId = requestId }, cancellationToken) == 1;
        }

        /// <inheritdoc/>
        public async Task<bool> ReleaseAsync(Guid requestId, CancellationToken cancellationToken = default)
        {
            return await ExecuteCountingRowsAsync(GetReleaseSql(adapterContext.ProviderType), new { RequestId = requestId }, cancellationToken) == 1;
        }

        /// <summary>
        /// Runs <paramref name="sql"/> alone on a connection of its own and returns the rows it changed: on SQL Server the
        /// statement ends by selecting <c>@@ROWCOUNT</c>.
        /// </summary>
        async Task<int> ExecuteCountingRowsAsync(string sql, object parameters, CancellationToken cancellationToken)
        {
            await using DbConnection connection = await GcapConnections.OpenStandaloneAsync(adapterContext);
            var command = new CommandDefinition(sql, parameters, null, adapterContext.TimeoutSecondsForDatabaseTasks, cancellationToken: cancellationToken);
            return adapterContext.ProviderType == DataAccessProviderType.SQLServer
                ? await connection.ExecuteScalarAsync<int>(command)
                : await connection.ExecuteAsync(command);
        }

        /// <summary>
        /// Returns the statement that reads the publisher's state (@RequestId, the request whose acknowledgement to look
        /// for, may be null).
        /// </summary>
        internal static string GetReadPublisherStateSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT " +
                    $"CASE WHEN l.\"HeartbeatUtc\" >= (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '{PresenceWindowSeconds} seconds' AND l.\"AckOverdueUtc\" IS NULL THEN true ELSE false END AS \"IsPresent\", " +
                    $"CASE WHEN l.\"AckRequestId\" = @RequestId AND r.\"RequestId\" = @RequestId AND l.\"AckRefreshedUtc\" >= r.\"RefreshedUtc\" - INTERVAL '{AcknowledgementWindowMinutes} minutes' THEN true ELSE false END AS \"IsAcknowledged\", " +
                    "l.\"MachineName\" " +
                    "FROM gcap.\"PublisherLease\" l CROSS JOIN gcap.\"MaintenanceRequest\" r WHERE l.\"id\" = 1 AND r.\"id\" = 1;",
                DataAccessProviderType.SQLServer =>
                    "SELECT " +
                    $"CAST(CASE WHEN l.[HeartbeatUtc] >= DATEADD(SECOND, -{PresenceWindowSeconds}, SYSUTCDATETIME()) AND l.[AckOverdueUtc] IS NULL THEN 1 ELSE 0 END AS bit) AS [IsPresent], " +
                    $"CAST(CASE WHEN l.[AckRequestId] = @RequestId AND r.[RequestId] = @RequestId AND l.[AckRefreshedUtc] >= DATEADD(MINUTE, -{AcknowledgementWindowMinutes}, r.[RefreshedUtc]) THEN 1 ELSE 0 END AS bit) AS [IsAcknowledged], " +
                    "l.[MachineName] " +
                    "FROM [gcap].[PublisherLease] l CROSS JOIN [gcap].[MaintenanceRequest] r WHERE l.[id] = 1 AND r.[id] = 1;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that writes a new request (@RequestId, @Operation, @MachineName).
        /// </summary>
        internal static string GetWriteRequestSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"MaintenanceRequest\" SET \"RequestId\" = @RequestId, \"Operation\" = @Operation, " +
                    $"\"State\" = {StateRequested}, \"MachineName\" = @MachineName, \"RequestedUtc\" = c.\"NowUtc\", \"RefreshedUtc\" = c.\"NowUtc\" " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c WHERE \"id\" = 1;",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "UPDATE [gcap].[MaintenanceRequest] SET [RequestId] = @RequestId, [Operation] = @Operation, " +
                    $"[State] = {StateRequested}, [MachineName] = @MachineName, [RequestedUtc] = @NowUtc, [RefreshedUtc] = @NowUtc WHERE [id] = 1; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that refreshes the request if it's still @RequestId and requested.
        /// </summary>
        internal static string GetRefreshRequestSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"MaintenanceRequest\" SET \"RefreshedUtc\" = clock_timestamp() AT TIME ZONE 'UTC' " +
                    $"WHERE \"id\" = 1 AND \"RequestId\" = @RequestId AND \"State\" = {StateRequested};",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[MaintenanceRequest] SET [RefreshedUtc] = SYSUTCDATETIME() " +
                    $"WHERE [id] = 1 AND [RequestId] = @RequestId AND [State] = {StateRequested}; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that releases the request if it's still @RequestId and requested.
        /// </summary>
        internal static string GetReleaseSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    $"UPDATE gcap.\"MaintenanceRequest\" SET \"State\" = {StateReleased} " +
                    $"WHERE \"id\" = 1 AND \"RequestId\" = @RequestId AND \"State\" = {StateRequested};",
                DataAccessProviderType.SQLServer =>
                    $"UPDATE [gcap].[MaintenanceRequest] SET [State] = {StateReleased} " +
                    $"WHERE [id] = 1 AND [RequestId] = @RequestId AND [State] = {StateRequested}; " +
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
