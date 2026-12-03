using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// What a cycle's start reads for the writer gaps.
    /// </summary>
    /// <param name="Tracking">Every tracking row.</param>
    /// <param name="Statuses">Every writer status.</param>
    /// <param name="Rows">Every writer gap the adapter recorded.</param>
    /// <param name="Repairs">The current generation's writer-gap repairs, whatever their state.</param>
    /// <param name="SwitchedOn">The switched-on tables.</param>
    /// <param name="LookbackDays">How many days before a gap's stamps its repair's keys reach.</param>
    /// <param name="DatabaseUtcNow">The database's clock, which stamps the heartbeats.</param>
    /// <param name="SkippedKeys">Each table's skipped key as <c>gcap</c> holds it; a table it leaves out has none.</param>
    /// <param name="Unsettled">The services whose tracking stamp moved while the statuses were read
    /// (<see cref="WriterGaps.Unsettled"/>); none by default.</param>
    public sealed record WriterGapInputs(IReadOnlyList<TrackingRow> Tracking, IReadOnlyList<WriterStatusRow> Statuses, IReadOnlyList<WriterGapRow> Rows, IReadOnlyList<ExportRunRow> Repairs, IReadOnlyCollection<string> SwitchedOn, int LookbackDays, DateTime DatabaseUtcNow, IReadOnlyDictionary<string, DateTime?> SkippedKeys, IReadOnlyCollection<string>? Unsettled = null);

    /// <summary>
    /// A service's tracking stamp as a cycle saw it, for the next cycle to compare.
    /// </summary>
    /// <param name="StampUtc">The stamp.</param>
    /// <param name="SeenSince">When this stamp was first seen, on the monotonic clock.</param>
    /// <param name="Unannounced">Whether it was unannounced, and outside every ended repair's stamps or of a service that
    /// writes a switched-off table.</param>
    public sealed record TrackingObservation(DateTime StampUtc, long SeenSince, bool Unannounced);

    /// <summary>
    /// A warning that stands while its condition does: logged when it first appears, then once an hour, under its key.
    /// </summary>
    public sealed record WriterGapNotice(string Key, string Message);

    /// <summary>
    /// What a cycle's start makes of the writer gaps.
    /// </summary>
    /// <param name="Requests">The repairs to register: open ones, which hold retirement until their gap ends, and ended
    /// ones, whose gap had both its ends at once.</param>
    /// <param name="ConsumedRowIds">The writer gaps deleted in the registration's transaction: those that open, end or
    /// lower a repair, and those a repair reads already.</param>
    /// <param name="BoundsChanges">The open repairs' new bounds: a lower start, or an end.</param>
    /// <param name="Covered">The writer gaps deleted without a change, each with the repair that reads its stamps, for the
    /// log.</param>
    /// <param name="Notices">The warnings that stand.</param>
    /// <param name="Observations">Each service's tracking stamp as this cycle saw it, for the next.</param>
    /// <param name="SkippedKeys">The switched-off tables' skipped keys, lowered in the registration's transaction, in
    /// catalog order: where the repairs they don't get would have read from.</param>
    /// <param name="Skipped">What became of the switched-off tables' writer gaps, for the log.</param>
    /// <remarks>Also the writer statuses it removes, and the services it holds for running on two copies at
    /// once.</remarks>
    public sealed record WriterGapPlan(
        IReadOnlyList<RunRequest> Requests,
        IReadOnlyList<long> ConsumedRowIds,
        IReadOnlyList<RepairBoundsChange> BoundsChanges,
        IReadOnlyList<(WriterGapRow Row, ExportRunRow Repair)> Covered,
        IReadOnlyList<WriterGapNotice> Notices,
        IReadOnlyDictionary<string, TrackingObservation> Observations,
        IReadOnlyList<TableEffect> SkippedKeys,
        IReadOnlyList<string> Skipped)
    {
        /// <summary>
        /// The services that run on two or more live copies, with their machines (<see cref="ConcurrentWriters"/>): the
        /// cycle holds the tables they write. None by default.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> HeldServices { get; init; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        /// <summary>
        /// Each streamed service's live copies' machines, for the log when a hold ends. None by default.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<string>> LiveCopies { get; init; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        /// <summary>
        /// The database's clock as the plan read it, which stamps the heartbeats and clean stops; for the re-read
        /// before the commit. <see cref="DateTime.MinValue"/> by default.
        /// </summary>
        public DateTime DatabaseUtcNow { get; init; }

        /// <summary>
        /// The writer statuses silent for longer than <see cref="WriterGaps.StatusRetention"/>, deleted in the
        /// registration's transaction while their heartbeat is the one read; never one of a service's last announcers.
        /// None by default.
        /// </summary>
        public IReadOnlyList<WriterStatusKey> RemovedStatuses { get; init; } = [];
    }

    /// <summary>
    /// Writes the adapter didn't announce, into repairs. A manifest service's last write was announced when its tracking
    /// row's stamp equals the last tracking stamp of one of its writer statuses; a copy of the adapter with the batch
    /// manifest's switch off, or an older version, writes unannounced, and its rows have no manifest entries.
    /// <para>A gap opens when the service's write is unannounced at two cycles running, which a copy's own start can't
    /// cause, or when a copy that started with the switch on recorded a writer gap. Each switched-on table the service
    /// writes then gets a repair whose stamps start at the last announced stamp, less a margin for the hosts' clocks, and
    /// whose keys start the lookback before that; with nothing announced, the stamps start the lookback before the
    /// unannounced stamp. The repair stays open, holding retirement, until a writer gap gives the last unannounced stamp,
    /// the service's write is announced again, or its tracking stamp stays unchanged for an hour; its stamps then end
    /// at that stamp plus the margin, and its keys a day later (<see cref="FutureKeyMargin"/>). A cycle judges a
    /// service's write only if its tracking stamp held while the statuses were read; otherwise the last cycle's
    /// judgement stands.</para>
    /// <para>A writer gap whose stamps an ended repair reads already is just deleted, and an unannounced write such a
    /// repair reads opens no gap. A switched-off table gets no repair: its writer gaps are deleted, and a partitioned
    /// table's skipped key is lowered to where the repair's keys would have started, for its export once it's switched
    /// back on; a write found unannounced lowers it the same way, only when that's below the key, so a gap that stands
    /// writes once. The maintenance service writes no published table, so its unannounced write gets a warning and no
    /// repair; so does an enabled copy whose heartbeat stopped without a clean stop.</para>
    /// <para>A writer status silent for longer than <see cref="StatusRetention"/>, a dead machine's or a container's
    /// whose name changed, is removed, whatever its state, unless it's one of its service's last announcers: the row
    /// with the highest last tracking stamp (then the latest heartbeat, then the first machine name in ordinal order),
    /// and every row whose last tracking stamp equals the service's tracking stamp, which the adapter's start, the
    /// seam's precondition and this rule compare by value, since a host's clock sets it. A service with two live
    /// copies at once (<see cref="ConcurrentWriters"/>) is held, with a standing warning that names its machines.</para>
    /// </summary>
    public static class WriterGaps
    {
        /// <summary>
        /// The margin on each end of a gap's stamps: they come from the adapter hosts' clocks, which may differ, and a
        /// reference table's soft deletes are stamped by the database's.
        /// </summary>
        public static readonly TimeSpan StampMargin = TimeSpan.FromMinutes(15);

        /// <summary>
        /// How long a service's tracking stamp stays unchanged before its open gap ends at it.
        /// </summary>
        public static readonly TimeSpan QuietEnd = TimeSpan.FromMinutes(60);

        /// <summary>
        /// How old an enabled copy's heartbeat may be, by the database's clock, before it's warned of.
        /// </summary>
        public static readonly TimeSpan StaleHeartbeat = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How far past an ended gap's end its repair reads keys: a device whose clock runs ahead keys a row later than
        /// the stamp the copy wrote it with.
        /// </summary>
        public static readonly TimeSpan FutureKeyMargin = TimeSpan.FromDays(1);

        /// <summary>
        /// How long a writer status may go without a heartbeat, by the database's clock, before it's removed.
        /// </summary>
        public static readonly TimeSpan StatusRetention = TimeSpan.FromDays(7);

        /// <summary>
        /// What <paramref name="inputs"/> call for, given what the last cycle saw.
        /// </summary>
        /// <param name="inputs">What this cycle read.</param>
        /// <param name="previous">Each service's tracking stamp as the last cycle saw it; none at the publisher's
        /// start.</param>
        /// <param name="clock">The monotonic clock.</param>
        /// <param name="now">Its timestamp now.</param>
        public static WriterGapPlan Plan(WriterGapInputs inputs, IReadOnlyDictionary<string, TrackingObservation> previous, TimeProvider clock, long now)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            ArgumentNullException.ThrowIfNull(previous);
            ArgumentNullException.ThrowIfNull(clock);
            var planner = new Planner(inputs, clock, now);
            foreach (var serviceId in SeamPrecondition.ServiceIds)
            {
                planner.PlanService(serviceId, previous.GetValueOrDefault(serviceId));
            }
            var removed = Removed(inputs);
            planner.WarnOfStaleStatuses(removed);
            var held = ConcurrentWriters.Find(inputs.Statuses, inputs.DatabaseUtcNow);
            planner.WarnOfConcurrentWriters(held);
            return planner.Result() with { HeldServices = held, LiveCopies = ConcurrentWriters.Live(inputs.Statuses, inputs.DatabaseUtcNow), RemovedStatuses = removed, DatabaseUtcNow = inputs.DatabaseUtcNow };
        }

        // Each writer status silent for longer than the retention, by service and machine, but each service's last
        // announcers: the highest last tracking stamp, then the latest heartbeat, then the first machine name; and every
        // row whose last tracking stamp equals its service's tracking stamp, which a host's clock sets, so the row that
        // announced the last write may not be the highest.
        static IReadOnlyList<WriterStatusKey> Removed(WriterGapInputs inputs)
        {
            var limit = inputs.DatabaseUtcNow - StatusRetention;
            var announcers = inputs.Statuses
                .GroupBy(status => status.ServiceId, StringComparer.Ordinal)
                .Select(service => service.OrderByDescending(status => status.LastTrackingUtc).ThenByDescending(status => status.HeartbeatUtc).ThenBy(status => status.MachineName, StringComparer.Ordinal).First())
                .ToHashSet();
            // Each service's latest tracking stamp, should a hand edit have left more than one row.
            var tracking = inputs.Tracking
                .GroupBy(row => row.ServiceId, StringComparer.Ordinal)
                .ToDictionary(service => service.Key, service => service.Max(row => row.RecordLastChangedUtc), StringComparer.Ordinal);
            return inputs.Statuses
                .Where(status => status.HeartbeatUtc < limit && announcers.Contains(status) == false)
                .Where(status => tracking.TryGetValue(status.ServiceId, out var stamp) == false || status.LastTrackingUtc != stamp)
                .OrderBy(status => status.ServiceId, StringComparer.Ordinal).ThenBy(status => status.MachineName, StringComparer.Ordinal)
                .Select(status => new WriterStatusKey(status.ServiceId, status.MachineName, status.HeartbeatUtc))
                .ToList();
        }

        /// <summary>
        /// The services whose latest tracking stamp differs between <paramref name="before"/> and <paramref name="after"/>,
        /// two reads of the tracking rows on either side of a read of the writer statuses. A tracking write and its
        /// announcement commit together, so where the stamp held, the statuses read between can be judged against it;
        /// where it moved, they may announce a later write than the one read, and can't be.
        /// </summary>
        public static IReadOnlyCollection<string> Unsettled(IReadOnlyList<TrackingRow> before, IReadOnlyList<TrackingRow> after)
        {
            ArgumentNullException.ThrowIfNull(before);
            ArgumentNullException.ThrowIfNull(after);
            static Dictionary<string, DateTime> Latest(IReadOnlyList<TrackingRow> rows) => rows.GroupBy(row => row.ServiceId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Max(row => row.RecordLastChangedUtc), StringComparer.Ordinal);
            var first = Latest(before);
            var second = Latest(after);
            return first.Keys.Union(second.Keys, StringComparer.Ordinal)
                .Where(serviceId => first.TryGetValue(serviceId, out var stamp) == false || second.TryGetValue(serviceId, out var later) == false || stamp != later)
                .Order(StringComparer.Ordinal)
                .ToList();
        }

        static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);

        static string Time(DateTime time) => MarkerContent.FormatTime(time);

        static DateTime Later(DateTime left, DateTime right) => left >= right ? left : right;

        static DateTime Earlier(DateTime left, DateTime right) => left <= right ? left : right;

        static string On(string? machine) => string.IsNullOrEmpty(machine) ? string.Empty : $" on {machine}";

        static string OpenKey(string tableName) => $"open:{tableName}";

        // One table's writer-gap repairs: the open one, those that read their stamps already, and this cycle's ends.
        sealed class TableGaps
        {
            readonly List<ExportRunRow> closed;
            readonly List<(DateTime From, DateTime To)> endedNow = [];

            public TableGaps(string name, bool partitioned, IReadOnlyList<ExportRunRow> repairs)
            {
                Name = name;
                Partitioned = partitioned;
                Open = repairs.Where(run => run.State == RunState.Registered && run.StampMax == null).MinBy(run => run.RunNumber);
                closed = repairs.Where(run => run.State != RunState.Abandoned && run.StampMin != null && run.StampMax != null).ToList();
            }

            public string Name { get; }

            public bool Partitioned { get; }

            // The open repair, as this cycle leaves it, until this cycle ends it.
            public ExportRunRow? Open { get; set; }

            // A repair, ended or done, whose stamps take in these.
            public ExportRunRow? Covering(DateTime from, DateTime to) => closed.FirstOrDefault(run => run.StampMin <= from && to <= run.StampMax);

            public bool Covers(DateTime from, DateTime to) => Covering(from, to) != null || endedNow.Any(range => range.From <= from && to <= range.To);

            public void EndNow(DateTime from, DateTime to) => endedNow.Add((from, to));
        }

        sealed class Planner
        {
            readonly WriterGapInputs inputs;
            readonly TimeProvider clock;
            readonly long now;
            readonly TimeSpan lookback;
            readonly HashSet<string> on;
            readonly List<RunRequest> requests = [];
            readonly List<long> consumed = [];
            readonly List<RepairBoundsChange> changes = [];
            readonly List<(WriterGapRow Row, ExportRunRow Repair)> covered = [];
            readonly List<WriterGapNotice> notices = [];
            readonly Dictionary<string, TrackingObservation> observations = new(StringComparer.Ordinal);
            readonly Dictionary<string, DateTime> skippedKeys = new(StringComparer.Ordinal);
            readonly List<string> skipped = [];

            public Planner(WriterGapInputs inputs, TimeProvider clock, long now)
            {
                this.inputs = inputs;
                this.clock = clock;
                this.now = now;
                lookback = TimeSpan.FromDays(inputs.LookbackDays);
                on = inputs.SwitchedOn.ToHashSet(StringComparer.Ordinal);
            }

            public WriterGapPlan Result() => new(requests, consumed, changes, covered, notices, observations,
                GcapStreamCatalog.Streams.Select(stream => stream.TableName).Distinct(StringComparer.Ordinal).Where(skippedKeys.ContainsKey).Select(table => new TableEffect(table, skippedKeys[table])).ToList(),
                skipped);

            // A gap's stamps: from the announced stamp, or the lookback before the unannounced one, less the margin, to the
            // unannounced stamp plus the margin.
            (DateTime From, DateTime To) Stamps(DateTime? announced, DateTime unannounced)
            {
                var from = (announced ?? unannounced - lookback) - StampMargin;
                return (from, Later(unannounced + StampMargin, from));
            }

            public void PlanService(string serviceId, TrackingObservation? previous)
            {
                // Its latest tracking row, should a hand edit have left more than one.
                var tracking = inputs.Tracking.Where(row => Same(row.ServiceId, serviceId)).MaxBy(row => row.RecordLastChangedUtc);
                var statuses = inputs.Statuses.Where(status => Same(status.ServiceId, serviceId)).ToList();
                var announced = statuses.Max(status => status.LastTrackingUtc);
                var tables = GcapStreamCatalog.Streams
                    .Where(stream => Same(stream.ServiceId, serviceId) && on.Contains(stream.TableName))
                    .Select(stream => new TableGaps(
                        stream.TableName,
                        TableDeclarations.All.Single(table => Same(table.TableName, stream.TableName)).PartitionKey != null,
                        inputs.Repairs.Where(run => Same(run.TableName, stream.TableName)).ToList()))
                    .ToList();
                var off = GcapStreamCatalog.Streams
                    .Where(stream => Same(stream.ServiceId, serviceId) && on.Contains(stream.TableName) == false)
                    .Select(stream => (Name: stream.TableName, Partitioned: TableDeclarations.All.Single(table => Same(table.TableName, stream.TableName)).PartitionKey != null))
                    .ToList();
                foreach (var table in tables)
                {
                    EndWithRows(serviceId, table);
                }
                foreach (var (name, partitioned) in off)
                {
                    SkipRows(serviceId, name, partitioned);
                }
                if (tracking != null && inputs.Unsettled?.Contains(serviceId, StringComparer.Ordinal) == true)
                {
                    // Its stamp moved while the statuses were read: no judgement this cycle, and the last one stands.
                    if (previous != null)
                    {
                        observations[serviceId] = previous;
                    }
                }
                else if (tracking != null)
                {
                    Observe(serviceId, tracking, statuses.Any(status => status.LastTrackingUtc == tracking.RecordLastChangedUtc), announced, tables, off, previous);
                }
                foreach (var table in tables)
                {
                    Remind(serviceId, table);
                }
            }

            // The writer gaps the adapter recorded for the table: each that an ended repair reads already is deleted; the
            // rest end the open repair, or make an ended one.
            void EndWithRows(string serviceId, TableGaps table)
            {
                var pending = new List<WriterGapRow>();
                foreach (var row in inputs.Rows.Where(row => Same(row.ServiceId, serviceId) && Same(row.TableName, table.Name)).OrderBy(row => row.Id))
                {
                    var (from, to) = Stamps(row.AnnouncedUtc, row.UnannouncedUtc);
                    if (table.Covering(from, to) is ExportRunRow repair)
                    {
                        consumed.Add(row.Id);
                        covered.Add((row, repair));
                    }
                    else
                    {
                        pending.Add(row);
                    }
                }
                if (pending.Count == 0)
                {
                    return;
                }
                consumed.AddRange(pending.Select(row => row.Id));
                var start = pending.Min(row => Stamps(row.AnnouncedUtc, row.UnannouncedUtc).From);
                var last = pending.Max(row => row.UnannouncedUtc);
                var end = Later(last + StampMargin, start);
                var announced = pending.Min(row => row.AnnouncedUtc);
                var machine = pending[^1].MachineName;
                // They end the open repair, unless they lie wholly before its start: a gap of their own, which only a
                // restore or a new generation could leave behind.
                if (table.Open is ExportRunRow open && end >= OpenStart(open))
                {
                    var detail = Detail(open);
                    start = Earlier(start, OpenStart(open));
                    Change(table, open, start, end, detail with
                    {
                        AnnouncedUtc = new[] { detail.AnnouncedUtc, announced }.Min(),
                        UnannouncedUtc = Later(detail.UnannouncedUtc, last),
                        EndedBy = WriterGapDetail.EndedByRow,
                    });
                }
                else
                {
                    Register(table, start, end, new WriterGapDetail(serviceId, machine, WriterGapDetail.FromRow, announced, last, WriterGapDetail.EndedByRow, inputs.LookbackDays));
                }
                // Once: the rows are gone after this cycle.
                notices.Add(new WriterGapNotice($"row:{pending[0].Id.ToString(CultureInfo.InvariantCulture)}", $"{serviceId} wrote {table.Name} unannounced{On(machine)}, up to {Time(last)}, as a copy of the adapter that started with the batch manifest's switch on found: a copy ran with the switch off, or was an older version, so those rows have no manifest entries. A repair reads {table.Name} again from {Time(start)} to {Time(end)}."));
            }

            // A switched-off table's writer gaps: each deleted, and where its repair's keys would have started kept as a
            // partitioned table's skipped key.
            void SkipRows(string serviceId, string tableName, bool partitioned)
            {
                foreach (var row in inputs.Rows.Where(row => Same(row.ServiceId, serviceId) && Same(row.TableName, tableName)).OrderBy(row => row.Id))
                {
                    consumed.Add(row.Id);
                    var deleted = $"Deleted writer gap {row.Id.ToString(CultureInfo.InvariantCulture)} of {tableName} ({serviceId}, unannounced at {Time(row.UnannouncedUtc)}) without a repair: {tableName} is switched off";
                    if (partitioned)
                    {
                        var key = Stamps(row.AnnouncedUtc, row.UnannouncedUtc).From - lookback;
                        Lower(tableName, key);
                        skipped.Add($"{deleted}, so its export starts at or before {Time(key)} once it's switched back on.");
                    }
                    else
                    {
                        skipped.Add($"{deleted}, and is snapshotted whole once it's switched back on.");
                    }
                }
            }

            void Lower(string tableName, DateTime key)
            {
                if (skippedKeys.TryGetValue(tableName, out var kept) == false || key < kept)
                {
                    skippedKeys[tableName] = key;
                }
            }

            // The service's tracking stamp: unannounced at two cycles running opens a gap, or lowers the open one's start;
            // announced again, or unchanged for an hour, ends the open one. A switched-off table gets no repair: a
            // partitioned one's skipped key is lowered to where the repair's keys would have started, once.
            void Observe(string serviceId, TrackingRow tracking, bool isAnnounced, DateTime? announced, IReadOnlyList<TableGaps> tables, IReadOnlyList<(string Name, bool Partitioned)> off, TrackingObservation? previous)
            {
                var stamp = tracking.RecordLastChangedUtc;
                var (from, to) = Stamps(announced, stamp);
                var maintenance = Same(serviceId, SeamPrecondition.MaintenanceServiceId);
                var unannounced = isAnnounced == false && (maintenance || off.Count > 0 || tables.Any(table => table.Covers(from, to) == false));
                var since = previous != null && previous.StampUtc == stamp ? previous.SeenSince : now;
                observations[serviceId] = new TrackingObservation(stamp, since, unannounced);
                var found = unannounced && previous?.Unannounced == true;
                if (maintenance)
                {
                    if (found)
                    {
                        notices.Add(new WriterGapNotice("maintenance", $"{serviceId} wrote unannounced{On(tracking.MachineName)}: its tracking row's stamp, {Time(stamp)}, matched none of its copies' announced stamps at two cycles running. A copy of the adapter runs it with the batch manifest's switch off, or is an older version, so that copy runs no safety-net purge of the batch manifest and no maintenance handshake with the publisher. Turn the switch on in every copy of the adapter and restart it."));
                    }
                    return;
                }
                var quiet = clock.GetElapsedTime(since, now) >= QuietEnd;
                var ending = isAnnounced ? WriterGapDetail.EndedByAnnouncement : quiet ? WriterGapDetail.EndedByQuiet : null;
                foreach (var table in tables)
                {
                    if (table.Open is ExportRunRow open)
                    {
                        var lower = found && from < OpenStart(open);
                        if (lower || ending != null)
                        {
                            var start = lower ? from : OpenStart(open);
                            var detail = Detail(open);
                            Change(table, open, start, ending == null ? null : Later(stamp + StampMargin, start), detail with
                            {
                                AnnouncedUtc = lower ? announced : detail.AnnouncedUtc,
                                UnannouncedUtc = isAnnounced ? detail.UnannouncedUtc : Later(detail.UnannouncedUtc, stamp),
                                EndedBy = ending,
                            });
                        }
                    }
                    else if (found && table.Covers(from, to) == false)
                    {
                        var end = quiet ? Later(stamp + StampMargin, from) : (DateTime?)null;
                        Register(table, from, end, new WriterGapDetail(serviceId, tracking.MachineName ?? string.Empty, WriterGapDetail.Observed, announced, stamp, quiet ? WriterGapDetail.EndedByQuiet : null, inputs.LookbackDays));
                        if (end == null)
                        {
                            notices.Add(new WriterGapNotice(OpenKey(table.Name), $"{serviceId} wrote {table.Name} unannounced{On(tracking.MachineName)}: its tracking row's stamp, {Time(stamp)}, matched none of its copies' announced stamps at two cycles running. A copy of the adapter runs with the batch manifest's switch off, or is an older version, so those rows have no manifest entries. A repair of {table.Name} is registered, open, to read again what was written from {Time(from)}{Holding(table.Name, table.Partitioned ? from - lookback : null)}; it ends when a copy restarts with the switch on, when the service's writes are announced again, or when its tracking row hasn't changed for 60 minutes. Turn the switch on in every copy of the adapter and restart it."));
                        }
                    }
                }
                if (found)
                {
                    foreach (var (name, _) in off.Where(table => table.Partitioned))
                    {
                        var key = from - lookback;
                        if (inputs.SkippedKeys.GetValueOrDefault(name) is DateTime kept && kept <= key)
                        {
                            continue;
                        }
                        Lower(name, key);
                        skipped.Add($"{serviceId} wrote {name} unannounced{On(tracking.MachineName)}: its tracking row's stamp, {Time(stamp)}, matched none of its copies' announced stamps at two cycles running. {name} is switched off, so it gets no repair, and its export starts at or before {Time(key)} once it's switched back on.");
                    }
                }
            }

            // A reminder, every hour, of each repair still open.
            void Remind(string serviceId, TableGaps table)
            {
                if (table.Open is ExportRunRow open)
                {
                    notices.Add(new WriterGapNotice(OpenKey(table.Name), $"Writer-gap repair run {open.RunNumber.ToString(CultureInfo.InvariantCulture)} of {table.Name} is still open: {serviceId} writes unannounced, so it reads again what was written from {Time(OpenStart(open))}{Holding(table.Name, open.KeyMin)}. It ends when a copy of the adapter restarts with the batch manifest's switch on, when the service's writes are announced again, or when its tracking row hasn't changed for 60 minutes. Turn the switch on in every copy of the adapter and restart it."));
                }
            }

            static string Holding(string tableName, DateTime? keyMin) => keyMin is DateTime key ? $", and holds {tableName}'s partitions from {Time(key)} against retirement" : string.Empty;

            static DateTime OpenStart(ExportRunRow open) => open.StampMin ?? throw new InvalidDataException($"Writer-gap repair run {open.RunNumber.ToString(CultureInfo.InvariantCulture)} of {open.TableName} has no lowest stamp.");

            static WriterGapDetail Detail(ExportRunRow open) => WriterGapDetail.Parse(open.GapDetail ?? throw new InvalidDataException($"Writer-gap repair run {open.RunNumber.ToString(CultureInfo.InvariantCulture)} of {open.TableName} has no gap detail."));

            // New bounds for the open repair: the keys follow the stamps, never rise, and end a day past them.
            void Change(TableGaps table, ExportRunRow open, DateTime start, DateTime? end, WriterGapDetail detail)
            {
                DateTime? keyMin = table.Partitioned ? (open.KeyMin is DateTime key ? Earlier(start - lookback, key) : start - lookback) : null;
                DateTime? keyMax = keyMin is DateTime low && end is DateTime high ? Later(high + FutureKeyMargin, low) : null;
                changes.Add(new RepairBoundsChange(open.TableName, open.RunNumber, start, keyMin, end, keyMax, detail.ToJson()));
                if (end is DateTime ended)
                {
                    table.EndNow(start, ended);
                    table.Open = null;
                }
                else
                {
                    table.Open = open with { StampMin = start, KeyMin = keyMin };
                }
            }

            void Register(TableGaps table, DateTime start, DateTime? end, WriterGapDetail detail)
            {
                DateTime? keyMin = table.Partitioned ? start - lookback : null;
                DateTime? keyMax = table.Partitioned ? end + FutureKeyMargin : null;
                requests.Add(new RunRequest(table.Name, RunKind.Repair, RunReasons.WriterGap, KeyMin: keyMin, KeyMax: keyMax, StampMin: start, StampMax: end, GapDetail: detail.ToJson()));
                if (end is DateTime ended)
                {
                    table.EndNow(start, ended);
                }
            }

            // Each enabled copy whose heartbeat is old by the database's clock, that didn't stop cleanly, and that
            // isn't removed.
            public void WarnOfStaleStatuses(IReadOnlyList<WriterStatusKey> removed)
            {
                var limit = inputs.DatabaseUtcNow - StaleHeartbeat;
                foreach (var status in inputs.Statuses.Where(status => status.Enabled && status.StoppedUtc == null && status.HeartbeatUtc < limit)
                    .Where(status => removed.Any(key => Same(key.ServiceId, status.ServiceId) && Same(key.MachineName, status.MachineName)) == false)
                    .OrderBy(status => status.ServiceId, StringComparer.Ordinal).ThenBy(status => status.MachineName, StringComparer.Ordinal))
                {
                    notices.Add(new WriterGapNotice($"stale:{status.ServiceId}:{status.MachineName}", $"{status.ServiceId}'s copy on {status.MachineName} last refreshed its writer status at {Time(status.HeartbeatUtc)}, more than {StaleHeartbeat.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes before the database's clock ({Time(inputs.DatabaseUtcNow)}), and recorded no clean stop: it may have crashed, hung or lost its connection to the database. This warning repeats every hour until a copy on that machine starts again or stops cleanly."));
                }
            }

            // Each service held for running on two or more live copies, while it stands.
            public void WarnOfConcurrentWriters(IReadOnlyDictionary<string, IReadOnlyList<string>> held)
            {
                foreach (var (serviceId, machines) in held.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    notices.Add(new WriterGapNotice($"concurrent:{serviceId}", $"{serviceId} runs on more than one copy of the adapter: on {ConcurrentWriters.List(machines)}, each enabled and refreshing its writer status within the last {StaleHeartbeat.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes. Their batches can commit out of order, so the publisher holds {ConcurrentWriters.List(ConcurrentWriters.Tables(serviceId))} until only one copy runs, then resumes by itself; nothing is lost meanwhile. Stop the copy that shouldn't run (a rolling deploy ends this when the old copy stops)."));
                }
            }
        }
    }
}
