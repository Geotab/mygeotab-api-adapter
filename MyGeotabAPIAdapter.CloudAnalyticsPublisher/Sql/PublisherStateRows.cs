using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// <c>gcap.PublisherInstance</c>'s one row: this database's identity as a source, the destination it publishes to, and
    /// the work in progress that a crash or a clear can leave.
    /// </summary>
    /// <param name="InstanceId">The database's instance id, made by the cumulative script.</param>
    /// <param name="DestinationId">The destination's id, null until the first publish.</param>
    /// <param name="SourceName">The source the last generation published, null until then.</param>
    /// <param name="ClearFingerprintUtc">The oldest <c>MyGeotabVersionInfo2</c> row's time, as last recorded.</param>
    /// <param name="PendingGeneration">A generation whose start is in progress.</param>
    /// <param name="PendingGenerationToken">Its token.</param>
    /// <param name="PendingGenerationReason">Why it's starting.</param>
    /// <param name="ResetPending">Set by the reset that the adapter's clear script calls.</param>
    /// <param name="LastResetUtc">When the reset ran.</param>
    /// <param name="LastReexportRequestId">The last re-export request registered.</param>
    /// <param name="LastAppliedLogNumber">The log number of the last cycle whose progress this database applied.</param>
    public sealed record PublisherInstanceRow(
        Guid InstanceId,
        Guid? DestinationId,
        string? SourceName,
        DateTime? ClearFingerprintUtc,
        long? PendingGeneration,
        string? PendingGenerationToken,
        string? PendingGenerationReason,
        bool ResetPending,
        DateTime? LastResetUtc,
        string? LastReexportRequestId,
        long? LastAppliedLogNumber);

    /// <summary>
    /// A stream's cursor: the last manifest id consumed.
    /// </summary>
    public sealed record StreamProgressRow(string TableName, string ServiceId, long LastConsumedId);

    /// <summary>
    /// A table's row in <c>gcap.PublishedTable</c>: its switch as the publisher last applied it, the lowest key its stream
    /// consumed unread while it was off, and when its last snapshot began reading.
    /// </summary>
    /// <param name="TableName">The table.</param>
    /// <param name="Enabled">Whether it's switched on.</param>
    /// <param name="EnabledChangedUtc">When the switch last changed.</param>
    /// <param name="SkippedKeyMin">The lowest key consumed unread while it was off; null when there's none.</param>
    /// <param name="LastSnapshotStartedUtc">When its last snapshot began reading, by the publisher's clock; null before
    /// any did.</param>
    public sealed record PublishedTableRow(string TableName, bool Enabled, DateTime EnabledChangedUtc, DateTime? SkippedKeyMin, DateTime? LastSnapshotStartedUtc);

    /// <summary>
    /// What a pending file is: a table's data file or the cycle's publication log file.
    /// </summary>
    public enum PendingFileRole : short
    {
        /// <summary>A table's data file.</summary>
        Data = 1,

        /// <summary>The cycle's publication log file.</summary>
        Log = 2,
    }

    /// <summary>
    /// Where a pending file is: recorded, or written to the destination.
    /// </summary>
    public enum PendingFileState : short
    {
        /// <summary>Recorded with its name and checksums; not known to be at the destination.</summary>
        Recorded = 1,

        /// <summary>At the destination under its name, with its checksums.</summary>
        Written = 2,
    }

    /// <summary>
    /// A file of a pending cycle (<c>gcap.PendingFile</c>): its name, what it holds and how to rebuild it, and its
    /// checksums.
    /// </summary>
    /// <param name="Id">The row's id; 0 before it's recorded.</param>
    /// <param name="CycleNumber">The cycle's number.</param>
    /// <param name="Role">A data file or the log file.</param>
    /// <param name="FilePath">Its path relative to the destination's root, date folder included.</param>
    /// <param name="TableName">A data file's table.</param>
    /// <param name="Kind">A data file's kind.</param>
    /// <param name="StreamServiceId">A stream file's writing service.</param>
    /// <param name="PositionFirst">A stream file's first entry id, or a run file's tag.</param>
    /// <param name="PositionLast">A stream file's last entry id, or a run file's tag.</param>
    /// <param name="RunNumber">A run file's run number.</param>
    /// <param name="ChunkNumber">An export's or a repair's chunk number.</param>
    /// <param name="PartNumber">A stream file's or a snapshot's part number.</param>
    /// <param name="KeyFrom">The lowest partition-key value it holds.</param>
    /// <param name="KeyTo">The highest.</param>
    /// <param name="ReadBounds">What to read to build it again, as JSON.</param>
    /// <param name="RecordCount">Its rows.</param>
    /// <param name="ByteSize">Its size.</param>
    /// <param name="Sha256">Its SHA-256, lowercase hexadecimal.</param>
    /// <param name="Md5">Its MD5, lowercase hexadecimal.</param>
    /// <param name="State">Recorded or written.</param>
    public sealed record PendingFileRow(
        long Id,
        long CycleNumber,
        PendingFileRole Role,
        string FilePath,
        string? TableName,
        OutputKind? Kind,
        string? StreamServiceId,
        long? PositionFirst,
        long? PositionLast,
        int? RunNumber,
        int? ChunkNumber,
        int? PartNumber,
        DateTime? KeyFrom,
        DateTime? KeyTo,
        string? ReadBounds,
        long RecordCount,
        long ByteSize,
        string Sha256,
        string Md5,
        PendingFileState State)
    {
        /// <summary>
        /// The checksums the file was recorded with.
        /// </summary>
        public FileChecksums Checksums => new(ByteSize, Sha256, Md5);
    }

    /// <summary>
    /// A cycle recorded and not yet applied (<c>gcap.PendingCycle</c>).
    /// </summary>
    /// <param name="CycleNumber">The cycle's number, the marker's next.</param>
    /// <param name="CycleId">Its id, random; the marker's swap names it.</param>
    /// <param name="LogNumber">Its log number, the marker's next.</param>
    /// <param name="Generation">The generation its files belong to.</param>
    /// <param name="GenerationToken">That generation's token.</param>
    /// <param name="ExpectedMarkerVersion">The marker's store version its announcement swaps from.</param>
    /// <param name="Effects">What applying it changes, as JSON.</param>
    /// <param name="LogEvents">Its publication log's events other than files, as JSON.</param>
    public sealed record PendingCycleRow(
        long CycleNumber,
        Guid CycleId,
        long LogNumber,
        long Generation,
        string GenerationToken,
        string ExpectedMarkerVersion,
        string Effects,
        string LogEvents);

    /// <summary>
    /// A pending cycle with its files.
    /// </summary>
    public sealed record PendingCycleRecord(PendingCycleRow Cycle, IReadOnlyList<PendingFileRow> Files);

    /// <summary>
    /// Every pending cycle, and any pending file whose cycle has no row: there should be at most one cycle and no stray
    /// file, and anything else needs the operator.
    /// </summary>
    public sealed record PendingState(IReadOnlyList<PendingCycleRecord> Cycles, IReadOnlyList<PendingFileRow> StrayFiles);

    /// <summary>
    /// A copy of the adapter's announcement of one service (<c>gcap.WriterStatus</c>).
    /// </summary>
    /// <param name="ServiceId">The service.</param>
    /// <param name="MachineName">The copy's machine.</param>
    /// <param name="Enabled">Whether the service is enabled in that copy.</param>
    /// <param name="LastTrackingUtc">The tracking stamp of the copy's last announced write.</param>
    /// <param name="HeartbeatUtc">The copy's last heartbeat.</param>
    /// <param name="StoppedUtc">When the copy stopped cleanly, if it did.</param>
    /// <param name="StartedUtc">When the copy last started, by the database's clock.</param>
    public sealed record WriterStatusRow(string ServiceId, string MachineName, bool Enabled, DateTime? LastTrackingUtc, DateTime HeartbeatUtc, DateTime? StoppedUtc, DateTime StartedUtc);

    /// <summary>
    /// A writer status to remove, as it was read: removed only while its heartbeat is still that one.
    /// </summary>
    /// <param name="ServiceId">The service.</param>
    /// <param name="MachineName">The copy's machine.</param>
    /// <param name="HeartbeatUtc">Its heartbeat as read.</param>
    public sealed record WriterStatusKey(string ServiceId, string MachineName, DateTime HeartbeatUtc);

    /// <summary>
    /// A run (<c>gcap.ExportRun</c>): what it reads, its tag, and how far it has got.
    /// </summary>
    /// <param name="TableName">Its table.</param>
    /// <param name="RunNumber">Its number, reserved in the marker before it was registered.</param>
    /// <param name="Kind">An export, a snapshot or a repair.</param>
    /// <param name="Reason">Why it was registered.</param>
    /// <param name="RequestId">The re-export request it answers, if any.</param>
    /// <param name="Generation">The generation it was registered under.</param>
    /// <param name="PositionTag">The position every row it publishes carries; a writer-gap repair's is 0 until it starts
    /// reading.</param>
    /// <param name="CutoffFrom">An export's cutoff.</param>
    /// <param name="KeyMin">A repair's lowest partition key.</param>
    /// <param name="KeyMax">A repair's highest partition key.</param>
    /// <param name="StampMin">A repair's lowest stamp.</param>
    /// <param name="StampMax">A repair's highest stamp.</param>
    /// <param name="NextPeriodStart">An export's next period's start, which holds retirement.</param>
    /// <param name="ResumeAfter">The last key of the last chunk published, as JSON; null before the first.</param>
    /// <param name="NextChunkNumber">The number its next chunk or part takes.</param>
    /// <param name="RecordsWritten">The rows its published files hold.</param>
    /// <param name="State">Where it stands.</param>
    /// <param name="RegisteredUtc">When it was registered, by the database's clock.</param>
    /// <param name="CompletedUtc">When it was done or abandoned.</param>
    /// <param name="GapDetail">A repair's gap, as JSON, for the gap event its first read logs; null for any other run, and
    /// for a purge summary's repairs but its first.</param>
    public sealed record ExportRunRow(
        string TableName,
        int RunNumber,
        RunKind Kind,
        string Reason,
        string? RequestId,
        long Generation,
        long PositionTag,
        DateTime? CutoffFrom,
        DateTime? KeyMin,
        DateTime? KeyMax,
        DateTime? StampMin,
        DateTime? StampMax,
        DateTime? NextPeriodStart,
        string? ResumeAfter,
        int NextChunkNumber,
        long RecordsWritten,
        RunState State,
        DateTime RegisteredUtc,
        DateTime? CompletedUtc,
        string? GapDetail = null);

    /// <summary>
    /// A purge summary (<c>gcap.PurgeSummary</c>): batches of a stream that the adapter's safety net purged before the
    /// publisher consumed them, whose rows a repair reads again.
    /// </summary>
    /// <param name="Id">Its id.</param>
    /// <param name="TableName">The stream's table.</param>
    /// <param name="ServiceId">The stream's service.</param>
    /// <param name="FirstManifestId">The lowest manifest id it covers.</param>
    /// <param name="LastManifestId">The highest manifest id it covers.</param>
    /// <param name="BatchCount">The batches it covers.</param>
    /// <param name="RecordCountTotal">The rows those batches recorded.</param>
    /// <param name="StampMin">The lowest stamp, the batches' brackets included.</param>
    /// <param name="StampMax">The highest stamp, the batches' brackets included.</param>
    /// <param name="KeyMin">The lowest partition key; null when no batch had keys.</param>
    /// <param name="KeyMax">The highest partition key; null when no batch had keys.</param>
    /// <param name="KeyRanges">The batches' key windows, sorted and merged, as JSON; null when no batch had keys.</param>
    public sealed record PurgeSummaryRow(long Id, string TableName, string ServiceId, long FirstManifestId, long LastManifestId, int BatchCount, long RecordCountTotal, DateTime StampMin, DateTime StampMax, DateTime? KeyMin, DateTime? KeyMax, string? KeyRanges);

    /// <summary>
    /// A writer gap (<c>gcap.WriterGap</c>): a tracking write of a service that no copy of the adapter announced, which a
    /// copy found as it started with the switch on, one row per table the service writes.
    /// </summary>
    /// <param name="Id">Its id.</param>
    /// <param name="ServiceId">The service.</param>
    /// <param name="TableName">A table the service writes.</param>
    /// <param name="MachineName">The machine the tracking row named.</param>
    /// <param name="AnnouncedUtc">The last stamp the service's copies announced; null when none was.</param>
    /// <param name="UnannouncedUtc">The tracking row's stamp, which none announced.</param>
    public sealed record WriterGapRow(long Id, string ServiceId, string TableName, string MachineName, DateTime? AnnouncedUtc, DateTime UnannouncedUtc);

    /// <summary>
    /// New bounds for an open writer-gap repair: its start lowered, or its end set, with its gap's details.
    /// </summary>
    /// <param name="TableName">The repair's table.</param>
    /// <param name="RunNumber">Its number.</param>
    /// <param name="StampMin">Its lowest stamp, no higher than before.</param>
    /// <param name="KeyMin">Its lowest key, no higher than before; null for a reference table's, which has none.</param>
    /// <param name="StampMax">Its highest stamp, once the gap has ended; null while it's open.</param>
    /// <param name="KeyMax">Its highest key, set with its highest stamp; null for a reference table's.</param>
    /// <param name="GapDetail">Its gap's details, as JSON.</param>
    public sealed record RepairBoundsChange(string TableName, int RunNumber, DateTime StampMin, DateTime? KeyMin, DateTime? StampMax, DateTime? KeyMax, string GapDetail);

    /// <summary>
    /// A table switched off at start-up: its unfinished runs abandoned, which releases their holds, the lowest key they
    /// hadn't read folded into its skipped key, so the export it gets once it's switched back on reads it, and its row
    /// disabled.
    /// </summary>
    /// <param name="TableName">The table.</param>
    /// <param name="AbandonedRunNumbers">Its unfinished runs, every one of them.</param>
    /// <param name="KeyNotRead">A partitioned table's lowest key that its exports and repairs hadn't read; null when it has
    /// none.</param>
    public sealed record TableSwitchOff(string TableName, IReadOnlyList<int> AbandonedRunNumbers, DateTime? KeyNotRead);

    /// <summary>
    /// A table switched back on at start-up: its skipped key cleared, which the run registered with it covers, and its row
    /// enabled.
    /// </summary>
    /// <param name="TableName">The table.</param>
    /// <param name="SkippedKeyMin">Its skipped key as read, which must still stand.</param>
    public sealed record TableSwitchOn(string TableName, DateTime? SkippedKeyMin);

    /// <summary>
    /// A run's key: its table and its number.
    /// </summary>
    /// <param name="TableName">Its table.</param>
    /// <param name="RunNumber">Its number.</param>
    public sealed record RunKey(string TableName, int RunNumber);

    /// <summary>
    /// What a registration consumes and changes beside the runs it inserts, all in their insert transaction: the purge
    /// summaries and writer gaps it deletes, each of which must still exist; the open writer-gap repairs whose bounds it
    /// changes, each of which must still be open; the switched-off tables' skipped keys it lowers, for what their
    /// repairs would have read, each of which must have its published-table row; the tables it switches, each of whose
    /// rows must hold the other switch, a switched-off table's runs still unfinished and a switched-on table's skipped
    /// key as read; the runs it replaces, each of which must still be unfinished; and the re-export request it records as
    /// the last registered, which mustn't be already.
    /// </summary>
    /// <param name="SummaryIds">The purge summaries.</param>
    /// <param name="WriterGapIds">The writer gaps.</param>
    /// <param name="BoundsChanges">The open repairs' new bounds.</param>
    /// <param name="SkippedKeys">The skipped keys, each lowered to its key unless it's lower already.</param>
    /// <param name="SwitchedOff">The tables switched off.</param>
    /// <param name="SwitchedOn">The tables switched back on.</param>
    /// <param name="ReexportRequestId">The re-export request whose runs the registration inserts; null for none.</param>
    public sealed record RunConsumption(IReadOnlyList<long> SummaryIds, IReadOnlyList<long> WriterGapIds, IReadOnlyList<RepairBoundsChange> BoundsChanges, IReadOnlyList<TableEffect> SkippedKeys, IReadOnlyList<TableSwitchOff> SwitchedOff, IReadOnlyList<TableSwitchOn> SwitchedOn, string? ReexportRequestId = null)
    {
        /// <summary>
        /// What a registration consumes and changes, lowering no skipped key and switching no table.
        /// </summary>
        public RunConsumption(IReadOnlyList<long> summaryIds, IReadOnlyList<long> writerGapIds, IReadOnlyList<RepairBoundsChange> boundsChanges)
            : this(summaryIds, writerGapIds, boundsChanges, [], [], [])
        {
        }

        /// <summary>
        /// What a registration consumes and changes, switching no table.
        /// </summary>
        public RunConsumption(IReadOnlyList<long> summaryIds, IReadOnlyList<long> writerGapIds, IReadOnlyList<RepairBoundsChange> boundsChanges, IReadOnlyList<TableEffect> skippedKeys)
            : this(summaryIds, writerGapIds, boundsChanges, skippedKeys, [], [])
        {
        }

        /// <summary>
        /// Nothing consumed, nothing changed.
        /// </summary>
        public static RunConsumption None { get; } = new([], [], [], [], [], []);

        /// <summary>
        /// The unfinished runs it abandons, each replaced by a run it inserts under a new number: after a restore from a
        /// backup, whose runs' chunks and parts may be published under names their numbers would use again. None by
        /// default.
        /// </summary>
        public IReadOnlyList<RunKey> Replaced { get; init; } = [];

        /// <summary>
        /// The writer statuses it deletes, each only while its heartbeat is the one read; one whose copy came back is
        /// left, without an error. None by default.
        /// </summary>
        public IReadOnlyList<WriterStatusKey> RemovedStatuses { get; init; } = [];

        /// <summary>
        /// Whether there's nothing to consume or change.
        /// </summary>
        public bool IsEmpty => SummaryIds.Count == 0 && WriterGapIds.Count == 0 && BoundsChanges.Count == 0 && SkippedKeys.Count == 0 && SwitchedOff.Count == 0 && SwitchedOn.Count == 0 && Replaced.Count == 0 && RemovedStatuses.Count == 0 && ReexportRequestId == null;

        /// <summary>
        /// Checks that each repair's new bounds are changed once, that none ends below its start, that each table's
        /// skipped key is lowered once, that each table is switched once, a switched-on one's key lowered by none, and
        /// that each replaced run is replaced once, of no table switched off.
        /// </summary>
        /// <exception cref="ArgumentException">One isn't.</exception>
        public void Validate()
        {
            ArgumentNullException.ThrowIfNull(SummaryIds);
            ArgumentNullException.ThrowIfNull(WriterGapIds);
            ArgumentNullException.ThrowIfNull(BoundsChanges);
            ArgumentNullException.ThrowIfNull(SkippedKeys);
            ArgumentNullException.ThrowIfNull(SwitchedOff);
            ArgumentNullException.ThrowIfNull(SwitchedOn);
            ArgumentNullException.ThrowIfNull(Replaced);
            ArgumentNullException.ThrowIfNull(RemovedStatuses);
            if (Replaced.GroupBy(run => run).FirstOrDefault(group => group.Count() > 1) is { } replacedTwice)
            {
                throw new ArgumentException($"A registration replaces run {replacedTwice.Key.RunNumber.ToString(CultureInfo.InvariantCulture)} of {replacedTwice.Key.TableName} more than once.");
            }
            if (Replaced.FirstOrDefault(run => SwitchedOff.Any(off => string.Equals(off.TableName, run.TableName, StringComparison.Ordinal))) is { } abandoned)
            {
                throw new ArgumentException($"A registration replaces run {abandoned.RunNumber.ToString(CultureInfo.InvariantCulture)} of {abandoned.TableName} and switches that table off.");
            }
            if (SkippedKeys.GroupBy(key => key.TableName, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } lowered)
            {
                throw new ArgumentException($"A registration lowers {lowered.Key}'s skipped key more than once.");
            }
            if (SwitchedOff.Select(off => off.TableName).Concat(SwitchedOn.Select(on => on.TableName)).GroupBy(table => table, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } switched)
            {
                throw new ArgumentException($"A registration switches {switched.Key} more than once.");
            }
            if (SwitchedOn.FirstOrDefault(on => SkippedKeys.Any(key => string.Equals(key.TableName, on.TableName, StringComparison.Ordinal))) is { } both)
            {
                throw new ArgumentException($"A registration switches {both.TableName} on, which clears its skipped key, and lowers that key.");
            }
            if (BoundsChanges.GroupBy(change => (change.TableName, change.RunNumber)).FirstOrDefault(group => group.Count() > 1) is { } twice)
            {
                throw new ArgumentException($"A registration changes run {twice.Key.RunNumber.ToString(CultureInfo.InvariantCulture)} of {twice.Key.TableName}'s bounds more than once.");
            }
            if (BoundsChanges.FirstOrDefault(change => change.StampMax < change.StampMin || change.KeyMax < change.KeyMin) is { } inverted)
            {
                throw new ArgumentException($"Run {inverted.RunNumber.ToString(CultureInfo.InvariantCulture)} of {inverted.TableName} would end below its start.");
            }
        }
    }

    /// <summary>
    /// A run as a registration inserts it: registered, at its first chunk, with no rows written and nothing to resume
    /// after.
    /// </summary>
    /// <param name="Request">What it reads.</param>
    /// <param name="RunNumber">Its number, reserved in the marker.</param>
    /// <param name="Generation">The generation it's registered under.</param>
    /// <param name="PositionTag">Its tag.</param>
    public sealed record NewExportRun(RunRequest Request, int RunNumber, long Generation, long PositionTag);

    /// <summary>
    /// A stream's purge summaries that a first start's run covers: every one, or, from a cutoff, those whose keys start at
    /// or after it, and those with no keys.
    /// </summary>
    /// <param name="TableName">The stream's table.</param>
    /// <param name="ServiceId">The stream's service.</param>
    /// <param name="KeyFrom">The run's cutoff; null for every summary.</param>
    public sealed record PurgeCover(string TableName, string ServiceId, DateTime? KeyFrom);

    /// <summary>
    /// What a generation's start records in <c>gcap</c> once the marker carries it.
    /// </summary>
    /// <param name="Generation">The generation, which must be the pending one.</param>
    /// <param name="DestinationId">The marker's destination id.</param>
    /// <param name="SourceName">The source the generation publishes.</param>
    /// <param name="ClearFingerprintUtc">The clear fingerprint as read for the start.</param>
    /// <param name="LastAppliedLogNumber">The marker's log number.</param>
    /// <param name="Runs">The first start's runs, registered with the start.</param>
    /// <param name="Covers">The purge summaries those runs cover, dropped with the start.</param>
    /// <param name="Switches">Each table's switch, given to its published-table row if it has one, with the time of a
    /// change; a switched-on table's skipped key is cleared, since its run, when it needs one, reads from the key.</param>
    public sealed record GenerationStartRecord(long Generation, Guid DestinationId, string SourceName, DateTime? ClearFingerprintUtc, long LastAppliedLogNumber, IReadOnlyList<NewExportRun> Runs, IReadOnlyList<PurgeCover> Covers, IReadOnlyDictionary<string, bool> Switches)
    {
        /// <summary>
        /// The switched-off tables' skipped keys, each lowered, after the switches, to where the unfinished runs the
        /// start abandons hadn't read, unless it's lower already; each table must have its published-table row. None by
        /// default.
        /// </summary>
        public IReadOnlyList<TableEffect> SkippedKeys { get; init; } = [];

        /// <summary>
        /// What a generation's start records, switching no table.
        /// </summary>
        public GenerationStartRecord(long generation, Guid destinationId, string sourceName, DateTime? clearFingerprintUtc, long lastAppliedLogNumber, IReadOnlyList<NewExportRun> runs, IReadOnlyList<PurgeCover> covers)
            : this(generation, destinationId, sourceName, clearFingerprintUtc, lastAppliedLogNumber, runs, covers, new Dictionary<string, bool>())
        {
        }
    }
}
