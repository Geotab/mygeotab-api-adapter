using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// The writer gaps' memory for the publisher's life: each service's tracking stamp as the last cycle saw it, and when
    /// each standing warning was last logged. Each cycle's start reads what <see cref="WriterGaps"/> needs and plans; once
    /// the plan is registered, the watch keeps its observations and logs what it changed and what stands, each standing
    /// warning at most once an hour. A restart forgets it all, which only delays: a gap is found again two cycles on.
    /// It also keeps the services last held for running on two copies, to log when a hold ends.
    /// </summary>
    public sealed class WriterGapWatch
    {
        /// <summary>
        /// How often a standing warning is logged again.
        /// </summary>
        public static readonly TimeSpan NoticeInterval = TimeSpan.FromHours(1);

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly ISourceStateReader source;
        readonly IPublisherStateStore state;
        readonly int lookbackDays;
        readonly TimeProvider clock;
        readonly Dictionary<string, long> noticed = new(StringComparer.Ordinal);
        IReadOnlyDictionary<string, TrackingObservation> observations = new Dictionary<string, TrackingObservation>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, IReadOnlyList<string>> held = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        /// <summary>
        /// Initializes a new instance of the <see cref="WriterGapWatch"/> class.
        /// </summary>
        /// <param name="source">The adapter's tables, for the tracking rows and the database's clock.</param>
        /// <param name="state"><c>gcap</c>'s state, for the writer statuses, the writer gaps and the repairs.</param>
        /// <param name="lookbackDays">How many days before a gap's stamps its repair's keys reach.</param>
        /// <param name="clock">The monotonic clock.</param>
        public WriterGapWatch(ISourceStateReader source, IPublisherStateStore state, int lookbackDays, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentOutOfRangeException.ThrowIfLessThan(lookbackDays, 1);
            ArgumentNullException.ThrowIfNull(clock);
            this.source = source;
            this.state = state;
            this.lookbackDays = lookbackDays;
            this.clock = clock;
        }

        /// <summary>
        /// Reads what the rule needs, and plans this cycle's start.
        /// </summary>
        /// <param name="generation">The marker's generation, whose repairs count.</param>
        /// <param name="switchedOn">The switched-on tables.</param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        public async Task<WriterGapPlan> PlanAsync(long generation, IReadOnlyCollection<string> switchedOn, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(switchedOn);
            // The database's clock before anything else: a writer status written after the reads start is newer than
            // it, however long the reads wait on locks, so the re-read before the commit sees that copy as started
            // since.
            var databaseUtcNow = await source.ReadDatabaseUtcNowAsync(cancellationToken);
            // Then the tracking rows: a copy starting with the switch on records its writer gaps before it announces a
            // write, so a write seen announced here has its writer gaps in the read that follows.
            var tracking = await source.ReadTrackingRowsAsync(cancellationToken);
            var statuses = await state.ReadWriterStatusesAsync(cancellationToken);
            // Then the tracking rows again: a write committed between the first two reads moves its stamp, and the
            // statuses may announce it already, so that service's stamp read first can't be judged this cycle.
            var unsettled = WriterGaps.Unsettled(tracking, await source.ReadTrackingRowsAsync(cancellationToken));
            var rows = await state.ReadWriterGapsAsync(cancellationToken);
            var repairs = await state.ReadWriterGapRepairsAsync(generation, cancellationToken);
            var skippedKeys = (await state.ReadPublishedTablesAsync(cancellationToken)).ToDictionary(row => row.TableName, row => row.SkippedKeyMin, StringComparer.Ordinal);
            return WriterGaps.Plan(new WriterGapInputs(tracking, statuses, rows, repairs, switchedOn, lookbackDays, databaseUtcNow, skippedKeys, unsettled), observations, clock, clock.GetTimestamp());
        }

        /// <summary>
        /// Keeps <paramref name="plan"/>'s observations once it's registered, logs the bounds it changed, the writer gaps it
        /// found covered, what became of the switched-off tables' and the writer statuses it removed, and logs each
        /// standing warning not logged within the hour. A warning whose condition cleared is logged at once if it comes
        /// back. A service no longer held is logged once.
        /// </summary>
        /// <returns>The warnings logged now.</returns>
        public IReadOnlyList<WriterGapNotice> Commit(WriterGapPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            observations = plan.Observations;
            foreach (var change in plan.BoundsChanges)
            {
                var number = change.RunNumber.ToString(CultureInfo.InvariantCulture);
                logger.Info(change.StampMax is DateTime end
                    ? $"Writer-gap repair run {number} of {change.TableName} has ended: it reads stamps from {Time(change.StampMin)} to {Time(end)}{Keys(change.KeyMin, change.KeyMax)}."
                    : $"Writer-gap repair run {number} of {change.TableName} now reads stamps from {Time(change.StampMin)}{Keys(change.KeyMin, null)}, and is still open.");
            }
            foreach (var (row, repair) in plan.Covered)
            {
                logger.Info($"Deleted writer gap {row.Id.ToString(CultureInfo.InvariantCulture)} of {row.TableName} ({row.ServiceId}, unannounced at {Time(row.UnannouncedUtc)}) without a repair: run {repair.RunNumber.ToString(CultureInfo.InvariantCulture)} reads its stamps already.");
            }
            foreach (var skipped in plan.Skipped)
            {
                logger.Info(skipped);
            }
            foreach (var removed in plan.RemovedStatuses)
            {
                logger.Info($"Removed {removed.ServiceId}'s writer status on {removed.MachineName}: its last heartbeat, {Time(removed.HeartbeatUtc)}, is more than {WriterGaps.StatusRetention.TotalDays.ToString(CultureInfo.InvariantCulture)} days old, and a later copy announced the service's writes.");
            }
            var now = clock.GetTimestamp();
            var logged = new List<WriterGapNotice>();
            foreach (var notice in plan.Notices)
            {
                if (noticed.TryGetValue(notice.Key, out var last) == false || clock.GetElapsedTime(last, now) >= NoticeInterval)
                {
                    logger.Warn(notice.Message);
                    noticed[notice.Key] = now;
                    logged.Add(notice);
                }
            }
            foreach (var key in noticed.Keys.Where(key => plan.Notices.All(notice => string.Equals(notice.Key, key, StringComparison.Ordinal) == false)).ToList())
            {
                noticed.Remove(key);
            }
            foreach (var serviceId in held.Keys.Where(serviceId => plan.HeldServices.ContainsKey(serviceId) == false).Order(StringComparer.Ordinal))
            {
                var tables = ConcurrentWriters.List(ConcurrentWriters.Tables(serviceId));
                logger.Info(plan.LiveCopies.GetValueOrDefault(serviceId) is { Count: 1 } live
                    ? $"{serviceId} runs on one copy again ({live[0]}): publishing {tables} resumes."
                    : $"{serviceId} no longer runs on more than one copy: publishing {tables} resumes.");
            }
            held = plan.HeldServices;
            return logged;
        }

        static string Time(DateTime time) => MarkerContent.FormatTime(time);

        static string Keys(DateTime? keyMin, DateTime? keyMax) => keyMin is DateTime low
            ? keyMax is DateTime high ? $", keys from {Time(low)} to {Time(high)}" : $", keys from {Time(low)}"
            : string.Empty;
    }
}
