using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// A stream a cycle builds, with its table's declaration, its target file size, and how much longer than the cycles'
    /// cadence its table waits.
    /// </summary>
    /// <param name="Stream">The stream.</param>
    /// <param name="Table">Its table's declaration.</param>
    /// <param name="TargetBytes">The table's target file size, in bytes.</param>
    /// <param name="ExtraDelay">The table's delay less the global one: the stream publishes once its oldest unconsumed
    /// entry is at least this old, by the database's clock; at zero, every cycle.</param>
    public sealed record CycleStream(GcapStream Stream, TableDeclaration Table, long TargetBytes, TimeSpan ExtraDelay);

    /// <summary>
    /// The most a cycle takes, so its step 1 records a bounded transaction: files; bytes, of the files built so far and
    /// the estimates of those it plans; and read bounds. They're checked between groups, and the cycle's first group is
    /// taken whatever it costs, since an entry can't be split across cycles.
    /// </summary>
    public sealed record CycleCaps(int MaxFiles, long MaxBytes, long MaxReadBoundsBytes)
    {
        /// <summary>200 files, 1 GiB and 64 MB of read bounds.</summary>
        public static CycleCaps Default { get; } = new(200, 1024L * 1024 * 1024, 64L * 1024 * 1024);
    }

    /// <summary>
    /// What a cycle's runs need: the switched-on tables' target file sizes, by name, the budget every run shares, and the
    /// window that gates exports.
    /// </summary>
    public sealed record CycleRunSettings(IReadOnlyDictionary<string, long> TargetBytes, RunBudget Budget, ExportWindow Window)
    {
        readonly int pageSize = RunChunkWriter.PageSize;

        /// <summary>The most rows a run's page reads: <see cref="RunChunkWriter.PageSize"/>, or fewer, so tests can page
        /// row by row.</summary>
        public int PageSize
        {
            get => pageSize;
            internal init => pageSize = value is >= 1 and <= RunChunkWriter.PageSize
                ? value
                : throw new ArgumentOutOfRangeException(nameof(PageSize), value, $"A run's page reads 1 to {RunChunkWriter.PageSize.ToString(CultureInfo.InvariantCulture)} rows.");
        }
    }

    /// <summary>
    /// A stream's backlog as a cycle found it: the age of its oldest unconsumed entry by the database's clock, and whether
    /// the stream was due to publish.
    /// </summary>
    public sealed record StreamBacklog(string TableName, TimeSpan OldestEntryAge, bool Due)
    {
        /// <summary>
        /// The service whose copies hold the stream, which then isn't read, so its age is unknown; null for a stream
        /// not held.
        /// </summary>
        public string? HeldService { get; init; }
    }

    /// <summary>
    /// What a cycle built, whether it stopped at a cap with work left, and each stream's backlog at its start.
    /// </summary>
    public sealed record BuiltCycle(CycleBuild Build, bool StoppedAtCap, IReadOnlyList<StreamBacklog> Backlogs);

    /// <summary>
    /// Builds a cycle's files from its streams, then its runs. The streams go in catalog order, starting after the stream
    /// that last stopped a cycle at a cap, so one stream's backlog can't starve the others. Each stream reads its manifest from its cursor, a page at a
    /// time; a stream whose table waits longer than the cadence waits until its oldest unconsumed entry is old enough, then
    /// publishes everything settled. A batch is settled once committed; a location stream counts its page's rows by stamp,
    /// takes the intents its rule settles, and stops at the first it doesn't. Groups go into files until a cap would be
    /// passed; a stream that consumed entries moves its cursor to the last, and a feed's group that came up short, or a
    /// short location intent, becomes a <c>gap</c> event. The switched-off tables' streams are consumed unread to their
    /// ends, whatever the caps did: each cursor moves to its last entry, and the lowest key among them is kept for the
    /// table's export once it's switched back on. Unless the streams stopped at a cap, the switched-on tables'
    /// runs then share the budget in the run order (<see cref="RunOrder"/>), a page at a time, while the export window and
    /// the caps allow: a run is served until it's done or its period ends, which closes its chunk, so only the run being
    /// served has one open. A writer gap's repair joins them once its gap has ended and its tag can be fixed
    /// (<see cref="WriterGapTags"/>). A purge summary's first repair, and a writer gap's repair, log their <c>gap</c> as
    /// they start. The cycle's folder is made afresh, and every other cycle folder deleted: when a cycle builds, none is
    /// pending.
    /// <para>A service held for running on two copies at once (<see cref="ConcurrentWriters"/>) has its streams left as
    /// they are, switched on or off: no manifest read, no cursor moved, no file; and its tables' runs aren't
    /// read.</para>
    /// </summary>
    public sealed class CycleBuilder
    {
        /// <summary>
        /// The <c>gap</c> event's reason for a group whose rows the adapter database no longer holds in full.
        /// </summary>
        public const string ShortfallReason = "missing from the adapter database";

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IReadOnlyList<CycleStream> streams;
        readonly IReadOnlyList<GcapStream> skippedStreams;
        readonly CycleRunSettings runSettings;
        readonly IPublisherStateStore state;
        readonly IManifestStore manifest;
        readonly ISourceStateReader source;
        readonly StreamFileWriter writer;
        readonly RunChunkWriter runs;
        readonly IAdapterRowReader reader;
        readonly PublishingIdentity identity;
        readonly string workingDirectory;
        readonly CycleCaps caps;
        readonly ICycleFaults faults;
        readonly TimeProvider timeProvider;

        // Each location stream's rule, which keeps what it has seen across cycles.
        readonly Dictionary<string, LocationSettledRule> rules = new(StringComparer.Ordinal);

        // The stream that last stopped a cycle at a cap; the next cycle starts after it.
        int lastCapStream = -1;

        // The tables whose boundaries were checked against the adapter's interval, once a process.
        readonly HashSet<string> checkedBoundaries = new(StringComparer.Ordinal);

        // The writer-gap repairs logged as waiting for their tag, once a process.
        readonly HashSet<(string TableName, int RunNumber)> waitingForTags = [];

        /// <summary>
        /// Initializes a new instance of the <see cref="CycleBuilder"/> class.
        /// </summary>
        /// <param name="streams">The streams to build, in catalog order.</param>
        /// <param name="skippedStreams">The switched-off tables' streams, consumed unread.</param>
        /// <param name="runSettings">What the runs need.</param>
        /// <param name="state"><c>gcap</c>'s state, for the cursors and the runs.</param>
        /// <param name="manifest">The manifest.</param>
        /// <param name="source">The adapter database's clock.</param>
        /// <param name="writer">Writes a stream's groups into files.</param>
        /// <param name="runs">Reads the runs into chunks.</param>
        /// <param name="reader">Counts a location stream's rows.</param>
        /// <param name="identity">What every file carries.</param>
        /// <param name="workingDirectory">Where the cycles' folders go.</param>
        /// <param name="caps">The cycle's caps.</param>
        /// <param name="faults">The crash tests' seam.</param>
        /// <param name="timeProvider">The publisher's clock, for the events' times.</param>
        public CycleBuilder(IReadOnlyList<CycleStream> streams, IReadOnlyList<GcapStream> skippedStreams, CycleRunSettings runSettings, IPublisherStateStore state, IManifestStore manifest, ISourceStateReader source, StreamFileWriter writer, RunChunkWriter runs, IAdapterRowReader reader, PublishingIdentity identity, string workingDirectory, CycleCaps caps, ICycleFaults faults, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(streams);
            ArgumentNullException.ThrowIfNull(skippedStreams);
            ArgumentNullException.ThrowIfNull(runSettings);
            ArgumentNullException.ThrowIfNull(runs);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(manifest);
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
            ArgumentNullException.ThrowIfNull(caps);
            ArgumentNullException.ThrowIfNull(faults);
            ArgumentNullException.ThrowIfNull(timeProvider);
            foreach (var cycleStream in streams)
            {
                var stream = cycleStream.Stream;
                if (string.Equals(cycleStream.Table.TableName, stream.TableName, StringComparison.Ordinal) == false)
                {
                    throw new ArgumentException($"{stream.TableName}'s stream comes with {cycleStream.Table.TableName}'s declaration.", nameof(streams));
                }
                if (cycleStream.TargetBytes <= 0)
                {
                    throw new ArgumentException($"{stream.TableName}'s target file size isn't positive.", nameof(streams));
                }
                if (cycleStream.ExtraDelay < TimeSpan.Zero)
                {
                    throw new ArgumentException($"{stream.TableName}'s delay is shorter than the cycles' cadence.", nameof(streams));
                }
                if (stream.TableClass == GcapTableClass.Location)
                {
                    rules.Add(stream.TableName, new LocationSettledRule(stream.TableName, timeProvider));
                }
            }
            if (skippedStreams.FirstOrDefault(skipped => streams.Any(cycleStream => string.Equals(cycleStream.Stream.TableName, skipped.TableName, StringComparison.Ordinal))) is GcapStream both)
            {
                throw new ArgumentException($"{both.TableName}'s stream is both built and consumed unread.", nameof(skippedStreams));
            }
            foreach (var (table, targetBytes) in runSettings.TargetBytes)
            {
                if (TableDeclarations.All.Any(candidate => string.Equals(candidate.TableName, table, StringComparison.Ordinal)) == false || targetBytes <= 0)
                {
                    throw new ArgumentException($"{table} isn't a published table with a positive target file size.", nameof(runSettings));
                }
            }
            this.streams = streams;
            this.skippedStreams = skippedStreams;
            this.runSettings = runSettings;
            this.state = state;
            this.manifest = manifest;
            this.source = source;
            this.writer = writer;
            this.runs = runs;
            this.reader = reader;
            this.identity = identity;
            this.workingDirectory = workingDirectory;
            this.caps = caps;
            this.faults = faults;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// Builds the cycle after <paramref name="marker"/>'s.
        /// </summary>
        /// <param name="marker">The marker as the last cycle, or the preparation, left it.</param>
        /// <param name="cancellationToken">Cancels the build; nothing is recorded yet.</param>
        public Task<BuiltCycle> BuildAsync(MarkerRead marker, CancellationToken cancellationToken) => BuildAsync(marker, new Dictionary<string, IReadOnlyList<string>>(), cancellationToken);

        /// <summary>
        /// Builds the cycle after <paramref name="marker"/>'s, holding the streams and runs of the services in
        /// <paramref name="held"/>.
        /// </summary>
        /// <param name="marker">The marker as the last cycle, or the preparation, left it.</param>
        /// <param name="held">The services held for running on two copies at once, with their machines.</param>
        /// <param name="cancellationToken">Cancels the build; nothing is recorded yet.</param>
        public async Task<BuiltCycle> BuildAsync(MarkerRead marker, IReadOnlyDictionary<string, IReadOnlyList<string>> held, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            ArgumentNullException.ThrowIfNull(held);
            var heldTables = GcapStreamCatalog.Streams.Where(stream => held.ContainsKey(stream.ServiceId)).Select(stream => stream.TableName).ToHashSet(StringComparer.Ordinal);
            var content = marker.Content;
            var directory = LocalCopies.CycleDirectory(workingDirectory, content.CycleNumber + 1);
            LocalCopies.DeleteCycleDirectories(workingDirectory);
            Directory.CreateDirectory(directory);

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var databaseNow = await source.ReadDatabaseUtcNowAsync(cancellationToken);
            var cursors = (await state.ReadStreamProgressAsync(cancellationToken)).ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
            var build = new Build(caps, now);
            if (content.OwesGenerationStarted)
            {
                build.Events.Add(new PublicationLogEvent(PublicationLogEventType.GenerationStarted, now, Reason: content.GenerationReason));
            }

            var stoppedAtCap = false;
            for (var turn = 0; turn < streams.Count && stoppedAtCap == false; turn++)
            {
                var index = (lastCapStream + 1 + turn) % streams.Count;
                var cycleStream = streams[index];
                if (held.ContainsKey(cycleStream.Stream.ServiceId))
                {
                    build.Backlogs.Add(new StreamBacklog(cycleStream.Stream.TableName, TimeSpan.Zero, false) { HeldService = cycleStream.Stream.ServiceId });
                    continue;
                }
                var settings = new StreamFileSettings(identity.PublisherVersion, identity.AdapterDatabaseVersion, identity.SourceEngine, identity.SourceName, content.Generation, content.GenerationToken, directory, cycleStream.TargetBytes);
                var cursor = cursors.GetValueOrDefault((cycleStream.Stream.TableName, cycleStream.Stream.ServiceId));
                if (await BuildStreamAsync(cycleStream, settings, cursor, databaseNow, build, cancellationToken))
                {
                    stoppedAtCap = true;
                    lastCapStream = index;
                }
            }

            // A switched-off table's entries, whatever the caps did: consumed unread, they cost no file.
            foreach (var skipped in skippedStreams.Where(stream => held.ContainsKey(stream.ServiceId) == false))
            {
                await SkipStreamAsync(skipped, cursors.GetValueOrDefault((skipped.TableName, skipped.ServiceId)), build, cancellationToken);
            }

            var runEffects = new List<RunEffect>();
            if (stoppedAtCap == false)
            {
                stoppedAtCap = await BuildRunsAsync(content, cursors, heldTables, directory, build, runEffects, cancellationToken);
            }

            // The effects in catalog order, whichever stream the cycle started with.
            var effects = GcapStreamCatalog.Streams.SelectMany(stream => build.Effects.Where(effect => string.Equals(effect.TableName, stream.TableName, StringComparison.Ordinal))).ToList();
            faults.Reached(FaultPoint.CycleBuilt);
            return new BuiltCycle(new CycleBuild(marker, build.Files, new CycleEffects(effects, build.TableEffects, runEffects), build.Events), stoppedAtCap, build.Backlogs);
        }

        // Serves the switched-on tables' unfinished runs in the run order, a page at a time, while the cycle's share of the
        // budget and its cadence, the window and the caps allow; returns whether a cap stopped it. Each run served gives its
        // progress as an effect, the fingerprint of its tag's manifest row when its chunks carry the tag, and its events. A
        // writer gap's repair waits while its gap is open, and then until its tag can be fixed. A held table's runs
        // wait.
        async Task<bool> BuildRunsAsync(MarkerContent content, IReadOnlyDictionary<(string TableName, string ServiceId), long> cursors, IReadOnlySet<string> heldTables, string directory, Build build, List<RunEffect> effects, CancellationToken cancellationToken)
        {
            var unfinished = await state.ReadUnfinishedRunsAsync(cancellationToken);
            var cycleRuns = new List<ExportRunRow>();
            foreach (var run in unfinished.Where(run => runSettings.TargetBytes.ContainsKey(run.TableName) && heldTables.Contains(run.TableName) == false))
            {
                if (run.Kind != RunKind.Repair || string.Equals(run.Reason, RunReasons.PurgeSummary, StringComparison.Ordinal))
                {
                    cycleRuns.Add(run);
                }
                else if (string.Equals(run.Reason, RunReasons.WriterGap, StringComparison.Ordinal) && run.StampMax != null && await TaggedAsync(run, content, cursors, unfinished, cancellationToken) is ExportRunRow tagged)
                {
                    cycleRuns.Add(tagged);
                }
            }
            if (cycleRuns.Count == 0)
            {
                return false;
            }
            var readings = new List<RunReading>();
            var boundaries = new Dictionary<string, IReadOnlyList<DateTime>>(StringComparer.Ordinal);
            var stoppedAtCap = false;
            try
            {
                RunReading? serving = null;
                // The cycle's share of the budget: what it holds as the runs start, read for about a cadence at most. The
                // budget refills while they read, so pages taking from it alone would read on at the rate until a cap ended
                // the cycle; and a database slower than the rate would take more than a cadence to read even the share.
                // Either way the cycle's streams would wait for its runs. An empty page counts against the time too, so a
                // repair's empty slices or an export's empty periods take a cadence a cycle at most; and a page is always
                // read, so the runs move on however slowly the database reads.
                var share = runSettings.Budget.Available;
                var runsStarted = timeProvider.GetTimestamp();
                long taken = 0;
                var pages = 0;
                // The share, the time, the order and the caps come before a run's reading starts, so a run is only started
                // to read.
                while (taken < share && (pages == 0 || timeProvider.GetElapsedTime(runsStarted) < runSettings.Budget.Cadence))
                {
                    var exportsMayRead = runSettings.Window.IsOpen(timeProvider.GetUtcNow().UtcDateTime);
                    ExportRunRow? next = null;
                    if (serving == null)
                    {
                        var scheduled = cycleRuns.Select(run => readings.FirstOrDefault(reading => reading.Run == run) is RunReading started
                            ? new ScheduledRun(run, started.IsDone, started.NextPeriodStart)
                            : new ScheduledRun(run, false, run.NextPeriodStart)).ToList();
                        if (RunOrder.Next(scheduled, exportsMayRead) is not ScheduledRun candidate)
                        {
                            break;
                        }
                        next = candidate.Run;
                    }
                    else if (serving.Run.Kind == RunKind.Export && exportsMayRead == false)
                    {
                        // The window shut mid-period: the export waits for the next one, its chunk closed with the cycle.
                        break;
                    }
                    if (build.RunPageFits(serving?.OpenChunkEstimatedBytes ?? 0) == false)
                    {
                        stoppedAtCap = true;
                        break;
                    }
                    serving ??= readings.FirstOrDefault(reading => reading.Run == next) ?? await StartRunAsync(next!, content, directory, boundaries, readings, cancellationToken);
                    var limit = runSettings.Budget.Take((int)Math.Min(runSettings.PageSize, share - taken));
                    var closed = serving.Chunks.Count;
                    var read = await serving.ReadPageAsync(limit, cancellationToken);
                    runSettings.Budget.Return(limit - (int)read);
                    taken += read;
                    pages++;
                    build.Add(serving.Chunks.Skip(closed).Select(chunk => CycleDataFile.FromRun(chunk, serving.Run)).ToList());
                    if (read < limit)
                    {
                        // Its period or its table came to an end: the order is taken again.
                        serving = null;
                    }
                }
                foreach (var reading in readings)
                {
                    var closed = reading.Chunks.Count;
                    var effect = reading.Close();
                    build.Add(reading.Chunks.Skip(closed).Select(chunk => CycleDataFile.FromRun(chunk, reading.Run)).ToList());
                    effects.Add(effect with { TagFingerprint = reading.Chunks.Count == 0 ? null : await TagFingerprintAsync(reading.Run, cancellationToken) });
                    if (reading.Run.State == RunState.Registered && reading.Run.Kind == RunKind.Export)
                    {
                        build.Events.Add(RunEvents.Started(reading.Run, build.Now));
                    }
                    // A purge summary's gap, or a writer gap, once: the repair that carries it starts in this cycle.
                    if (reading.Run.State == RunState.Registered && reading.Run.GapDetail != null)
                    {
                        build.Events.Add(RepairGap(reading.Run, build.Now));
                    }
                    if (effect.State == RunState.Done && reading.Run.Kind != RunKind.Repair)
                    {
                        build.Events.Add(RunEvents.Completed(reading.Run, effect.RecordsWritten, build.Now));
                    }
                }
            }
            finally
            {
                foreach (var reading in readings)
                {
                    reading.Dispose();
                }
            }
            return stoppedAtCap;
        }

        // A writer gap's ended repair with its tag: the one an earlier cycle fixed, or one fixed now from its stream's
        // highest manifest id, read after the cycle's streams and before the repair starts (WriterGapTags); null while it
        // waits, which is logged once a process.
        async Task<ExportRunRow?> TaggedAsync(ExportRunRow run, MarkerContent content, IReadOnlyDictionary<(string TableName, string ServiceId), long> cursors, IReadOnlyList<ExportRunRow> unfinished, CancellationToken cancellationToken)
        {
            if (run.PositionTag > 0)
            {
                return run;
            }
            var stream = GcapStreamCatalog.Streams.FirstOrDefault(candidate => string.Equals(candidate.TableName, run.TableName, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Writer-gap repair run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} has no stream to take its tag from.");
            var used = WriterGapTags.UsedPosition(stream, content, cursors.GetValueOrDefault((stream.TableName, stream.ServiceId)), unfinished);
            var highest = await manifest.ReadHighestIdAsync(stream.TableName, stream.ServiceId, cancellationToken);
            if (WriterGapTags.Release(highest, used) is long tag)
            {
                return run with { PositionTag = tag };
            }
            if (waitingForTags.Add((run.TableName, run.RunNumber)))
            {
                logger.Info($"Writer-gap repair run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} waits to start: its tag must be above position {used.ToString(CultureInfo.InvariantCulture)}, the highest its stream used before this cycle, and the stream's highest manifest id is {highest?.ToString(CultureInfo.InvariantCulture) ?? "none"}. It starts once the stream has a later batch.");
            }
            return null;
        }

        // A repair's gap event, with its warning: a purge summary's, or a writer gap's.
        static PublicationLogEvent RepairGap(ExportRunRow run, DateTime now)
        {
            var number = run.RunNumber.ToString(CultureInfo.InvariantCulture);
            if (string.Equals(run.Reason, RunReasons.WriterGap, StringComparison.Ordinal))
            {
                var written = RunEvents.WriterGap(run, now);
                var gap = WriterGapDetail.Parse(run.GapDetail!);
                var where = gap.MachineName.Length == 0 ? string.Empty : $" on '{gap.MachineName}'";
                var keys = run.KeyMin is DateTime keyMin ? $"rows keyed before {MarkerContent.FormatTime(keyMin)}, or " : string.Empty;
                keys += run.KeyMax is DateTime keyMax ? $"rows keyed after {MarkerContent.FormatTime(keyMax)}, or " : string.Empty;
                logger.Warn($"{gap.ServiceId}{where} wrote {run.TableName} without announcing it; repair run {number} reads its rows stamped {MarkerContent.FormatTime(run.StampMin!.Value)} to {MarkerContent.FormatTime(run.StampMax!.Value)} again, at tag {run.PositionTag.ToString(CultureInfo.InvariantCulture)}. It can't recover {keys}rows whose stamps are more than {WriterGaps.StampMargin.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes from the database's clock.");
                return written;
            }
            var purged = RunEvents.PurgeGap(run, now);
            logger.Warn($"{run.TableName}'s manifest entries {purged.PositionFirst?.ToString(CultureInfo.InvariantCulture)} to {purged.PositionLast?.ToString(CultureInfo.InvariantCulture)}, {purged.RowCount?.ToString(CultureInfo.InvariantCulture)} row(s), were purged before the publisher consumed them; repair run {number} reads them again.");
            return purged;
        }

        async Task<RunReading> StartRunAsync(ExportRunRow run, MarkerContent content, string directory, Dictionary<string, IReadOnlyList<DateTime>> boundaries, List<RunReading> readings, CancellationToken cancellationToken)
        {
            // A generation's start abandons every unfinished run, so another generation's run here is a bug.
            if (run.Generation != content.Generation)
            {
                throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} belongs to generation {run.Generation.ToString(CultureInfo.InvariantCulture)}, not the cycle's {content.Generation.ToString(CultureInfo.InvariantCulture)}.");
            }
            // A run's reading starts once a cycle and carries its progress to the cycle's end; another would read again
            // from the run's stored progress.
            if (readings.Any(reading => reading.Run.RunNumber == run.RunNumber && string.Equals(reading.Run.TableName, run.TableName, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.TableName} was already started this cycle.");
            }
            var table = TableDeclarations.All.Single(candidate => string.Equals(candidate.TableName, run.TableName, StringComparison.Ordinal));
            // Only an export's periods follow the partitions; a repair's follow its keys.
            var exported = run.Kind == RunKind.Export;
            if (exported && boundaries.ContainsKey(table.TableName) == false)
            {
                boundaries[table.TableName] = await ReadBoundariesAsync(table.TableName, cancellationToken);
            }
            var settings = new StreamFileSettings(identity.PublisherVersion, identity.AdapterDatabaseVersion, identity.SourceEngine, identity.SourceName, content.Generation, content.GenerationToken, directory, runSettings.TargetBytes[run.TableName]);
            var reading = runs.Start(settings, table, run, exported ? boundaries[table.TableName] : [], timeProvider.GetUtcNow().UtcDateTime);
            readings.Add(reading);
            return reading;
        }

        // A table's partition boundaries, read once a cycle; checked against the adapter's interval once a process, since
        // the periods follow the partitions as they are either way.
        async Task<IReadOnlyList<DateTime>> ReadBoundariesAsync(string tableName, CancellationToken cancellationToken)
        {
            var boundaries = await source.ReadPartitionBoundariesAsync(tableName, cancellationToken);
            if (checkedBoundaries.Add(tableName))
            {
                var interval = await source.ReadPartitionIntervalAsync(cancellationToken);
                var irregular = ExportPeriods.Irregular(boundaries, interval);
                if (irregular == null)
                {
                    logger.Warn($"The adapter's partition interval is '{interval ?? "unset"}', which this release doesn't know; {tableName}'s export periods follow its partitions as they are.");
                }
                else if (irregular.Count > 0)
                {
                    logger.Warn($"{tableName}'s partitions aren't all one {interval} apart ({string.Join(", ", irregular.Select(pair => $"{ExportPeriods.Describe(pair.From)} to {ExportPeriods.Describe(pair.To)}"))}); its export periods follow its partitions as they are.");
                }
            }
            return boundaries;
        }

        // The manifest row with the run's tag, for the marker's check: none for class S, whose tag is its run number, or
        // when the row is gone.
        async Task<ManifestFingerprint?> TagFingerprintAsync(ExportRunRow run, CancellationToken cancellationToken)
        {
            var stream = GcapStreamCatalog.Streams.FirstOrDefault(candidate => string.Equals(candidate.TableName, run.TableName, StringComparison.Ordinal));
            if (stream == null || run.PositionTag <= 0)
            {
                return null;
            }
            var entry = await manifest.ReadEntryAsync(run.PositionTag, cancellationToken);
            return entry != null && string.Equals(entry.TableName, stream.TableName, StringComparison.Ordinal) && string.Equals(entry.ServiceId, stream.ServiceId, StringComparison.Ordinal)
                ? entry.Fingerprint
                : null;
        }

        // Consumes a switched-off table's entries to their end without reading its rows: its cursor moves to the last, and
        // the lowest key among them is kept, so that its export can start there once it's switched back on.
        async Task SkipStreamAsync(GcapStream stream, long cursor, Build build, CancellationToken cancellationToken)
        {
            ManifestEntry? last = null;
            DateTime? lowest = null;
            while (true)
            {
                var page = await manifest.ReadPageAsync(stream.TableName, stream.ServiceId, last?.Id ?? cursor, StreamGrouper.PageSize, cancellationToken);
                var pageLowest = page.Min(entry => entry.KeyMin);
                if (lowest == null || pageLowest < lowest)
                {
                    lowest = pageLowest;
                }
                if (page.Count > 0)
                {
                    last = page[^1];
                }
                if (page.Count < StreamGrouper.PageSize)
                {
                    break;
                }
            }
            if (last == null)
            {
                return;
            }
            build.Effects.Add(new StreamEffect(stream.TableName, stream.ServiceId, last.Fingerprint));
            if (lowest is DateTime skippedKeyMin)
            {
                build.TableEffects.Add(new TableEffect(stream.TableName, skippedKeyMin));
            }
        }

        // Builds one stream's files; returns whether it stopped the cycle at a cap.
        async Task<bool> BuildStreamAsync(CycleStream cycleStream, StreamFileSettings settings, long cursor, DateTime databaseNow, Build build, CancellationToken cancellationToken)
        {
            var stream = cycleStream.Stream;
            var page = await manifest.ReadPageAsync(stream.TableName, stream.ServiceId, cursor, StreamGrouper.PageSize, cancellationToken);
            if (page.Count == 0)
            {
                return false;
            }
            var age = databaseNow - page[0].RecordCreationTimeUtc;
            // At the cadence's own delay every cycle publishes, whatever the clocks say.
            var due = cycleStream.ExtraDelay == TimeSpan.Zero || age >= cycleStream.ExtraDelay;
            build.Backlogs.Add(new StreamBacklog(stream.TableName, age, due));
            if (due == false)
            {
                return false;
            }

            ManifestEntry? lastConsumed = null;
            var stoppedAtCap = false;
            while (true)
            {
                var settled = rules.TryGetValue(stream.TableName, out var rule) ? await SettleAsync(cycleStream, rule, page, cancellationToken) : null;
                var consumable = settled?.Select(intent => intent.Entry).ToList() ?? page;
                if (consumable.Count != 0)
                {
                    var groups = StreamGrouper.Group(consumable);
                    var taken = build.Take(writer.PlanCosts(settings, cycleStream.Table, groups));
                    if (taken > 0)
                    {
                        var chosen = taken == groups.Count ? groups : groups.Take(taken).ToList();
                        var result = await writer.WriteAsync(settings, cycleStream.Table, stream, chosen, cancellationToken);
                        build.Add(result.Files.Select(CycleDataFile.FromStream).ToList());
                        build.Events.AddRange(result.Shortfalls.Select(shortfall => GapEvent(shortfall, chosen, build.Now)));
                        lastConsumed = chosen[^1].Entries[^1];
                        if (settled != null)
                        {
                            build.Events.AddRange(ShortIntentEvents(settled, lastConsumed.Id, build.Now));
                        }
                    }
                    if (taken < groups.Count)
                    {
                        stoppedAtCap = true;
                        break;
                    }
                }
                // A location stream stops at its first unsettled intent.
                if (consumable.Count < page.Count || page.Count < StreamGrouper.PageSize)
                {
                    break;
                }
                page = await manifest.ReadPageAsync(stream.TableName, stream.ServiceId, lastConsumed!.Id, StreamGrouper.PageSize, cancellationToken);
                if (page.Count == 0)
                {
                    break;
                }
            }
            if (lastConsumed != null)
            {
                build.Effects.Add(new StreamEffect(stream.TableName, stream.ServiceId, lastConsumed.Fingerprint));
            }
            return stoppedAtCap;
        }

        // The settled prefix of a location stream's page, from its rows counted by stamp over the page's windows.
        async Task<IReadOnlyList<SettledIntent>> SettleAsync(CycleStream cycleStream, LocationSettledRule rule, IReadOnlyList<ManifestEntry> page, CancellationToken cancellationToken)
        {
            var rows = new Dictionary<DateTime, long>();
            foreach (var count in ReadPlanner.PlanLocationCounts(cycleStream.Table, page))
            {
                foreach (var (stamp, counted) in await reader.CountAsync(count, cancellationToken))
                {
                    rows[stamp] = rows.GetValueOrDefault(stamp) + counted;
                }
            }
            return rule.Settle(page, rows);
        }

        // The gap events of the short intents consumed, up to and including the one with id lastConsumedId: each intent,
        // its window, and both counts.
        static IEnumerable<PublicationLogEvent> ShortIntentEvents(IReadOnlyList<SettledIntent> settled, long lastConsumedId, DateTime now)
        {
            foreach (var intent in settled.Where(intent => intent.Outcome == IntentOutcome.Short && intent.Entry.Id <= lastConsumedId))
            {
                var entry = intent.Entry;
                var id = entry.Id.ToString(CultureInfo.InvariantCulture);
                logger.Warn($"{entry.TableName}'s location intent {id} targeted {entry.RecordCount.ToString(CultureInfo.InvariantCulture)} row(s), and {intent.Rows.ToString(CultureInfo.InvariantCulture)} carry its stamp, a count that has held for {LocationSettledRule.HoldTime.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes; published with a shortfall.");
                yield return new PublicationLogEvent(
                    PublicationLogEventType.Gap,
                    now,
                    TableName: entry.TableName,
                    PositionFirst: entry.Id,
                    PositionLast: entry.Id,
                    RowCount: entry.RecordCount - intent.Rows,
                    KeyFrom: entry.KeyMin,
                    KeyTo: entry.KeyMax,
                    Reason: ShortfallReason,
                    Detail: string.Create(CultureInfo.InvariantCulture, $"{{\"expected\":{entry.RecordCount},\"read\":{intent.Rows}}}"));
            }
        }

        // A shortfall's gap event: the group's entries, the key range they cover, and both counts.
        static PublicationLogEvent GapEvent(GroupShortfall shortfall, IReadOnlyList<EntryGroup> groups, DateTime now)
        {
            var keyed = groups.Single(group => group.FirstEntryId == shortfall.FirstEntryId).Entries.Where(entry => entry.KeyMin != null && entry.KeyMax != null).ToList();
            return new PublicationLogEvent(
                PublicationLogEventType.Gap,
                now,
                TableName: shortfall.TableName,
                PositionFirst: shortfall.FirstEntryId,
                PositionLast: shortfall.LastEntryId,
                RowCount: shortfall.Expected - shortfall.Read,
                KeyFrom: keyed.Count == 0 ? null : keyed.Min(entry => entry.KeyMin),
                KeyTo: keyed.Count == 0 ? null : keyed.Max(entry => entry.KeyMax),
                Reason: ShortfallReason,
                Detail: string.Create(CultureInfo.InvariantCulture, $"{{\"expected\":{shortfall.Expected},\"read\":{shortfall.Read}}}"));
        }

        // A cycle as it's built: its files, events, effects and backlogs, and what it has taken against the caps.
        sealed class Build(CycleCaps caps, DateTime now)
        {
            long files;
            double bytes;
            long readBoundsBytes;
            int groups;
            int pages;

            public DateTime Now { get; } = now;

            public List<CycleDataFile> Files { get; } = [];

            public List<PublicationLogEvent> Events { get; } = [];

            public List<StreamEffect> Effects { get; } = [];

            public List<TableEffect> TableEffects { get; } = [];

            public List<StreamBacklog> Backlogs { get; } = [];

            // How many of the leading groups fit within the caps, on top of what's built; the cycle's first always does.
            public int Take(IReadOnlyList<GroupCost> costs)
            {
                var plannedFiles = files;
                var plannedBytes = bytes;
                var plannedBounds = readBoundsBytes;
                var taken = 0;
                foreach (var cost in costs)
                {
                    plannedFiles += cost.Files;
                    plannedBytes += cost.Bytes;
                    plannedBounds += cost.ReadBoundsBytes;
                    if (groups + taken > 0 && (plannedFiles > caps.MaxFiles || plannedBytes > caps.MaxBytes || plannedBounds > caps.MaxReadBoundsBytes))
                    {
                        break;
                    }
                    taken++;
                }
                groups += taken;
                return taken;
            }

            // Whether a run's next page fits: the files built, the open chunk counted as one more with its estimate, and the
            // read bounds so far, each still below its cap; the cycle's first group or page always does.
            public bool RunPageFits(long openChunkBytes)
            {
                var openFiles = openChunkBytes > 0 ? 1 : 0;
                if (groups + pages > 0 && (files + openFiles >= caps.MaxFiles || bytes + openChunkBytes >= caps.MaxBytes || readBoundsBytes >= caps.MaxReadBoundsBytes))
                {
                    return false;
                }
                pages++;
                return true;
            }

            // The files as built: their count, sizes and bounds replace the plan's estimates.
            public void Add(IReadOnlyList<CycleDataFile> built)
            {
                Files.AddRange(built);
                files += built.Count;
                bytes += built.Sum(file => (double)file.Built.SizeBytes);
                readBoundsBytes += built.Sum(file => (long)file.ReadBounds.Length);
            }
        }
    }
}
