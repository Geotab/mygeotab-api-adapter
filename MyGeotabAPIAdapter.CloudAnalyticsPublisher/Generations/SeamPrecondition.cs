using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The condition for a first start, of a destination or of any new generation: the batch manifest's switch is on in
    /// every running copy of the adapter. Each manifest-writing service's last tracking write, and the maintenance
    /// service's, must be announced: its tracking row's <c>RecordLastChangedUtc</c> equals the <c>LastTrackingUtc</c> of
    /// one of its <c>WriterStatus</c> rows. Every copy refreshes the tracking rows of all its services when it starts,
    /// disabled ones included, so once each copy has restarted with the switch on every last write is announced, and a
    /// copy still running with the switch off keeps writing unannounced. Values are compared, not clocks.
    /// </summary>
    public sealed class SeamPrecondition
    {
        /// <summary>
        /// The adapter's maintenance service, as its tracking and writer-status rows name it: the adapter's service names
        /// are its enum's, which the publisher can't reference.
        /// </summary>
        public const string MaintenanceServiceId = "DatabaseMaintenanceService2";

        /// <summary>
        /// How many times the check reads the tracking rows and the statuses before it judges what it read last, while
        /// writes keep moving a stamp between the reads.
        /// </summary>
        public const int ReadAttempts = 5;

        readonly ISourceStateReader source;
        readonly IPublisherStateStore state;

        /// <summary>
        /// Initializes a new instance of the <see cref="SeamPrecondition"/> class.
        /// </summary>
        public SeamPrecondition(ISourceStateReader source, IPublisherStateStore state)
        {
            this.source = source;
            this.state = state;
        }

        /// <summary>
        /// The services the condition covers: the 22 that write the manifest, then the maintenance service.
        /// </summary>
        public static IReadOnlyList<string> ServiceIds { get; } = GcapStreamCatalog.Streams
            .Select(stream => stream.ServiceId)
            .Distinct(StringComparer.Ordinal)
            .Append(MaintenanceServiceId)
            .ToArray();

        /// <summary>
        /// Refuses unless the condition holds.
        /// </summary>
        /// <exception cref="StartupRefusedException">A service's last tracking write wasn't announced; the message names the
        /// services.</exception>
        public async Task CheckAsync(CancellationToken cancellationToken)
        {
            // Read apart and matched here: the two tables' service columns may differ in collation. The tracking rows are
            // read again after the statuses, and the three reads repeated while a write committed between them moved a
            // covered service's stamp: the statuses may announce that later write, and the stamp read first can't be
            // judged against them. After the last attempt the condition is judged on what was read, as before.
            IReadOnlyList<TrackingRow> tracking;
            IReadOnlyList<WriterStatusRow> statuses;
            var attempt = 0;
            do
            {
                tracking = await source.ReadTrackingRowsAsync(cancellationToken);
                statuses = await state.ReadWriterStatusesAsync(cancellationToken);
            }
            while (++attempt < ReadAttempts && WriterGaps.Unsettled(tracking, await source.ReadTrackingRowsAsync(cancellationToken)).Any(serviceId => ServiceIds.Contains(serviceId, StringComparer.Ordinal)));
            var unannounced = FindUnannounced(tracking, statuses);
            if (unannounced.Count != 0)
            {
                var services = string.Join(", ", unannounced.Select(row => $"{row.ServiceId} (written {MarkerContent.FormatTime(row.RecordLastChangedUtc)}{(string.IsNullOrEmpty(row.MachineName) ? string.Empty : $" by {row.MachineName}")})"));
                throw new StartupRefusedException($"The batch manifest's switch isn't on in every running copy of the adapter: these services' last tracking writes weren't announced: {services}. Turn the switch on in every copy of the adapter and restart it, then start the publisher.");
            }
        }

        /// <summary>
        /// The tracking rows of the covered services that none of their <c>WriterStatus</c> rows announced, by service. A
        /// service with no tracking row has written nothing, so it has nothing to announce.
        /// </summary>
        public static IReadOnlyList<TrackingRow> FindUnannounced(IReadOnlyList<TrackingRow> tracking, IReadOnlyList<WriterStatusRow> statuses)
        {
            ArgumentNullException.ThrowIfNull(tracking);
            ArgumentNullException.ThrowIfNull(statuses);
            return tracking
                .Where(row => ServiceIds.Contains(row.ServiceId, StringComparer.Ordinal))
                .Where(row => statuses.Any(status => string.Equals(status.ServiceId, row.ServiceId, StringComparison.Ordinal) && status.LastTrackingUtc == row.RecordLastChangedUtc) == false)
                .OrderBy(row => row.ServiceId, StringComparer.Ordinal)
                .ToList();
        }
    }
}
