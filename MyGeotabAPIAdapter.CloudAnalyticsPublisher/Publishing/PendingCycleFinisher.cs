using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Builds a recorded data file again, when its local copy is lost or torn and its name is free.
    /// </summary>
    public interface IPendingFileRebuilder
    {
        /// <summary>
        /// Builds <paramref name="file"/> of <paramref name="cycle"/> again, from what its row holds alone, into
        /// <paramref name="localPath"/>.
        /// </summary>
        Task<BuiltFile> RebuildAsync(PendingCycleRow cycle, PendingFileRow file, string localPath, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Where the finisher finds a cycle's local copies, and how many files it uploads at once.
    /// </summary>
    public sealed record CycleFinishSettings(string WorkingDirectory, int UploadParallelism)
    {
        /// <summary>
        /// Four uploads at once.
        /// </summary>
        public const int DefaultUploadParallelism = 4;
    }

    /// <summary>
    /// Finishes a recorded cycle: everything after its step 1, for a cycle just recorded, a retry and a restart alike. It
    /// reads the marker and the pending rows, then resumes at the first unfinished step, deciding by what it reads, never
    /// by what it remembers doing: an in-process retry after a lost response is the same situation as a restart after a
    /// crash, and every destination call is safe to repeat.
    /// <list type="number">
    /// <item>The announcement, unless the marker announces the cycle already or carries it.</item>
    /// <item>Each data file still recorded, up to four at once: an intact local copy is created if its name is absent; a
    /// missing or changed one is looked up through the announcement, and rebuilt from its read bounds if the name is
    /// free. A name holding the file's checksum counts as written; one holding other content stops the publisher. A
    /// cycle that the adapter's clear left isn't rebuilt from the tables the clear emptied: such a file is dropped.</item>
    /// <item>The log, generated again from the stored rows, so it describes the files as published, and a dropped file as
    /// a <c>gap</c>: its row is updated only when its bytes changed and its name is free. That update is a drop's durable
    /// record; a restart before it finds the same files missing, and drops the same ones.</item>
    /// <item>The marker swap that carries the cycle.</item>
    /// <item>The progress, in one transaction.</item>
    /// <item>The purge of every stream's consumed manifest rows.</item>
    /// </list>
    /// </summary>
    public sealed class PendingCycleFinisher : IPendingCycleFinisher
    {
        /// <summary>
        /// The <c>gap</c> event's reason for a file of a cycle the adapter's clear left, which neither the destination nor
        /// the working directory held: the clear deleted its rows before they were published.
        /// </summary>
        public const string ClearedGapReason = "cleared before publication";

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly IManifestStore manifest;
        readonly MarkerStore markers;
        readonly IDestination destination;
        readonly IPendingFileRebuilder rebuilder;
        readonly PublicationLogWriter logWriter;
        readonly PublishingIdentity identity;
        readonly CycleFinishSettings settings;
        readonly ICycleFaults faults;

        /// <summary>
        /// Initializes a new instance of the <see cref="PendingCycleFinisher"/> class.
        /// </summary>
        public PendingCycleFinisher(IPublisherStateStore state, IManifestStore manifest, MarkerStore markers, IDestination destination, IPendingFileRebuilder rebuilder, PublicationLogWriter logWriter, PublishingIdentity identity, CycleFinishSettings settings, ICycleFaults faults)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(manifest);
            ArgumentNullException.ThrowIfNull(markers);
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentNullException.ThrowIfNull(rebuilder);
            ArgumentNullException.ThrowIfNull(logWriter);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(faults);
            if (settings.UploadParallelism < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(settings), settings.UploadParallelism, "At least one upload at a time.");
            }
            this.state = state;
            this.manifest = manifest;
            this.markers = markers;
            this.destination = destination;
            this.rebuilder = rebuilder;
            this.logWriter = logWriter;
            this.identity = identity;
            this.settings = settings;
            this.faults = faults;
        }

        /// <inheritdoc/>
        public Task<MarkerRead> FinishAsync(PendingCycleRecord cycle, PendingCycleDisposition disposition, bool withoutEffects, MarkerRead marker, CancellationToken cancellationToken) =>
            FinishAsync(cycle, withoutEffects, marker, cancellationToken);

        /// <summary>
        /// Finishes <paramref name="pending"/> from wherever it stands.
        /// </summary>
        /// <param name="pending">The cycle and its files, as just read or recorded.</param>
        /// <param name="withoutEffects">A clear left it: its effects aren't applied, and a file it can't write is
        /// dropped.</param>
        /// <param name="marker">The marker as last read or written.</param>
        /// <param name="cancellationToken">Cancels the work; redoing it is safe.</param>
        /// <returns>The marker as the cycle leaves it.</returns>
        /// <exception cref="PublisherStopException">The marker changed under the cycle, or a name holds other content.</exception>
        public async Task<MarkerRead> FinishAsync(PendingCycleRecord pending, bool withoutEffects, MarkerRead marker, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pending);
            ArgumentNullException.ThrowIfNull(marker);
            var cycle = pending.Cycle;
            var effects = withoutEffects ? CycleEffects.None : CycleEffects.Parse(cycle.Effects);
            if (marker.Content.Generation != cycle.Generation || string.Equals(marker.Content.GenerationToken, cycle.GenerationToken, StringComparison.Ordinal) == false)
            {
                throw new InvalidOperationException($"Cycle {Describe(cycle.CycleNumber)} is generation {Describe(cycle.Generation)}'s, and the marker carries generation {Describe(marker.Content.Generation)}: the checks should have discarded it.");
            }
            if (marker.Content.CycleId != cycle.CycleId)
            {
                if (marker.Content.AnnouncedCycleId != cycle.CycleId)
                {
                    if (string.Equals(marker.StoreVersion, cycle.ExpectedMarkerVersion, StringComparison.Ordinal) == false)
                    {
                        throw new PublisherStopException($"The destination's marker changed after cycle {Describe(cycle.CycleNumber)} was recorded, before it was announced. Something else writes to this destination: make sure only one publisher, for one adapter database, publishes to it.");
                    }
                    marker = await markers.SwapAsync(marker, marker.Content with { AnnouncedCycleId = cycle.CycleId, AnnouncedLogNumber = cycle.LogNumber }, cancellationToken);
                    faults.Reached(FaultPoint.CycleAnnounced);
                }
                var files = await WriteFilesAsync(pending, withoutEffects, cancellationToken);
                marker = await markers.SwapAsync(marker, Carrying(marker.Content, cycle, effects, files), cancellationToken);
                faults.Reached(FaultPoint.MarkerSwapped);
            }
            await state.CompleteCycleAsync(cycle.CycleNumber, effects, cycle.LogNumber, cancellationToken);
            faults.Reached(FaultPoint.CycleApplied);
            DeleteCycleDirectory(cycle.CycleNumber);
            await PurgeAsync(cancellationToken);
            return marker;
        }

        /// <summary>
        /// Purges every stream's manifest rows at or below its cursor, in chunks: a cycle's, and any a crash left after
        /// its progress was saved.
        /// </summary>
        public async Task PurgeAsync(CancellationToken cancellationToken)
        {
            foreach (var progress in await state.ReadStreamProgressAsync(cancellationToken))
            {
                if (progress.LastConsumedId <= 0)
                {
                    continue;
                }
                int deleted;
                do
                {
                    deleted = await manifest.PurgeConsumedAsync(progress.TableName, progress.ServiceId, progress.LastConsumedId, ManifestStore.PurgeChunkSize, cancellationToken);
                    if (deleted > 0)
                    {
                        faults.Reached(FaultPoint.PurgeChunkDeleted);
                    }
                }
                while (deleted == ManifestStore.PurgeChunkSize);
            }
        }

        /// <summary>
        /// A cycle's publication log events: a <c>file</c> event per data file, in path order, at the time step 1 recorded
        /// the cycle, then its other events, then a <c>gap</c> event per dropped file of a cycle a clear left, in path
        /// order at the same time, with what its row says it held.
        /// </summary>
        public static IReadOnlyList<PublicationLogEvent> GetLogEvents(PendingCycleRow cycle, IEnumerable<PendingFileRow> files, IEnumerable<PendingFileRow>? dropped = null)
        {
            var logEvents = CycleLogEvents.Parse(cycle.LogEvents);
            var fileEvents = files.Where(file => file.Role == PendingFileRole.Data)
                .OrderBy(file => file.FilePath, StringComparer.Ordinal)
                .Select(file =>
                {
                    var table = file.TableName ?? throw new InvalidDataException($"Pending file {file.FilePath} has no table.");
                    var declaration = TableDeclarations.All.FirstOrDefault(candidate => string.Equals(candidate.TableName, table, StringComparison.Ordinal))
                        ?? throw new InvalidDataException($"Pending file {file.FilePath} is of {table}, which this release doesn't publish.");
                    var kind = file.Kind ?? throw new InvalidDataException($"Pending file {file.FilePath} has no kind.");
                    return CycleLogEvents.FileEvent(logEvents.RecordedUtc, table, kind, declaration.SchemaVersion, file.FilePath, file.PositionFirst, file.PositionLast, file.RecordCount, file.KeyFrom, file.KeyTo);
                });
            var gaps = (dropped ?? []).OrderBy(file => file.FilePath, StringComparer.Ordinal).Select(file => DroppedGap(logEvents.RecordedUtc, file));
            return [.. logEvents.WithFileEvents(fileEvents), .. gaps];
        }

        // A dropped file's gap: its table, positions, rows and keys, and its path and kind in the detail.
        static PublicationLogEvent DroppedGap(DateTime recordedUtc, PendingFileRow file)
        {
            var table = file.TableName ?? throw new InvalidDataException($"Pending file {file.FilePath} has no table.");
            var kind = file.Kind ?? throw new InvalidDataException($"Pending file {file.FilePath} has no kind.");
            var detail = StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("file_path", file.FilePath);
                writer.WriteString("kind", kind.ToOutputName());
                writer.WriteEndObject();
            });
            return new PublicationLogEvent(PublicationLogEventType.Gap, recordedUtc, TableName: table, PositionFirst: file.PositionFirst, PositionLast: file.PositionLast, RowCount: file.RecordCount, KeyFrom: file.KeyFrom, KeyTo: file.KeyTo, Reason: ClearedGapReason, Detail: detail);
        }

        // Steps 2 and 3. Returns the data files as written, which leaves out a clear's dropped files.
        async Task<IReadOnlyList<PendingFileRow>> WriteFilesAsync(PendingCycleRecord pending, bool withoutEffects, CancellationToken cancellationToken)
        {
            var cycle = pending.Cycle;
            var dataFiles = pending.Files.Where(file => file.Role == PendingFileRole.Data).ToList();
            var written = new PendingFileRow?[dataFiles.Count];
            var options = new ParallelOptions { MaxDegreeOfParallelism = settings.UploadParallelism, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, dataFiles.Count), options, async (index, token) =>
            {
                written[index] = dataFiles[index].State == PendingFileState.Written ? dataFiles[index] : await WriteDataFileAsync(cycle, dataFiles[index], withoutEffects, token);
            });
            var kept = written.OfType<PendingFileRow>().ToList();
            var dropped = dataFiles.Where((file, index) => written[index] == null).ToList();
            var log = pending.Files.Single(file => file.Role == PendingFileRole.Log);
            if (log.State == PendingFileState.Recorded)
            {
                await WriteLogAsync(cycle, log, kept, dropped, cancellationToken);
            }
            return kept;
        }

        // The file as written; null for a file of a cycle a clear left that can't be, which is dropped.
        async Task<PendingFileRow?> WriteDataFileAsync(PendingCycleRow cycle, PendingFileRow file, bool withoutEffects, CancellationToken cancellationToken)
        {
            var localPath = LocalCopies.LocalPath(settings.WorkingDirectory, cycle.CycleNumber, file.FilePath);
            var checksums = LocalCopies.Checksums(file);
            if (await LocalCopies.IsIntactAsync(localPath, checksums, cancellationToken))
            {
                try
                {
                    await CreateAsync(file, localPath, checksums, FaultPoint.DataFileUploaded, cancellationToken);
                    await MarkWrittenAsync(file, FaultPoint.DataFileMarkedWritten, cancellationToken);
                    return file;
                }
                catch (LocalFileChangedException)
                {
                    // Changed since it was measured: the destination says whether an earlier attempt published it.
                }
            }
            var found = await destination.AnnounceFileAsync(file.FilePath, checksums, cancellationToken);
            if (found.Holds(checksums))
            {
                await MarkWrittenAsync(file, FaultPoint.DataFileMarkedWritten, cancellationToken);
                return file;
            }
            if (found.Status == DestinationFileStatus.Complete)
            {
                throw OtherContent(file.FilePath);
            }
            if (withoutEffects)
            {
                logger.Warn($"Dropping {file.FilePath} of cycle {Describe(cycle.CycleNumber)}, which the adapter's clear left pending: it has no intact local copy and isn't at the destination, and the clear deleted its {Describe(file.RecordCount)} row(s) before they were published. The cycle's log reports them as a gap ('{ClearedGapReason}').");
                return null;
            }

            logger.Warn($"{file.FilePath} has no intact local copy and isn't at the destination: building it again from its read bounds.");
            var built = await rebuilder.RebuildAsync(cycle, file, localPath, cancellationToken);
            var rebuilt = file with { RecordCount = built.RowCount, ByteSize = built.SizeBytes, Sha256 = built.Sha256, Md5 = built.Md5, KeyFrom = built.KeyFrom, KeyTo = built.KeyTo };
            if (rebuilt.RecordCount != file.RecordCount)
            {
                logger.Warn($"{file.FilePath} was built again with {Describe(rebuilt.RecordCount)} row(s), where its first build had {Describe(file.RecordCount)}.");
            }
            await state.UpdateRebuiltFileAsync(rebuilt, cancellationToken);
            faults.Reached(FaultPoint.RebuiltFileRecorded);
            await CreateAsync(rebuilt, localPath, LocalCopies.Checksums(rebuilt), FaultPoint.DataFileUploaded, cancellationToken);
            await MarkWrittenAsync(rebuilt, FaultPoint.DataFileMarkedWritten, cancellationToken);
            return rebuilt;
        }

        // The log, always generated again from the stored rows: the same bytes as step 1's when nothing was rebuilt or
        // dropped, and a log that describes the rebuilt files and the dropped ones when something was, whichever attempt
        // rebuilt or dropped them.
        async Task WriteLogAsync(PendingCycleRow cycle, PendingFileRow log, IReadOnlyList<PendingFileRow> dataFiles, IReadOnlyList<PendingFileRow> dropped, CancellationToken cancellationToken)
        {
            var localPath = LocalCopies.LocalPath(settings.WorkingDirectory, cycle.CycleNumber, log.FilePath);
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            var generated = logWriter.Write(localPath, identity.LogIdentity(cycle.Generation, cycle.GenerationToken), cycle.LogNumber, GetLogEvents(cycle, dataFiles, dropped));
            var recorded = LocalCopies.Checksums(log);
            var fresh = LocalCopies.Checksums(generated);
            if (fresh != recorded)
            {
                // The row describes another log: an earlier attempt may have published that one; if the name is free, the
                // row takes this one before it's written.
                var found = await destination.AnnounceFileAsync(log.FilePath, recorded, cancellationToken);
                if (found.Holds(recorded))
                {
                    await MarkWrittenAsync(log, FaultPoint.LogMarkedWritten, cancellationToken);
                    return;
                }
                if (found.Status == DestinationFileStatus.Complete)
                {
                    throw OtherContent(log.FilePath);
                }
                log = log with { RecordCount = generated.RowCount, ByteSize = generated.SizeBytes, Sha256 = generated.Sha256, Md5 = generated.Md5 };
                await state.UpdateRebuiltFileAsync(log, cancellationToken);
                faults.Reached(FaultPoint.LogRegeneratedRecorded);
            }
            await CreateAsync(log, localPath, fresh, FaultPoint.LogUploaded, cancellationToken);
            await MarkWrittenAsync(log, FaultPoint.LogMarkedWritten, cancellationToken);
        }

        async Task CreateAsync(PendingFileRow file, string localPath, FileChecksums checksums, FaultPoint uploaded, CancellationToken cancellationToken)
        {
            var created = await destination.CreateFileIfAbsentAsync(file.FilePath, localPath, checksums, cancellationToken);
            if (created.HoldsFile(checksums) == false)
            {
                throw OtherContent(file.FilePath);
            }
            faults.Reached(uploaded);
        }

        async Task MarkWrittenAsync(PendingFileRow file, FaultPoint marked, CancellationToken cancellationToken)
        {
            await state.MarkFileWrittenAsync(file.Id, cancellationToken);
            faults.Reached(marked);
        }

        // Step 4's content: the streams' positions, each streamed table's highest run tag, the highest position published,
        // the cycle's numbers and id, and no announcement.
        internal static MarkerContent Carrying(MarkerContent content, PendingCycleRow cycle, CycleEffects effects, IReadOnlyList<PendingFileRow> dataFiles)
        {
            var streams = new Dictionary<string, MarkerStream>(content.Streams, StringComparer.Ordinal);
            foreach (var effect in effects.Streams)
            {
                streams[effect.TableName] = new MarkerStream(effect.ServiceId, effect.LastConsumed);
            }
            // A streamed table's run files carry a manifest id as their tag; a class S snapshot's carry its run number,
            // which is no position, so it counts in neither.
            var positioned = dataFiles.Where(file => file.PositionLast.HasValue && (file.Kind == OutputKind.Stream || IsStreamed(file.TableName))).ToList();
            var runs = new Dictionary<string, MarkerRuns>(content.Runs, StringComparer.Ordinal);
            foreach (var table in positioned.Where(file => file.Kind != OutputKind.Stream).GroupBy(file => file.TableName!, StringComparer.Ordinal))
            {
                var tag = table.Max(file => file.PositionLast!.Value);
                var current = runs.GetValueOrDefault(table.Key)
                    ?? throw new InvalidOperationException($"Cycle {Describe(cycle.CycleNumber)} has run files of {table.Key}, whose run numbers the marker doesn't hold.");
                if (current.MaxTag is long held && held >= tag)
                {
                    continue;
                }
                // Of the runs with the tag, one that built no files this cycle read no manifest row.
                var fingerprint = effects.Runs
                    .Where(run => string.Equals(run.TableName, table.Key, StringComparison.Ordinal) && run.PositionTag == tag)
                    .Select(run => run.TagFingerprint)
                    .FirstOrDefault(found => found != null);
                runs[table.Key] = current with { MaxTag = tag, MaxTagFingerprint = fingerprint };
            }
            var maxPosition = positioned.Select(file => file.PositionLast!.Value).Append(content.MaxPosition ?? 0).Max();
            return content with
            {
                LogNumber = cycle.LogNumber,
                CycleNumber = cycle.CycleNumber,
                CycleId = cycle.CycleId,
                AnnouncedCycleId = null,
                AnnouncedLogNumber = null,
                Streams = streams,
                Runs = runs,
                MaxPosition = maxPosition > 0 ? maxPosition : content.MaxPosition,
            };
        }

        static bool IsStreamed(string? tableName) => GcapStreamCatalog.Streams.Any(stream => string.Equals(stream.TableName, tableName, StringComparison.Ordinal));

        void DeleteCycleDirectory(long cycleNumber)
        {
            var directory = LocalCopies.CycleDirectory(settings.WorkingDirectory, cycleNumber);
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                logger.Warn($"Couldn't delete the published cycle's working folder {directory}: {exception.Message} The next cycle's start deletes it.");
            }
        }

        static PublisherStopException OtherContent(string filePath) =>
            new($"The destination holds another file under {filePath}, a name this publisher recorded for its own. A published file is never overwritten: find what wrote it there, then restart the publisher.");

        static string Describe(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
