using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// A generation's start, as the start-up checks decided it.
    /// </summary>
    /// <param name="Reason">Why it starts: <c>first publish</c>, <c>reset</c> or <c>confirmed</c>.</param>
    /// <param name="Instance"><c>gcap</c>'s instance row, as the checks read it.</param>
    /// <param name="Marker">The marker as it stands once any pending cycle is done, or null when there's none.</param>
    /// <param name="ClearFingerprintUtc">The oldest version row's time, recorded as the clear fingerprint.</param>
    /// <param name="DiscardAfterReservation">A pending cycle the confirmed findings concern, discarded once the marker holds
    /// the new generation; null otherwise.</param>
    public sealed record GenerationStart(string Reason, PublisherInstanceRow Instance, MarkerRead? Marker, DateTime? ClearFingerprintUtc, PendingCycleRecord? DiscardAfterReservation);

    /// <summary>
    /// Starts a generation, or finishes one whose reservation a crash left unrecorded in <c>gcap</c>. Each step is one
    /// write, and a restart picks up after any of them: the intent tells a restart that a start was under way, and the
    /// marker, whether its reservation happened (the start-up checks).
    /// <list type="number">
    /// <item>The seam's precondition holds.</item>
    /// <item>The intent goes into <c>gcap</c>: the number, the token and the reason.</item>
    /// <item>The marker is reserved: the new generation, today's instance and source, its positions emptied, no cycle of
    /// the new generation yet, so its first cycle logs <c>generation_started</c>, and a run number for every table,
    /// switched on or not, so a crash before the record can't give a number out twice whatever the settings are by then.
    /// With no marker, it's created with a new destination id.</item>
    /// <item>A pending cycle the confirmed findings concern is discarded. Only now: discarded before the reservation, a
    /// crash in between would leave no finding to call for the new generation.</item>
    /// <item><c>gcap</c> records the start: the destination, the source, the clear fingerprint and the marker's log
    /// number; the intent and any reset cleared; unfinished runs abandoned; the first start's runs registered with the
    /// numbers the marker holds, and the purge summaries they cover dropped; each table's row switched as set, and a
    /// switched-off table's skipped key lowered to what its abandoned repairs and switch exports hadn't read.</item>
    /// </list>
    /// Before the record, the log says what the start leaves unpublished: with <c>InitialExport:From</c> a date or
    /// <c>None</c>, a generation after an earlier one that published (any but a clear's reset) warns that older rows
    /// keep the earlier generation's copies where it published them; each abandoned run whose unread keys are folded in
    /// is warned of; and so is each abandoned first start or re-export of a partitioned table, which isn't folded in,
    /// whose unread keys start below the new export's cutoff, or that the new generation doesn't export at all (a
    /// switched-off table's included): those rows are published by neither generation (a re-export's may not have been,
    /// since the previous generation may have published them before).
    /// </summary>
    public sealed class GenerationStarter
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly MarkerStore markers;
        readonly SeamPrecondition precondition;
        readonly FirstStartPlanner firstStart;
        readonly ICycleFaults faults;
        readonly TimeProvider timeProvider;
        readonly string source;

        /// <summary>
        /// Initializes a new instance of the <see cref="GenerationStarter"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state.</param>
        /// <param name="markers">The destination's marker.</param>
        /// <param name="precondition">The seam's precondition.</param>
        /// <param name="firstStart">The first start's runs.</param>
        /// <param name="faults">The crash tests' seam.</param>
        /// <param name="timeProvider">The clock, for the generation's number and start time.</param>
        /// <param name="source">Today's <c>_publisher_source</c>.</param>
        public GenerationStarter(IPublisherStateStore state, MarkerStore markers, SeamPrecondition precondition, FirstStartPlanner firstStart, ICycleFaults faults, TimeProvider timeProvider, string source)
        {
            this.state = state;
            this.markers = markers;
            this.precondition = precondition;
            this.firstStart = firstStart;
            this.faults = faults;
            this.timeProvider = timeProvider;
            this.source = source;
        }

        /// <summary>
        /// Starts a generation, and returns the marker as its reservation left it.
        /// </summary>
        /// <exception cref="StartupRefusedException">The seam's precondition doesn't hold.</exception>
        /// <exception cref="PublisherStopException">Another writer changed or created the marker first.</exception>
        public async Task<MarkerRead> StartAsync(GenerationStart start, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(start);
            await precondition.CheckAsync(cancellationToken);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var generation = NextGenerationNumber(now, start.Marker?.Content);
            var token = GenerationTokens.Create();
            await state.RecordPendingGenerationAsync(generation, token, start.Reason, cancellationToken);
            faults.Reached(FaultPoint.GenerationIntentRecorded);

            var content = start.Marker == null
                ? NewMarker(start.Instance.InstanceId, source, generation, token, start.Reason, now)
                : Reservation(start.Marker.Content, start.Instance.InstanceId, source, generation, token, start.Reason, now);
            var lastNumbers = await state.ReadLastRunNumbersAsync(cancellationToken);
            var (withNumbers, _) = RunNumbers.Reserve(content, lastNumbers, TableDeclarations.All.Select(table => table.TableName).ToList());
            var reserved = start.Marker == null
                ? await markers.CreateAsync(withNumbers, cancellationToken)
                : await markers.SwapAsync(start.Marker, withNumbers, cancellationToken);
            faults.Reached(FaultPoint.GenerationReserved);
            logger.Info($"Reserved generation {Number(generation)} ({token}, reason '{start.Reason}') in the marker of destination {reserved.Content.DestinationId:D}.");

            if (start.DiscardAfterReservation is PendingCycleRecord discarded)
            {
                logger.Error($"Discarding pending cycle {Number(discarded.Cycle.CycleNumber)} of generation {Number(discarded.Cycle.Generation)}, which the confirmed findings concern. These of its files may sit at the destination, in no publication log: {Files(discarded)}.");
                await state.DiscardPendingCycleAsync(discarded.Cycle.CycleNumber, cancellationToken);
                faults.Reached(FaultPoint.GenerationPendingCycleDiscarded);
            }

            await CompleteAsync(generation, start.Reason, reserved, start.ClearFingerprintUtc, cancellationToken);
            return reserved;
        }

        /// <summary>
        /// Finishes a generation that the marker holds and whose start <c>gcap</c> hasn't recorded: a crash came between the
        /// reservation and the record.
        /// </summary>
        /// <exception cref="StartupRefusedException">The seam's precondition doesn't hold.</exception>
        public async Task FinishAsync(PublisherInstanceRow instance, MarkerRead marker, DateTime? clearFingerprintUtc, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(instance);
            ArgumentNullException.ThrowIfNull(marker);
            if (instance.PendingGeneration is not long generation || generation != marker.Content.Generation)
            {
                throw new InvalidOperationException($"The marker's generation {Number(marker.Content.Generation)} isn't the one gcap has pending.");
            }
            // The precondition again: copies of the adapter may have started since the crash.
            await precondition.CheckAsync(cancellationToken);
            logger.Info($"Finishing the start of generation {Number(generation)} ({marker.Content.GenerationToken}, reason '{marker.Content.GenerationReason}'), which the marker holds and gcap hadn't recorded.");
            await CompleteAsync(generation, marker.Content.GenerationReason, marker, clearFingerprintUtc, cancellationToken);
        }

        async Task CompleteAsync(long generation, string reason, MarkerRead marker, DateTime? clearFingerprintUtc, CancellationToken cancellationToken)
        {
            var plan = await firstStart.PlanAsync(marker.Content, cancellationToken);
            WarnOfRowsNotPublishedAgain(generation, reason, marker.Content);
            LogAbandonedRuns(generation, plan);
            WarnOfRowsNoGenerationPublishes(generation, plan);
            await state.CompleteGenerationStartAsync(new GenerationStartRecord(generation, marker.Content.DestinationId, source, clearFingerprintUtc, marker.Content.LogNumber, plan.Runs, plan.Covers, plan.Switches) { SkippedKeys = plan.SkippedKeys }, cancellationToken);
            faults.Reached(FaultPoint.GenerationStartCompleted);
            logger.Info($"Generation {Number(generation)} started (reason '{reason}'): publishing to destination {marker.Content.DestinationId:D} from log number {Number(marker.Content.LogNumber + 1)}, {plan.Describe()}.");
        }

        // A generation after an earlier one that published at this destination (the marker's log number is above 0; a
        // new marker's is 0) exports the partitioned tables only as InitialExport:From says, so under a date or None
        // the rows before the cutoff keep the earlier generation's copies in the lake, where it published them. A clear's
        // reset is left out.
        void WarnOfRowsNotPublishedAgain(long generation, string reason, MarkerContent marker)
        {
            var from = firstStart.From;
            if (from.Kind == ExportStartKind.All || marker.LogNumber == 0 || string.Equals(reason, GenerationChecks.ResetReason, StringComparison.Ordinal))
            {
                return;
            }
            var rows = from.Kind == ExportStartKind.Date ? $"dated before {from}" : "already in the database";
            logger.Warn($"Generation {Number(generation)} starts (reason '{reason}') with PublisherSettings:InitialExport:From {from}: rows of the partitioned tables {rows} aren't published again under it, apart from what the previous generation's stream, repairs and switch exports hadn't published yet, so the lake keeps the previous generation's copies of the rows it published. To publish everything again under a new generation, set InitialExport:From to All before confirming it.");
        }

        // Each abandoned run whose unread keys the start folds in, then the others.
        void LogAbandonedRuns(long generation, FirstStartPlan plan)
        {
            foreach (var run in plan.Folded)
            {
                var key = MarkerContent.FormatTime(RunHolds.KeyNotRead(run));
                var kept = plan.Switches.GetValueOrDefault(run.TableName)
                    ? $"{run.TableName}'s export under the new generation starts at or before {key}"
                    : $"{run.TableName} is switched off, so its skipped key is kept at or below {key}";
                logger.Warn($"Generation {Number(generation)} abandons unfinished run {Number(run.RunNumber)} of {run.TableName} ({run.Reason}), which hadn't read its keys from {key}: {kept}.");
            }
            var others = plan.Abandoned.Where(run => plan.Folded.Contains(run) == false).ToList();
            if (others.Count > 0)
            {
                var abandons = plan.Folded.Count == 0 ? "abandons" : "also abandons";
                logger.Info($"Generation {Number(generation)} {abandons} unfinished run{(others.Count == 1 ? string.Empty : "s")} {string.Join(", ", others.Select(run => $"{Number(run.RunNumber)} of {run.TableName} ({run.Reason})"))}: its own first start's runs follow InitialExport:From.");
            }
        }

        // Each abandoned first start or re-export of a partitioned table, which the start doesn't fold in, whose unread
        // keys start below its table's export under the new generation (the plan's cutoff; none under All), or that has
        // no export under it (None with nothing skipped, or the table switched off under a date or None): its rows from
        // that key to the cutoff, or from it on, are published by neither generation. A re-export's may be in the lake
        // already, from the previous generation's stream or first start, so they may not have been. A re-export can't
        // name a switched-off table, so its advice is to switch the table on first. Under All, switching a table on
        // exports all of it, those rows included, so a switched-off table isn't warned of.
        void WarnOfRowsNoGenerationPublishes(long generation, FirstStartPlan plan)
        {
            var from = firstStart.From;
            foreach (var run in plan.Abandoned.Where(run => (string.Equals(run.Reason, RunReasons.FirstStart, StringComparison.Ordinal) || string.Equals(run.Reason, RunReasons.Reexport, StringComparison.Ordinal))
                && plan.Folded.Contains(run) == false
                && TableDeclarations.All.Any(table => string.Equals(table.TableName, run.TableName, StringComparison.Ordinal) && table.PartitionKey != null)))
            {
                var notRead = RunHolds.KeyNotRead(run);
                var key = MarkerContent.FormatTime(notRead);
                var switchedOn = plan.Switches.GetValueOrDefault(run.TableName);
                var export = plan.Runs.FirstOrDefault(planned => string.Equals(planned.Request.TableName, run.TableName, StringComparison.Ordinal) && planned.Request.Kind == RunKind.Export);
                string exports;
                if (switchedOn == false && from.Kind == ExportStartKind.All)
                {
                    continue;
                }
                if (switchedOn == false)
                {
                    exports = $"the new generation exports nothing of {run.TableName}, which is switched off, so {run.TableName}'s rows keyed from {key} on";
                }
                else if (export == null)
                {
                    exports = $"the new generation exports nothing of {run.TableName}, so {run.TableName}'s rows keyed from {key} on";
                }
                else if (export.Request.CutoffFrom is DateTime cutoff && notRead < cutoff)
                {
                    var until = MarkerContent.FormatTime(cutoff);
                    exports = $"the new generation exports {run.TableName} from {until}, so {run.TableName}'s rows keyed from {key} to before {until}";
                }
                else
                {
                    continue;
                }
                var published = string.Equals(run.Reason, RunReasons.Reexport, StringComparison.Ordinal) ? "may not have been published by either generation" : "are published by neither generation";
                var advice = switchedOn ? $"request a re-export of {run.TableName} from {key}" : $"switch {run.TableName} on, then request a re-export of {run.TableName} from {key}";
                logger.Warn($"Generation {Number(generation)} abandons unfinished run {Number(run.RunNumber)} of {run.TableName} ({run.Reason}), which hadn't read its keys from {key}; under InitialExport:From {from} {exports} {published}; {advice} to publish them.");
            }
        }

        /// <summary>
        /// A new generation's number: the time as <c>yyyyMMddHHmmss</c>, raised to the marker's generation plus one when it
        /// isn't above it, so the marker's number never goes backwards whatever the clock does.
        /// </summary>
        public static long NextGenerationNumber(DateTime utcNow, MarkerContent? marker)
        {
            var fromClock = utcNow.Year * 10_000_000_000L + utcNow.Month * 100_000_000L + utcNow.Day * 1_000_000L + utcNow.Hour * 10_000L + utcNow.Minute * 100L + utcNow.Second;
            return marker == null ? fromClock : Math.Max(fromClock, checked(marker.Generation + 1));
        }

        /// <summary>
        /// A new marker for the first generation published to a destination: a new destination id, no cycle yet.
        /// </summary>
        internal static MarkerContent NewMarker(Guid instanceId, string source, long generation, string token, string reason, DateTime nowUtc)
        {
            // The write id, version, time and publisher version are the marker store's to set.
            return new MarkerContent(
                DestinationId: Guid.NewGuid(),
                InstanceId: instanceId,
                Source: source,
                Generation: generation,
                GenerationToken: token,
                GenerationReason: reason,
                GenerationStartedUtc: nowUtc,
                LogNumber: 0,
                CycleNumber: 0,
                CycleId: null,
                AnnouncedCycleId: null,
                AnnouncedLogNumber: null,
                Streams: new Dictionary<string, MarkerStream>(StringComparer.Ordinal),
                Runs: new Dictionary<string, MarkerRuns>(StringComparer.Ordinal),
                MaxPosition: null,
                PublisherVersion: "unset",
                UpdatedUtc: nowUtc,
                WriteId: MarkerContent.NewWriteId(),
                Version: 1);
        }

        /// <summary>
        /// The marker reserved for a new generation. The positions describe the database before it, and each is written
        /// again as the generation publishes, so they're emptied, and a stream that a clear or a restore rewound doesn't
        /// fail its check at every later start. The log, cycle and run numbers carry on, so no name repeats.
        /// </summary>
        internal static MarkerContent Reservation(MarkerContent current, Guid instanceId, string source, long generation, string token, string reason, DateTime nowUtc)
        {
            return current with
            {
                InstanceId = instanceId,
                Source = source,
                Generation = generation,
                GenerationToken = token,
                GenerationReason = reason,
                GenerationStartedUtc = nowUtc,
                CycleId = null,
                AnnouncedCycleId = null,
                AnnouncedLogNumber = null,
                Streams = new Dictionary<string, MarkerStream>(StringComparer.Ordinal),
                Runs = current.Runs.ToDictionary(entry => entry.Key, entry => entry.Value with { MaxTag = null, MaxTagFingerprint = null }, StringComparer.Ordinal),
                MaxPosition = null,
            };
        }

        static string Files(PendingCycleRecord cycle) => cycle.Files.Count == 0
            ? "none"
            : string.Join(", ", cycle.Files.Select(file => $"{file.FilePath} ({(file.State == PendingFileState.Written ? "written" : "recorded")})"));

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
