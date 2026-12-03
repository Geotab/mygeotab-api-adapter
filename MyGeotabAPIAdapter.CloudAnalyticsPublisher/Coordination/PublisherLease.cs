using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// The publisher's lease on its adapter database, which keeps a second publisher off it: two would purge each other's
    /// unpublished records. Start-up step 7 takes it; the coordinator renews its heartbeat; a clean stop releases it, so the
    /// adapter stops waiting for this publisher at once and a successor needs no override.
    /// </summary>
    public sealed class PublisherLease
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherLeaseStore store;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherLease"/> class.
        /// </summary>
        public PublisherLease(IPublisherLeaseStore store)
        {
            this.store = store;
        }

        /// <summary>
        /// The lease's id once taken; null before.
        /// </summary>
        public Guid? LeaseId { get; private set; }

        /// <summary>
        /// Returns this process's identity, with a new lease id.
        /// </summary>
        public static PublisherIdentity CreateIdentity()
        {
            var version = typeof(PublisherLease).Assembly.GetName().Version?.ToString() ?? "unknown";
            return new PublisherIdentity(Guid.NewGuid(), Environment.MachineName, Environment.ProcessId, version);
        }

        /// <summary>
        /// Takes the lease (start-up step 7).
        /// </summary>
        /// <exception cref="StartupRefusedException">Another publisher holds it, or it can't be taken.</exception>
        public async Task TakeAsync(PublisherIdentity identity, bool disableMachineNameValidation, CancellationToken cancellationToken)
        {
            if (disableMachineNameValidation)
            {
                logger.Warn(GetOverrideWarning());
            }
            var result = await store.TakeAsync(identity, disableMachineNameValidation, cancellationToken);
            if (result.Outcome != LeaseTakeOutcome.Taken)
            {
                throw new StartupRefusedException(GetRefusal(result, identity.MachineName));
            }
            LeaseId = identity.LeaseId;
            var takeoverWarning = GetTakeoverWarning(result.Found, identity.MachineName);
            if (takeoverWarning != null)
            {
                logger.Warn(takeoverWarning);
            }
            logger.Info($"Took the lease on the adapter database: lease {identity.LeaseId}, process {identity.ProcessId.ToString(CultureInfo.InvariantCulture)} on {identity.MachineName}.");
        }

        /// <summary>
        /// Renews the heartbeat; false when the lease was lost.
        /// </summary>
        public Task<bool> HeartbeatAsync(CancellationToken cancellationToken)
        {
            return store.HeartbeatAsync(RequireLeaseId(), cancellationToken);
        }

        /// <summary>
        /// Releases the lease on a clean stop; false when it was never taken or was lost, which changes nothing.
        /// </summary>
        public async Task<bool> ReleaseAsync(CancellationToken cancellationToken)
        {
            if (LeaseId is not Guid leaseId)
            {
                return false;
            }
            var released = await store.ReleaseAsync(leaseId, cancellationToken);
            if (released)
            {
                logger.Info($"Released the lease on the adapter database (lease {leaseId}).");
            }
            else
            {
                logger.Warn($"Couldn't release the lease on the adapter database: it's no longer this publisher's (lease {leaseId}).");
            }
            return released;
        }

        Guid RequireLeaseId()
        {
            return LeaseId ?? throw new InvalidOperationException("The lease hasn't been taken.");
        }

        /// <summary>
        /// The warning logged at every start while machine-name validation is off.
        /// </summary>
        internal static string GetOverrideWarning()
        {
            return $"Machine-name validation is off ({PublisherSettingsReader.DisableMachineNameValidationKey} is true): the publisher takes over a stale lease that names another machine. Leave it off only where the machine's name changes at every start, as a container's can, and make sure no other publisher runs against this adapter database.";
        }

        /// <summary>
        /// Returns why the start is refused, for a take that didn't take the lease.
        /// </summary>
        internal static string GetRefusal(LeaseTakeResult result, string machineName)
        {
            var found = result.Found;
            if (result.Outcome == LeaseTakeOutcome.NoRow || found == null)
            {
                return "The table gcap.PublisherLease has no row, so the publisher can't take its lease. The publisher's cumulative schema script seeds it: insert its one row, with id 1.";
            }
            if (result.Outcome == LeaseTakeOutcome.HeldFresh)
            {
                var where = found.MachineName == machineName ? $"on this machine, {machineName}" : $"on {found.MachineName ?? "an unnamed machine"}";
                return $"Another Cloud Analytics Publisher holds the lease on this adapter database: process {Describe(found.ProcessId)} {where}, version {found.PublisherVersion ?? "unknown"}, started {Describe(found.StartedUtc)}, last heartbeat {Describe(found.HeartbeatAgeSeconds)} seconds ago. Only one publisher may run per adapter database. Stop the other one; if it stopped without releasing the lease (a crash or a kill), the lease expires {PublisherLeaseStore.StaleAfterSeconds.ToString(CultureInfo.InvariantCulture)} seconds after its last heartbeat, and the next start takes it.";
            }
            return $"The lease on this adapter database belongs to a Cloud Analytics Publisher on another machine, {found.MachineName} (process {Describe(found.ProcessId)}), whose last heartbeat was {Describe(found.HeartbeatAgeSeconds)} seconds ago. It didn't release the lease, so it may have crashed, or it may still be running without reaching the database. If it's gone for good, set {PublisherSettingsReader.DisableMachineNameValidationKey} to true to take over its lease.";
        }

        /// <summary>
        /// Returns the warning for a take that replaced a stale lease, or null when the lease was empty.
        /// </summary>
        internal static string? GetTakeoverWarning(LeaseRow? found, string machineName)
        {
            if (found?.HeartbeatUtc == null)
            {
                return null;
            }
            var previous = $"process {Describe(found.ProcessId)}, last heartbeat {Describe(found.HeartbeatAgeSeconds)} seconds ago";
            if (found.MachineName == null || found.MachineName == machineName)
            {
                return $"Took over the stale lease of an earlier publisher process on this machine ({previous}), which stopped without releasing it: a crash or a kill.";
            }
            return $"Took over the stale lease of the publisher on {found.MachineName} ({previous}), because machine-name validation is off. If that publisher is still running, stop it at once: two publishers on one adapter database purge each other's unpublished records.";
        }

        static string Describe(int? value)
        {
            return value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        }

        static string Describe(DateTime? utc)
        {
            return utc == null ? "at an unknown time" : $"{utc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC";
        }
    }
}
