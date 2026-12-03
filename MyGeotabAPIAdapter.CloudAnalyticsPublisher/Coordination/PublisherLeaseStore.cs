using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Data;
using System.Data.Common;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// The publisher taking the lease: a new lease id, and the machine, process and version the lease records.
    /// </summary>
    public sealed record PublisherIdentity(Guid LeaseId, string MachineName, int ProcessId, string PublisherVersion);

    /// <summary>
    /// The lease's row as a take found it, its heartbeat judged by the database's clock.
    /// </summary>
    public sealed class LeaseRow
    {
        public Guid? LeaseId { get; set; }
        public string? MachineName { get; set; }
        public int? ProcessId { get; set; }
        public string? PublisherVersion { get; set; }
        public DateTime? StartedUtc { get; set; }
        public DateTime? HeartbeatUtc { get; set; }

        /// <summary>
        /// Whether the heartbeat is within <see cref="PublisherLeaseStore.StaleAfterSeconds"/> of the database's clock.
        /// </summary>
        public bool IsFresh { get; set; }

        /// <summary>
        /// The heartbeat's age in whole seconds by the database's clock; null without a heartbeat.
        /// </summary>
        public int? HeartbeatAgeSeconds { get; set; }
    }

    /// <summary>
    /// How a take ended.
    /// </summary>
    public enum LeaseTakeOutcome
    {
        /// <summary>The lease was empty (never held, or released by a clean stop) or stale, and is now this publisher's.</summary>
        Taken,

        /// <summary>A publisher's heartbeat is fresh: another process, on this machine or another.</summary>
        HeldFresh,

        /// <summary>The lease is stale, but it names another machine and machine-name validation is on.</summary>
        StaleOnAnotherMachine,

        /// <summary>gcap.PublisherLease has no row.</summary>
        NoRow
    }

    /// <summary>
    /// What a take found and did.
    /// </summary>
    /// <param name="Outcome">How it ended.</param>
    /// <param name="Found">The row as the take found it, before taking it; null when there's no row.</param>
    public sealed record LeaseTakeResult(LeaseTakeOutcome Outcome, LeaseRow? Found);

    /// <summary>
    /// What a coordinator tick reads in one statement: the lease, the adapter's maintenance request, and the lease's
    /// acknowledgement of it, judged by the database's clock.
    /// </summary>
    public sealed class CoordinatorState
    {
        /// <summary>
        /// Whether the lease is still this publisher's.
        /// </summary>
        public bool LeaseHeld { get; set; }

        public Guid? RequestId { get; set; }
        public string? Operation { get; set; }
        public string? RequestMachineName { get; set; }

        /// <summary>
        /// Requested, and refreshed within <see cref="PublisherLeaseStore.RequestAbandonedAfterMinutes"/> of the database's
        /// clock.
        /// </summary>
        public bool RequestActive { get; set; }

        /// <summary>
        /// Requested, but not refreshed for <see cref="PublisherLeaseStore.RequestAbandonedAfterMinutes"/>: the adapter
        /// stopped mid-run.
        /// </summary>
        public bool RequestAbandoned { get; set; }

        /// <summary>
        /// The lease's acknowledgement names the request and its latest refresh.
        /// </summary>
        public bool RequestAcknowledged { get; set; }

        /// <summary>
        /// The lease says the acknowledgement is overdue.
        /// </summary>
        public bool AckOverdue { get; set; }
    }

    /// <summary>
    /// Interface for the lease's row, gcap.PublisherLease. Every time written comes from the database's clock, and every
    /// write after the take is conditioned on the lease id, so a publisher that lost the lease can't write into its
    /// successor's.
    /// </summary>
    public interface IPublisherLeaseStore
    {
        /// <summary>
        /// Takes the lease if it's empty, or stale and the machine rule allows: a stale lease naming another machine only
        /// when <paramref name="allowOtherMachine"/> is true.
        /// </summary>
        Task<LeaseTakeResult> TakeAsync(PublisherIdentity identity, bool allowOtherMachine, CancellationToken cancellationToken);

        /// <summary>
        /// Renews the heartbeat; false when the lease is no longer <paramref name="leaseId"/>: lost.
        /// </summary>
        Task<bool> HeartbeatAsync(Guid leaseId, CancellationToken cancellationToken);

        /// <summary>
        /// Releases the lease on a clean stop, clearing the heartbeat and any overdue acknowledgement; false when the lease
        /// is no longer <paramref name="leaseId"/>, which changes nothing.
        /// </summary>
        Task<bool> ReleaseAsync(Guid leaseId, CancellationToken cancellationToken);

        /// <summary>
        /// Reads what a coordinator tick needs.
        /// </summary>
        Task<CoordinatorState> ReadCoordinatorStateAsync(Guid leaseId, CancellationToken cancellationToken);

        /// <summary>
        /// Acknowledges the request, copying its id and latest refresh time into the lease in the statement itself, and
        /// clears any overdue flag; false when the lease is no longer <paramref name="leaseId"/> or the request is no longer
        /// <paramref name="requestId"/> and requested.
        /// </summary>
        Task<bool> AcknowledgeAsync(Guid leaseId, Guid requestId, CancellationToken cancellationToken);

        /// <summary>
        /// Says the acknowledgement is overdue, from the database's clock, unless it already says so; false when it did
        /// already, or the lease is no longer <paramref name="leaseId"/>.
        /// </summary>
        Task<bool> SetAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken);

        /// <summary>
        /// Clears the overdue flag; false when it wasn't set, or the lease is no longer <paramref name="leaseId"/>.
        /// </summary>
        Task<bool> ClearAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The <see cref="IPublisherLeaseStore"/>. The take reads the row under a lock, then takes it with one update carrying
    /// the same conditions, in one transaction, so two publishers starting together can't both take it. On SQL Server each
    /// statement whose row count matters reads it with <c>@@ROWCOUNT</c>, which SET NOCOUNT ON doesn't hide.
    /// </summary>
    public sealed class PublisherLeaseStore : IPublisherLeaseStore
    {
        /// <summary>
        /// A lease whose heartbeat is older than this is stale. The adapter's presence window is the same.
        /// </summary>
        public const int StaleAfterSeconds = 120;

        /// <summary>
        /// A request not refreshed for this long is abandoned: the adapter stopped mid-run.
        /// </summary>
        public const int RequestAbandonedAfterMinutes = 10;

        /// <summary>
        /// The timeout of the lease's statements, in seconds: well inside <see cref="StaleAfterSeconds"/>, so a statement
        /// that hangs fails while the lease is still fresh.
        /// </summary>
        internal const int CommandTimeoutSeconds = 30;

        /// <summary>
        /// gcap.MaintenanceRequest.State for a request in place.
        /// </summary>
        internal const short RequestStateRequested = 1;

        readonly IDatabaseUnitOfWorkContext context;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherLeaseStore"/> class.
        /// </summary>
        /// <param name="context">The context whose standalone connections, as the publisher's login, the store opens.</param>
        public PublisherLeaseStore(IDatabaseUnitOfWorkContext context)
        {
            this.context = context;
        }

        /// <inheritdoc/>
        public async Task<LeaseTakeResult> TakeAsync(PublisherIdentity identity, bool allowOtherMachine, CancellationToken cancellationToken)
        {
            var providerType = context.ProviderType;
            await using var connection = await PublisherConnections.OpenAsync(context);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var found = await connection.QuerySingleOrDefaultAsync<LeaseRow>(new CommandDefinition(GetLockSql(providerType), null, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken));
            var outcome = Decide(found, identity.MachineName, allowOtherMachine);
            if (outcome != LeaseTakeOutcome.Taken)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new LeaseTakeResult(outcome, found);
            }
            var parameters = new { identity.LeaseId, identity.MachineName, identity.ProcessId, identity.PublisherVersion, AllowOtherMachine = allowOtherMachine };
            var takenCount = await ExecuteCountingRowsAsync(connection, transaction, GetTakeSql(providerType), parameters, cancellationToken);
            if (takenCount != 1)
            {
                // The row is locked, so nothing can have changed it since it was read.
                throw new InvalidOperationException($"The lease was free when read under its lock, but taking it changed {takenCount} rows.");
            }
            await transaction.CommitAsync(cancellationToken);
            return new LeaseTakeResult(LeaseTakeOutcome.Taken, found);
        }

        /// <inheritdoc/>
        public async Task<bool> HeartbeatAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await ExecuteCountingRowsAsync(connection, null, GetHeartbeatSql(context.ProviderType), new { LeaseId = leaseId }, cancellationToken) == 1;
        }

        /// <inheritdoc/>
        public async Task<bool> ReleaseAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await ExecuteCountingRowsAsync(connection, null, GetReleaseSql(context.ProviderType), new { LeaseId = leaseId }, cancellationToken) == 1;
        }

        /// <inheritdoc/>
        public async Task<CoordinatorState> ReadCoordinatorStateAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await connection.QuerySingleAsync<CoordinatorState>(new CommandDefinition(GetCoordinatorStateSql(context.ProviderType), new { LeaseId = leaseId }, null, CommandTimeoutSeconds, cancellationToken: cancellationToken));
        }

        /// <inheritdoc/>
        public async Task<bool> AcknowledgeAsync(Guid leaseId, Guid requestId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await ExecuteCountingRowsAsync(connection, null, GetAcknowledgeSql(context.ProviderType), new { LeaseId = leaseId, RequestId = requestId }, cancellationToken) == 1;
        }

        /// <inheritdoc/>
        public async Task<bool> SetAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await ExecuteCountingRowsAsync(connection, null, GetSetAckOverdueSql(context.ProviderType), new { LeaseId = leaseId }, cancellationToken) == 1;
        }

        /// <inheritdoc/>
        public async Task<bool> ClearAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken)
        {
            await using var connection = await PublisherConnections.OpenAsync(context);
            return await ExecuteCountingRowsAsync(connection, null, GetClearAckOverdueSql(context.ProviderType), new { LeaseId = leaseId }, cancellationToken) == 1;
        }

        async Task<int> ExecuteCountingRowsAsync(DbConnection connection, DbTransaction? transaction, string sql, object parameters, CancellationToken cancellationToken)
        {
            var command = new CommandDefinition(sql, parameters, transaction, CommandTimeoutSeconds, cancellationToken: cancellationToken);
            return context.ProviderType == DataAccessProviderType.SQLServer
                ? await connection.ExecuteScalarAsync<int>(command)
                : await connection.ExecuteAsync(command);
        }

        /// <summary>
        /// Decides a take from the row read under its lock. An empty lease is anyone's: a clean stop releases it so a
        /// successor needs no override. A fresh one is no one else's, this machine's included: a second copy, or a crashed
        /// one restarted within the window, which waits for it to go stale. A stale one naming another machine needs the
        /// override, since that publisher may still be running out of the database's reach.
        /// </summary>
        internal static LeaseTakeOutcome Decide(LeaseRow? found, string machineName, bool allowOtherMachine)
        {
            if (found == null)
            {
                return LeaseTakeOutcome.NoRow;
            }
            if (found.HeartbeatUtc == null)
            {
                return LeaseTakeOutcome.Taken;
            }
            if (found.IsFresh)
            {
                return LeaseTakeOutcome.HeldFresh;
            }
            return found.MachineName == null || found.MachineName == machineName || allowOtherMachine ? LeaseTakeOutcome.Taken : LeaseTakeOutcome.StaleOnAnotherMachine;
        }

        /// <summary>
        /// Returns the statement that reads the lease's row and locks it until the transaction ends.
        /// </summary>
        internal static string GetLockSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT l.\"LeaseId\", l.\"MachineName\", l.\"ProcessId\", l.\"PublisherVersion\", l.\"StartedUtc\", l.\"HeartbeatUtc\", " +
                    $"COALESCE(l.\"HeartbeatUtc\" >= (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '{StaleAfterSeconds} seconds', false) AS \"IsFresh\", " +
                    "CAST(FLOOR(EXTRACT(EPOCH FROM ((clock_timestamp() AT TIME ZONE 'UTC') - l.\"HeartbeatUtc\"))) AS integer) AS \"HeartbeatAgeSeconds\" " +
                    "FROM gcap.\"PublisherLease\" l WHERE l.\"id\" = 1 FOR UPDATE;",
                DataAccessProviderType.SQLServer =>
                    "SELECT [LeaseId], [MachineName], [ProcessId], [PublisherVersion], [StartedUtc], [HeartbeatUtc], " +
                    $"CAST(CASE WHEN [HeartbeatUtc] >= DATEADD(SECOND, -{StaleAfterSeconds}, SYSUTCDATETIME()) THEN 1 ELSE 0 END AS bit) AS [IsFresh], " +
                    "CAST(DATEDIFF_BIG(MILLISECOND, [HeartbeatUtc], SYSUTCDATETIME()) / 1000 AS int) AS [HeartbeatAgeSeconds] " +
                    "FROM [gcap].[PublisherLease] WITH (UPDLOCK, HOLDLOCK) WHERE [id] = 1;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that takes the lease (@LeaseId, @MachineName, @ProcessId, @PublisherVersion,
        /// @AllowOtherMachine) where it's empty, or stale and the machine rule allows, clearing the acknowledgement columns.
        /// </summary>
        internal static string GetTakeSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" SET \"LeaseId\" = @LeaseId, \"MachineName\" = @MachineName, \"ProcessId\" = @ProcessId, \"PublisherVersion\" = @PublisherVersion, " +
                    "\"StartedUtc\" = c.\"NowUtc\", \"HeartbeatUtc\" = c.\"NowUtc\", \"AckRequestId\" = NULL, \"AckRefreshedUtc\" = NULL, \"AckUtc\" = NULL, \"AckOverdueUtc\" = NULL " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c " +
                    $"WHERE \"id\" = 1 AND (\"HeartbeatUtc\" IS NULL OR (\"HeartbeatUtc\" < c.\"NowUtc\" - INTERVAL '{StaleAfterSeconds} seconds' " +
                    "AND (\"MachineName\" IS NULL OR \"MachineName\" = @MachineName OR @AllowOtherMachine)));",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "UPDATE [gcap].[PublisherLease] SET [LeaseId] = @LeaseId, [MachineName] = @MachineName, [ProcessId] = @ProcessId, [PublisherVersion] = @PublisherVersion, " +
                    "[StartedUtc] = @NowUtc, [HeartbeatUtc] = @NowUtc, [AckRequestId] = NULL, [AckRefreshedUtc] = NULL, [AckUtc] = NULL, [AckOverdueUtc] = NULL " +
                    $"WHERE [id] = 1 AND ([HeartbeatUtc] IS NULL OR ([HeartbeatUtc] < DATEADD(SECOND, -{StaleAfterSeconds}, @NowUtc) " +
                    "AND ([MachineName] IS NULL OR [MachineName] = @MachineName OR @AllowOtherMachine = 1))); " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that renews the heartbeat while the lease is still @LeaseId.
        /// </summary>
        internal static string GetHeartbeatSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = clock_timestamp() AT TIME ZONE 'UTC' WHERE \"id\" = 1 AND \"LeaseId\" = @LeaseId;",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = SYSUTCDATETIME() WHERE [id] = 1 AND [LeaseId] = @LeaseId; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that releases the lease while it's still @LeaseId: no heartbeat, nothing overdue.
        /// </summary>
        internal static string GetReleaseSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = NULL, \"AckOverdueUtc\" = NULL WHERE \"id\" = 1 AND \"LeaseId\" = @LeaseId;",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = NULL, [AckOverdueUtc] = NULL WHERE [id] = 1 AND [LeaseId] = @LeaseId; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that reads a coordinator tick's state (@LeaseId), one row even when a row is missing: a
        /// missing lease is a lost one, a missing request none.
        /// </summary>
        internal static string GetCoordinatorStateSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "SELECT COALESCE(l.\"LeaseId\" = @LeaseId, false) AS \"LeaseHeld\", " +
                    "r.\"RequestId\", r.\"Operation\", r.\"MachineName\" AS \"RequestMachineName\", " +
                    $"COALESCE(r.\"State\" = {RequestStateRequested} AND r.\"RefreshedUtc\" >= c.\"NowUtc\" - INTERVAL '{RequestAbandonedAfterMinutes} minutes', false) AS \"RequestActive\", " +
                    $"COALESCE(r.\"State\" = {RequestStateRequested} AND r.\"RefreshedUtc\" < c.\"NowUtc\" - INTERVAL '{RequestAbandonedAfterMinutes} minutes', false) AS \"RequestAbandoned\", " +
                    "COALESCE(l.\"AckRequestId\" = r.\"RequestId\" AND l.\"AckRefreshedUtc\" = r.\"RefreshedUtc\", false) AS \"RequestAcknowledged\", " +
                    "COALESCE(l.\"AckOverdueUtc\" IS NOT NULL, false) AS \"AckOverdue\" " +
                    "FROM (SELECT clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\") c " +
                    "LEFT JOIN gcap.\"PublisherLease\" l ON l.\"id\" = 1 LEFT JOIN gcap.\"MaintenanceRequest\" r ON r.\"id\" = 1;",
                DataAccessProviderType.SQLServer =>
                    "DECLARE @NowUtc datetime2(7) = SYSUTCDATETIME(); " +
                    "SELECT CAST(CASE WHEN l.[LeaseId] = @LeaseId THEN 1 ELSE 0 END AS bit) AS [LeaseHeld], " +
                    "r.[RequestId], r.[Operation], r.[MachineName] AS [RequestMachineName], " +
                    $"CAST(CASE WHEN r.[State] = {RequestStateRequested} AND r.[RefreshedUtc] >= DATEADD(MINUTE, -{RequestAbandonedAfterMinutes}, @NowUtc) THEN 1 ELSE 0 END AS bit) AS [RequestActive], " +
                    $"CAST(CASE WHEN r.[State] = {RequestStateRequested} AND r.[RefreshedUtc] < DATEADD(MINUTE, -{RequestAbandonedAfterMinutes}, @NowUtc) THEN 1 ELSE 0 END AS bit) AS [RequestAbandoned], " +
                    "CAST(CASE WHEN l.[AckRequestId] = r.[RequestId] AND l.[AckRefreshedUtc] = r.[RefreshedUtc] THEN 1 ELSE 0 END AS bit) AS [RequestAcknowledged], " +
                    "CAST(CASE WHEN l.[AckOverdueUtc] IS NOT NULL THEN 1 ELSE 0 END AS bit) AS [AckOverdue] " +
                    "FROM (SELECT 1 AS [One]) o " +
                    "LEFT JOIN [gcap].[PublisherLease] l ON l.[id] = 1 LEFT JOIN [gcap].[MaintenanceRequest] r ON r.[id] = 1;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that acknowledges the request (@LeaseId, @RequestId), copying its id and refresh time.
        /// </summary>
        internal static string GetAcknowledgeSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" l SET \"AckRequestId\" = r.\"RequestId\", \"AckRefreshedUtc\" = r.\"RefreshedUtc\", " +
                    "\"AckUtc\" = clock_timestamp() AT TIME ZONE 'UTC', \"AckOverdueUtc\" = NULL FROM gcap.\"MaintenanceRequest\" r " +
                    $"WHERE l.\"id\" = 1 AND l.\"LeaseId\" = @LeaseId AND r.\"id\" = 1 AND r.\"RequestId\" = @RequestId AND r.\"State\" = {RequestStateRequested};",
                DataAccessProviderType.SQLServer =>
                    "UPDATE l SET l.[AckRequestId] = r.[RequestId], l.[AckRefreshedUtc] = r.[RefreshedUtc], " +
                    "l.[AckUtc] = SYSUTCDATETIME(), l.[AckOverdueUtc] = NULL FROM [gcap].[PublisherLease] l CROSS JOIN [gcap].[MaintenanceRequest] r " +
                    $"WHERE l.[id] = 1 AND l.[LeaseId] = @LeaseId AND r.[id] = 1 AND r.[RequestId] = @RequestId AND r.[State] = {RequestStateRequested}; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that sets the overdue flag (@LeaseId) unless it's set.
        /// </summary>
        internal static string GetSetAckOverdueSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" SET \"AckOverdueUtc\" = clock_timestamp() AT TIME ZONE 'UTC' WHERE \"id\" = 1 AND \"LeaseId\" = @LeaseId AND \"AckOverdueUtc\" IS NULL;",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[PublisherLease] SET [AckOverdueUtc] = SYSUTCDATETIME() WHERE [id] = 1 AND [LeaseId] = @LeaseId AND [AckOverdueUtc] IS NULL; " +
                    "SELECT @@ROWCOUNT;",
                _ => throw UnsupportedProvider(providerType)
            };
        }

        /// <summary>
        /// Returns the statement that clears the overdue flag (@LeaseId).
        /// </summary>
        internal static string GetClearAckOverdueSql(DataAccessProviderType providerType)
        {
            return providerType switch
            {
                DataAccessProviderType.PostgreSQL =>
                    "UPDATE gcap.\"PublisherLease\" SET \"AckOverdueUtc\" = NULL WHERE \"id\" = 1 AND \"LeaseId\" = @LeaseId AND \"AckOverdueUtc\" IS NOT NULL;",
                DataAccessProviderType.SQLServer =>
                    "UPDATE [gcap].[PublisherLease] SET [AckOverdueUtc] = NULL WHERE [id] = 1 AND [LeaseId] = @LeaseId AND [AckOverdueUtc] IS NOT NULL; " +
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
