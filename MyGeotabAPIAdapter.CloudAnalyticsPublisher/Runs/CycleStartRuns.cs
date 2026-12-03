using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// A cycle's start: the marker its registration left, the services held for running on two copies at once, and
    /// each streamed service's live copies.
    /// </summary>
    /// <param name="Marker">The marker the registration left, or the one given when it registered nothing.</param>
    /// <param name="HeldServices">The held services, with their live copies' machines (<see
    /// cref="ConcurrentWriters"/>).</param>
    /// <param name="LiveCopies">Each streamed service with a live copy, with the live copies' machines, for the re-read
    /// before the commit.</param>
    /// <param name="DatabaseUtcNow">The database's clock read at the start, for the re-read before the commit: a status
    /// whose heartbeat or clean stop is at or after it was written since.</param>
    public sealed record CycleStart(MarkerRead Marker, IReadOnlyDictionary<string, IReadOnlyList<string>> HeldServices, IReadOnlyDictionary<string, IReadOnlyList<string>> LiveCopies, DateTime DatabaseUtcNow);

    /// <summary>
    /// The runs each cycle registers at its start, after its clear check and before it builds anything: the snapshots due
    /// on an interval, the repairs the purge summaries need, and the writer gaps' repairs, every number in one marker
    /// swap, with the summaries and writer gaps they consume deleted, the open writer-gap repairs' bounds changed, and the
    /// switched-off tables' skipped keys lowered for their summaries and writer gaps, each table's to the lower of the
    /// two, in the runs' insert transaction. So no swap lands between a cycle's record and its announcement, and a
    /// summary's or a writer gap's hold on retirement passes to its repairs with no moment between them; a switched-off
    /// table's holds nothing once its key is kept. The writer statuses silent too long are deleted in the same
    /// transaction. With nothing to register, delete or change, nothing is written. The services running on two copies
    /// at once come back with the marker, for the build to hold, and so do each service's live copies. A run's
    /// registration isn't held: its tag is fixed at registration, but its rows are read only once the hold lifts, after
    /// every batch then in flight has committed.
    /// <para>A summary is judged by the cursors the last successful start read, none after the publisher's start. The
    /// safety net's purge can commit between a cycle's start and its build, which then reads the entries after the purged
    /// ones and moves the cursor past them; judged by the cursor of the next start, their summary would look published
    /// and be deleted unrepaired. A switched-on table's summary goes with the start that sees it, so one judged now was
    /// written after the last start read its cursors, and batches at or below them were consumed before the purge. One of
    /// batches consumed since then gets a repair of rows already published, which the consumers resolve.</para>
    /// </summary>
    public sealed class CycleStartRuns
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly RunRegistrar registrar;
        readonly IntervalSnapshots intervals;
        readonly WriterGapWatch writerGaps;
        readonly IReadOnlyCollection<string> switchedOn;
        IReadOnlyDictionary<(string TableName, string ServiceId), long> lastStartCursors = new Dictionary<(string TableName, string ServiceId), long>();

        /// <summary>
        /// Initializes a new instance of the <see cref="CycleStartRuns"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the summaries and the cursors.</param>
        /// <param name="registrar">Registers the runs.</param>
        /// <param name="intervals">The snapshots due on an interval.</param>
        /// <param name="writerGaps">The writer gaps' rule and its memory.</param>
        /// <param name="switchedOn">The switched-on tables, whose summaries and writer gaps become repairs.</param>
        public CycleStartRuns(IPublisherStateStore state, RunRegistrar registrar, IntervalSnapshots intervals, WriterGapWatch writerGaps, IReadOnlyCollection<string> switchedOn)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(registrar);
            ArgumentNullException.ThrowIfNull(intervals);
            ArgumentNullException.ThrowIfNull(writerGaps);
            ArgumentNullException.ThrowIfNull(switchedOn);
            this.state = state;
            this.registrar = registrar;
            this.intervals = intervals;
            this.writerGaps = writerGaps;
            this.switchedOn = switchedOn;
        }

        /// <summary>
        /// Registers what's due under <paramref name="marker"/>.
        /// </summary>
        /// <returns>The marker the registration left, <paramref name="marker"/> itself when it registered nothing, and
        /// the services held.</returns>
        public async Task<CycleStart> RegisterAsync(MarkerRead marker, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            // The cursors as this start finds them, for the next start to judge the summaries this one doesn't see: only the
            // build moves them.
            var cursors = (await state.ReadStreamProgressAsync(cancellationToken)).ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
            var snapshots = await intervals.DueAsync(cancellationToken);
            var summaries = await state.ReadPurgeSummariesAsync(cancellationToken);
            var repairs = summaries.Count == 0 ? PurgeRepairPlan.None : PurgeRepairs.Plan(summaries, lastStartCursors, switchedOn);
            var gaps = await writerGaps.PlanAsync(marker.Content.Generation, switchedOn, cancellationToken);
            var requests = snapshots.Select(table => new RunRequest(table, RunKind.Snapshot, RunReasons.Interval)).Concat(repairs.Requests).Concat(gaps.Requests).ToList();
            var skippedKeys = repairs.SkippedKeys.Concat(gaps.SkippedKeys)
                .GroupBy(key => key.TableName, StringComparer.Ordinal)
                .Select(table => new TableEffect(table.Key, table.Min(key => key.SkippedKeyMin)))
                .ToList();
            var consumption = new RunConsumption(repairs.ConsumedSummaryIds, gaps.ConsumedRowIds, gaps.BoundsChanges, skippedKeys) { RemovedStatuses = gaps.RemovedStatuses };
            if (requests.Count == 0 && consumption.IsEmpty)
            {
                writerGaps.Commit(gaps);
                lastStartCursors = cursors;
                return new CycleStart(marker, gaps.HeldServices, gaps.LiveCopies, gaps.DatabaseUtcNow);
            }
            var registered = await registrar.RegisterAsync(marker, requests, consumption, cancellationToken);
            writerGaps.Commit(gaps);
            lastStartCursors = cursors;
            foreach (var (summary, why) in repairs.Dropped)
            {
                logger.Info($"Deleted purge summary {summary.Id.ToString(CultureInfo.InvariantCulture)} of {summary.TableName}, manifest ids {summary.FirstManifestId.ToString(CultureInfo.InvariantCulture)} to {summary.LastManifestId.ToString(CultureInfo.InvariantCulture)}, without a repair: {why}.");
            }
            return new CycleStart(registered.Marker, gaps.HeldServices, gaps.LiveCopies, gaps.DatabaseUtcNow);
        }
    }
}
