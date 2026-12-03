using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// What a first start exports: the switched-on tables, and how much of the partitioned tables' history.
    /// </summary>
    /// <param name="EnabledTables">The switched-on tables.</param>
    /// <param name="From">The partitioned tables' history: all of it, from a date, or none.</param>
    public sealed record FirstStartSettings(IReadOnlyList<string> EnabledTables, ExportStart From);

    /// <summary>
    /// A first start's runs, the purge summaries their scope covers, and each table's switch.
    /// </summary>
    /// <param name="Runs">The runs, in catalog order.</param>
    /// <param name="Covers">The covered summaries, a cover per streamed table with a run.</param>
    /// <param name="Switches">Each table's switch, for the start's record to give its published-table row.</param>
    public sealed record FirstStartPlan(IReadOnlyList<NewExportRun> Runs, IReadOnlyList<PurgeCover> Covers, IReadOnlyDictionary<string, bool> Switches)
    {
        /// <summary>
        /// The switched-off tables' skipped keys, in catalog order, each lowered in the start's record to where the
        /// unfinished runs it folds hadn't read. None by default.
        /// </summary>
        public IReadOnlyList<TableEffect> SkippedKeys { get; init; } = [];

        /// <summary>
        /// Every unfinished run, which the start abandons. None by default.
        /// </summary>
        public IReadOnlyList<ExportRunRow> Abandoned { get; init; } = [];

        /// <summary>
        /// The abandoned runs whose unread keys the start folds into their table's export, or its skipped key. None by
        /// default.
        /// </summary>
        public IReadOnlyList<ExportRunRow> Folded { get; init; } = [];

        /// <summary>
        /// The folded runs for which a table's export reads from further back than its scope alone would. None by
        /// default.
        /// </summary>
        public IReadOnlyList<ExportRunRow> Reread { get; init; } = [];

        /// <summary>
        /// The plan for the log: how many snapshots and exports, and from how far back they read again what unfinished
        /// runs hadn't.
        /// </summary>
        public string Describe()
        {
            var snapshots = Runs.Count(run => run.Request.Kind == RunKind.Snapshot);
            var exports = Runs.Count(run => run.Request.Kind == RunKind.Export);
            var reread = Reread.Count == 0
                ? string.Empty
                : string.Create(CultureInfo.InvariantCulture, $", and reading again from {MarkerContent.FormatTime(Reread.Min(run => RunHolds.KeyNotRead(run)))} what {Reread.Count} unfinished run{(Reread.Count == 1 ? string.Empty : "s")} hadn't read");
            return string.Create(CultureInfo.InvariantCulture, $"its first start registering {snapshots} snapshots and {exports} exports{reread}");
        }
    }

    /// <summary>
    /// Plans a generation's first start: a snapshot of each switched-on unpartitioned table, which is always exported
    /// whole, and, unless the scope is none, an export of each switched-on partitioned one from its first period. Each run
    /// takes the number the generation's reservation left in the marker for its table, and a registration's tag: a
    /// streamed table's P with no unfinished run counted, since the start abandons them all and the reservation left the
    /// marker no tag; a class S table's run number. A streamed table's run covers its stream's purge summaries within its
    /// scope, which the start drops: the run's rows hold what those batches had.
    /// <para>A table switched back on at the start has its skipped key in its run's scope, as a switch's run does
    /// (<see cref="TableSwitches"/>), so the rows its stream skipped while it was off reach the lake under any scope; and
    /// the start's record switches each table's row, so the start-up's switches find nothing to switch, and the table
    /// gets no second run.</para>
    /// <para>The start abandons every unfinished run. A purge-summary or writer-gap repair, or a switch's export,
    /// carries rows a stream consumed or wrote unread, whose source is gone once it's registered, so the keys such a
    /// run of a partitioned table hadn't read are folded in as a table switch-off folds them: into the table's export,
    /// like a skipped key, or, for a table switched off, into its skipped key. A first start's, an interval's or a
    /// re-export's run follows the new generation's scope.</para>
    /// </summary>
    public sealed class FirstStartPlanner
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly IManifestStore manifest;
        readonly ISourceStateReader source;
        readonly FirstStartSettings settings;
        readonly TimeProvider timeProvider;

        // The reasons of the runs whose unread keys a start folds in.
        static readonly HashSet<string> FoldedReasons = new(StringComparer.Ordinal) { RunReasons.PurgeSummary, RunReasons.WriterGap, RunReasons.SwitchedOn };

        /// <summary>
        /// Initializes a new instance of the <see cref="FirstStartPlanner"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the streams' cursors and the tables' skipped keys.</param>
        /// <param name="manifest">The manifest, for the tags.</param>
        /// <param name="source">The adapter's tables, for the exports' partitions and lowest keys.</param>
        /// <param name="settings">The switched-on tables and the scope.</param>
        /// <param name="timeProvider">The clock, for today, an empty table's first period.</param>
        /// <exception cref="ArgumentException">A switched-on table isn't a published one.</exception>
        public FirstStartPlanner(IPublisherStateStore state, IManifestStore manifest, ISourceStateReader source, FirstStartSettings settings, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(manifest);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(settings.EnabledTables);
            ArgumentNullException.ThrowIfNull(settings.From);
            ArgumentNullException.ThrowIfNull(timeProvider);
            if (settings.EnabledTables.FirstOrDefault(table => TableDeclarations.All.Any(declared => string.Equals(declared.TableName, table, StringComparison.Ordinal)) == false) is string unknown)
            {
                throw new ArgumentException($"{unknown} isn't a published table.", nameof(settings));
            }
            this.state = state;
            this.manifest = manifest;
            this.source = source;
            this.settings = settings;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// The partitioned tables' history a first start exports: all of it, from a date, or none.
        /// </summary>
        public ExportStart From => settings.From;

        /// <summary>
        /// The first start's runs under the generation that <paramref name="reserved"/> holds, and their covers, and
        /// what the unfinished runs it abandons hadn't read.
        /// </summary>
        /// <exception cref="InvalidOperationException">The marker holds no run number for a switched-on table.</exception>
        public async Task<FirstStartPlan> PlanAsync(MarkerContent reserved, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reserved);
            var enabled = settings.EnabledTables.ToHashSet(StringComparer.Ordinal);
            var skipped = (await state.ReadPublishedTablesAsync(cancellationToken)).ToDictionary(row => row.TableName, row => row.SkippedKeyMin, StringComparer.Ordinal);
            var abandoned = await state.ReadUnfinishedRunsAsync(cancellationToken);
            var folded = abandoned.Where(run => FoldedReasons.Contains(run.Reason) && TableDeclarations.All.Any(table => string.Equals(table.TableName, run.TableName, StringComparison.Ordinal) && table.PartitionKey != null)).ToList();
            Dictionary<(string TableName, string ServiceId), long>? cursors = null;
            var runs = new List<NewExportRun>();
            var covers = new List<PurgeCover>();
            var reread = new List<ExportRunRow>();
            foreach (var table in TableDeclarations.All.Where(table => enabled.Contains(table.TableName)))
            {
                var tableFolded = folded.Where(run => string.Equals(run.TableName, table.TableName, StringComparison.Ordinal)).ToList();
                var notRead = RunHolds.KeyNotRead(table, tableFolded);
                var skippedKey = skipped.GetValueOrDefault(table.TableName);
                if (await RequestAsync(table, RunReasons.FirstStart, Earlier(skippedKey, notRead), cancellationToken) is not RunRequest request)
                {
                    continue;
                }
                if (notRead is DateTime key && ReadsFurtherBack(settings.From, skippedKey, key))
                {
                    reread.AddRange(tableFolded);
                }
                var number = reserved.Runs.GetValueOrDefault(table.TableName)?.LastRunNumber
                    ?? throw new InvalidOperationException($"The marker of generation {reserved.Generation.ToString(CultureInfo.InvariantCulture)} holds no run number for {table.TableName}, which the generation's reservation reserves for every table.");
                request.Validate();
                long tag = number;
                if (GcapStreamCatalog.Streams.FirstOrDefault(stream => string.Equals(stream.TableName, table.TableName, StringComparison.Ordinal)) is GcapStream stream)
                {
                    cursors ??= (await state.ReadStreamProgressAsync(cancellationToken)).ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
                    tag = await RunRegistrar.PositionTagAsync(manifest, stream, reserved, cursors.GetValueOrDefault((stream.TableName, stream.ServiceId)), [], cancellationToken);
                    covers.Add(new PurgeCover(stream.TableName, stream.ServiceId, request.CutoffFrom));
                }
                runs.Add(new NewExportRun(request, number, reserved.Generation, tag));
            }
            var skippedKeys = TableDeclarations.All
                .Where(table => enabled.Contains(table.TableName) == false)
                .Select(table => (table.TableName, Key: RunHolds.KeyNotRead(table, folded.Where(run => string.Equals(run.TableName, table.TableName, StringComparison.Ordinal)).ToList())))
                .Where(entry => entry.Key != null)
                .Select(entry => new TableEffect(entry.TableName, entry.Key!.Value))
                .ToList();
            return new FirstStartPlan(runs, covers, TableDeclarations.All.ToDictionary(table => table.TableName, table => enabled.Contains(table.TableName), StringComparer.Ordinal))
            {
                SkippedKeys = skippedKeys,
                Abandoned = abandoned,
                Folded = folded,
                Reread = reread,
            };
        }

        static DateTime? Earlier(DateTime? left, DateTime? right) => left is DateTime first && right is DateTime second ? (first <= second ? first : second) : left ?? right;

        // Whether a folded key makes the export read from further back than the scope and the skipped key alone: never
        // under All; before the earlier of the date and the skipped key under a date; under None, before the skipped
        // key, or at all when there's none.
        static bool ReadsFurtherBack(ExportStart from, DateTime? skippedKeyMin, DateTime key) => from.Kind switch
        {
            ExportStartKind.All => false,
            ExportStartKind.Date => key < Earlier(skippedKeyMin, from.Date!.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))!.Value,
            _ => skippedKeyMin is not DateTime skippedKey || key < skippedKey,
        };

        /// <summary>
        /// A run of <paramref name="table"/> within <c>InitialExportFrom</c>, as the other overload makes one, answering no
        /// re-export request.
        /// </summary>
        internal Task<RunRequest?> RequestAsync(TableDeclaration table, string reason, DateTime? skippedKeyMin, CancellationToken cancellationToken) =>
            RequestAsync(table, reason, settings.From, skippedKeyMin, null, cancellationToken);

        /// <summary>
        /// A run of <paramref name="table"/> within <paramref name="from"/>: an unpartitioned table's snapshot, which reads
        /// it whole; a partitioned table's export from its first period, of everything under <c>All</c>, from the earlier
        /// of the date and <paramref name="skippedKeyMin"/> under a date, and from <paramref name="skippedKeyMin"/> under
        /// <c>None</c>, with none when nothing was skipped.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="reason">Why it's registered.</param>
        /// <param name="from">The scope: all of the table, from a date, or none.</param>
        /// <param name="skippedKeyMin">The lowest key the table's stream consumed unread while it was off; null when
        /// none.</param>
        /// <param name="requestId">The re-export request it answers; null for none.</param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        internal async Task<RunRequest?> RequestAsync(TableDeclaration table, string reason, ExportStart from, DateTime? skippedKeyMin, string? requestId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(from);
            if (table.PartitionKey == null)
            {
                return new RunRequest(table.TableName, RunKind.Snapshot, reason, requestId);
            }
            DateTime? cutoff;
            switch (from.Kind)
            {
                case ExportStartKind.All:
                    cutoff = null;
                    break;
                case ExportStartKind.Date:
                    var date = from.Date!.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                    cutoff = skippedKeyMin is DateTime skipped && skipped < date ? skipped : date;
                    break;
                case ExportStartKind.None:
                    if (skippedKeyMin is not DateTime key)
                    {
                        return null;
                    }
                    cutoff = key;
                    break;
                default:
                    throw new InvalidOperationException($"{from.Kind} isn't a scope.");
            }
            var boundaries = await source.ReadPartitionBoundariesAsync(table.TableName, cancellationToken);
            var lowest = await LowestKeyAsync(table, reason, cancellationToken);
            return new RunRequest(table.TableName, RunKind.Export, reason, requestId, CutoffFrom: cutoff, NextPeriodStart: ExportPeriods.FirstPeriodStart(boundaries, cutoff, lowest, timeProvider.GetUtcNow().UtcDateTime.Date));
        }

        // AuditLogs2's read scans its table, so a failure names its table in the log; the start finishes once a read
        // succeeds.
        async Task<DateTime?> LowestKeyAsync(TableDeclaration table, string reason, CancellationToken cancellationToken)
        {
            try
            {
                return await source.ReadLowestKeyAsync(table, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.Warn($"Reading {table.TableName}'s lowest partition key, for its export ({reason}), failed. The start-up finishes once the read succeeds.");
                throw;
            }
        }
    }
}
