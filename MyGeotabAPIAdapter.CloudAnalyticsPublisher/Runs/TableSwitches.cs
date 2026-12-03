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
    /// Start-up step 12's table switches: each table whose published-table row doesn't hold its switch is switched, every
    /// switch in one registration, which runs between cycles, so no swap lands between a cycle's record and its
    /// announcement. The cycles follow the settings themselves; the rows keep each switch as last applied, so a change is
    /// seen once.
    /// <list type="bullet">
    /// <item>Switched off: its unfinished runs are abandoned, which releases their holds, and the lowest key that a
    /// partitioned table's exports and repairs hadn't read is folded into its skipped key, so the export it gets once
    /// it's switched back on reads those keys; its row is disabled. From then on its stream is consumed unread.</item>
    /// <item>Switched back on: a run under the current generation, so the lake gets what it missed: an unpartitioned
    /// table's snapshot, or a partitioned table's export from the earlier of <c>InitialExportFrom</c> and its skipped key,
    /// none under <c>None</c> when nothing was skipped. Its number is reserved in the marker, then the run is inserted,
    /// the skipped key cleared and the row enabled in one transaction. Its stream carries on from its cursor.</item>
    /// </list>
    /// A crash after the reservation leaves the number unused, and the next start switches the table again under a new
    /// one. Every write is pinned to what was read, so a refusal writes nothing, and the start-up retries.
    /// </summary>
    public sealed class TableSwitches
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly RunRegistrar registrar;
        readonly FirstStartPlanner scope;
        readonly ICycleFaults faults;

        /// <summary>
        /// Initializes a new instance of the <see cref="TableSwitches"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the published-table rows and the unfinished runs.</param>
        /// <param name="registrar">Registers the switches and their runs.</param>
        /// <param name="scope">A switched-on table's run, within <c>InitialExportFrom</c> as a first start's is.</param>
        /// <param name="switches">Each table's switch, as the settings set it.</param>
        /// <param name="faults">The crash tests' seam.</param>
        public TableSwitches(IPublisherStateStore state, RunRegistrar registrar, FirstStartPlanner scope, IReadOnlyDictionary<string, bool> switches, ICycleFaults faults)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(registrar);
            ArgumentNullException.ThrowIfNull(scope);
            ArgumentNullException.ThrowIfNull(switches);
            ArgumentNullException.ThrowIfNull(faults);
            this.state = state;
            this.registrar = registrar;
            this.scope = scope;
            Switches = switches;
            this.faults = faults;
        }

        /// <summary>
        /// Each table's switch, as the settings set it.
        /// </summary>
        public IReadOnlyDictionary<string, bool> Switches { get; }

        /// <summary>
        /// Switches the tables whose rows don't hold their switch.
        /// </summary>
        /// <param name="marker">The marker as last read or written.</param>
        /// <param name="cancellationToken">Cancels the work; what's done stays done, and harmless.</param>
        /// <returns>The marker the registration left; <paramref name="marker"/> itself when it registered no run.</returns>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        /// <exception cref="InvalidOperationException">What was read changed before the registration: nothing is
        /// switched.</exception>
        public async Task<MarkerRead> ApplyAsync(MarkerRead marker, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            var rows = (await state.ReadPublishedTablesAsync(cancellationToken)).ToDictionary(row => row.TableName, StringComparer.Ordinal);
            IReadOnlyList<ExportRunRow>? unfinished = null;
            var requests = new List<RunRequest>();
            var off = new List<TableSwitchOff>();
            var on = new List<TableSwitchOn>();
            foreach (var table in TableDeclarations.All)
            {
                if (Switches.TryGetValue(table.TableName, out var enabled) == false || rows.TryGetValue(table.TableName, out var row) == false || row.Enabled == enabled)
                {
                    continue;
                }
                if (enabled)
                {
                    if (await scope.RequestAsync(table, RunReasons.SwitchedOn, row.SkippedKeyMin, cancellationToken) is RunRequest request)
                    {
                        requests.Add(request);
                    }
                    on.Add(new TableSwitchOn(table.TableName, row.SkippedKeyMin));
                }
                else
                {
                    unfinished ??= await state.ReadUnfinishedRunsAsync(cancellationToken);
                    var runs = unfinished.Where(run => string.Equals(run.TableName, table.TableName, StringComparison.Ordinal)).ToList();
                    off.Add(new TableSwitchOff(table.TableName, runs.Select(run => run.RunNumber).ToList(), RunHolds.KeyNotRead(table, runs)));
                }
            }
            if (off.Count == 0 && on.Count == 0)
            {
                return marker;
            }

            var registered = await registrar.RegisterAsync(marker, requests, new RunConsumption([], [], [], [], off, on), cancellationToken);
            faults.Reached(FaultPoint.TablesSwitched);
            foreach (var table in off)
            {
                logger.Info(DescribeOff(table));
            }
            foreach (var table in on)
            {
                logger.Info(DescribeOn(table, registered.Runs.FirstOrDefault(run => string.Equals(run.Request.TableName, table.TableName, StringComparison.Ordinal))));
            }
            return registered.Marker;
        }

        static string DescribeOff(TableSwitchOff table)
        {
            var declaration = TableDeclarations.All.Single(candidate => string.Equals(candidate.TableName, table.TableName, StringComparison.Ordinal));
            var runs = table.AbandonedRunNumbers.Count == 0
                ? string.Empty
                : $", abandoning its unfinished run{(table.AbandonedRunNumbers.Count == 1 ? string.Empty : "s")} {string.Join(", ", table.AbandonedRunNumbers.Select(number => number.ToString(CultureInfo.InvariantCulture)))}";
            var kept = table.KeyNotRead is DateTime key ? $", which hadn't read its keys from {MarkerContent.FormatTime(key)}: its skipped key is kept at or below that" : string.Empty;
            var streamed = GcapStreamCatalog.Streams.Any(stream => string.Equals(stream.TableName, table.TableName, StringComparison.Ordinal));
            var next = declaration.PartitionKey != null
                ? "Its stream is consumed unread from now on, and the lowest key among its entries kept; switched back on, it's exported from the earlier of InitialExportFrom and its skipped key."
                : streamed
                    ? "Its stream is consumed unread from now on; switched back on, it's snapshotted whole."
                    : "Switched back on, it's snapshotted whole.";
            return $"Switched {table.TableName} off{runs}{kept}. {next}";
        }

        static string DescribeOn(TableSwitchOn table, NewExportRun? run)
        {
            var streamed = GcapStreamCatalog.Streams.Any(stream => string.Equals(stream.TableName, table.TableName, StringComparison.Ordinal));
            var stream = streamed ? " Its stream carries on from its cursor." : string.Empty;
            if (run == null)
            {
                return $"Switched {table.TableName} back on: it skipped no key, and InitialExportFrom is None, so it needs no export.{stream}";
            }
            var number = run.RunNumber.ToString(CultureInfo.InvariantCulture);
            var reads = run.Request.Kind == RunKind.Snapshot
                ? $"snapshot run {number} reads it whole"
                : run.Request.CutoffFrom is DateTime cutoff
                    ? $"export run {number} reads it from {MarkerContent.FormatTime(cutoff)}"
                    : $"export run {number} reads all it holds";
            return $"Switched {table.TableName} back on: {reads}, so the lake gets what it missed while it was off.{stream}";
        }
    }
}
