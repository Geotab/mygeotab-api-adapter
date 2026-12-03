#nullable enable
using MyGeotabAPIAdapter.Database.DataAccess;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Interface for a class that keeps this copy of the adapter's writer status in the Cloud Analytics Publisher's schema,
    /// gcap, with the batch manifest switched on. Each writer service records its start; the service tracker announces each
    /// tracking write of a service that has; a hosted service refreshes the heartbeat and marks the rows stopped at a clean
    /// stop. The publisher tells a write that a copy with the switch on announced from one made by a copy that has it off.
    /// </summary>
    public interface IGcapWriterStatusReporter
    {
        /// <summary>
        /// The services that have recorded their start in this process.
        /// </summary>
        IReadOnlyCollection<string> RegisteredServiceIds { get; }

        /// <summary>
        /// Whether the service tracker must announce the tracking writes of <paramref name="serviceId"/>: the batch manifest
        /// is switched on and the service has recorded its start in this process.
        /// </summary>
        /// <param name="serviceId">The service's name, as in OServiceTracking2.ServiceId.</param>
        bool AnnouncesTrackingWritesOf(string serviceId);

        /// <summary>
        /// Announces a tracking write of <paramref name="serviceId"/> in this copy's writer status row, in the unit of work
        /// that made the write. Call it right after the write, only when <see cref="AnnouncesTrackingWritesOf"/> is true.
        /// </summary>
        /// <param name="context">The unit of work context whose unit of work wrote the tracking row.</param>
        /// <param name="serviceId">The service whose tracking row was written.</param>
        /// <param name="trackingId">The id of the tracking row that was written.</param>
        Task AnnounceTrackingWriteAsync(IDatabaseUnitOfWorkContext context, string serviceId, long trackingId);

        /// <summary>
        /// Marks this copy's rows stopped, for every service registered in this process. A failure is logged as a warning;
        /// it never ends the stop.
        /// </summary>
        Task MarkStoppedAsync();

        /// <summary>
        /// Records a writer service's start, before its tracking refresh: checks for a tracking write that no copy of the
        /// adapter announced, recording a writer gap for each table the service writes if there was one, then records this
        /// copy's row for the service and registers the service, so that its tracking writes are announced from then on.
        /// Transient failures are retried; a permanent one is logged and rethrown, so that the service doesn't start. Call
        /// it only with the batch manifest switched on.
        /// </summary>
        /// <param name="adapterService">The service that is starting.</param>
        /// <param name="serviceEnabled">Whether the service is enabled in this copy's configuration.</param>
        Task RecordServiceStartAsync(AdapterService adapterService, bool serviceEnabled);

        /// <summary>
        /// Refreshes the heartbeat of this copy's rows, for every service registered in this process. A failure is logged
        /// as a warning and the next refresh tries again.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        Task RefreshHeartbeatsAsync(CancellationToken cancellationToken);
    }
}
