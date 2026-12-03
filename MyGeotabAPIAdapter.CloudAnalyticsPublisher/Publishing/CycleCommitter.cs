using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// A data file a cycle built, as its step 1 records it: its name, what it covers, its read bounds, and its local copy
    /// with its measurements.
    /// </summary>
    public sealed record CycleDataFile(
        string TableName,
        string FileName,
        OutputKind Kind,
        string? StreamServiceId,
        long? PositionFirst,
        long? PositionLast,
        int? RunNumber,
        int? ChunkNumber,
        int? PartNumber,
        string ReadBounds,
        BuiltFile Built)
    {
        /// <summary>
        /// A stream file.
        /// </summary>
        public static CycleDataFile FromStream(StreamFile file) =>
            new(file.Bounds.TableName, file.FileName, OutputKind.Stream, file.Bounds.ServiceId, file.FirstEntryId, file.LastEntryId, null, null, file.Part, file.Bounds.ToJson(), file.Built);

        /// <summary>
        /// A run's chunk: the run's tag twice, its number, and the chunk's number for an export or a repair, or its part
        /// for a snapshot.
        /// </summary>
        public static CycleDataFile FromRun(RunChunk chunk, ExportRunRow run)
        {
            ArgumentNullException.ThrowIfNull(chunk);
            ArgumentNullException.ThrowIfNull(run);
            if (chunk.Bounds.RunNumber != run.RunNumber || chunk.Bounds.Kind != run.Kind.ToOutputKind() || string.Equals(chunk.Bounds.TableName, run.TableName, StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"{chunk.FileName} is {chunk.Bounds.TableName}'s {chunk.Bounds.Kind.ToString().ToLowerInvariant()} run {chunk.Bounds.RunNumber}, not {run.TableName}'s {run.Kind.ToString().ToLowerInvariant()} run {run.RunNumber}.", nameof(chunk));
            }
            return new(run.TableName, chunk.FileName, run.Kind.ToOutputKind(), null, run.PositionTag, run.PositionTag, run.RunNumber,
                run.Kind == RunKind.Snapshot ? null : chunk.ChunkNumber, run.Kind == RunKind.Snapshot ? chunk.ChunkNumber : null, chunk.Bounds.ToJson(), chunk.Built);
        }
    }

    /// <summary>
    /// What a cycle built: the marker it started from, its data files, built in its folder, its effects, and its
    /// publication log's events other than files.
    /// </summary>
    public sealed record CycleBuild(MarkerRead Marker, IReadOnlyList<CycleDataFile> DataFiles, CycleEffects Effects, IReadOnlyList<PublicationLogEvent> Events)
    {
        /// <summary>The cycle's number: the marker's plus one.</summary>
        public long CycleNumber => Marker.Content.CycleNumber + 1;

        /// <summary>The cycle's log number: the marker's plus one.</summary>
        public long LogNumber => Marker.Content.LogNumber + 1;

        /// <summary>Whether the cycle has no file to publish and no event to record.</summary>
        public bool PublishesNothing => DataFiles.Count == 0 && Events.Count == 0;
    }

    /// <summary>
    /// Commits a built cycle. One that publishes nothing applies its effects, if any, in one transaction, its steps 1 and 5
    /// at once, and leaves the marker alone. Any other is recorded at step 1, with its files' paths in today's date folder,
    /// read now, and its log built from the same rows the finisher generates it from again; the finisher then does the
    /// rest.
    /// </summary>
    public sealed class CycleCommitter
    {
        readonly IPublisherStateStore state;
        readonly PendingCycleFinisher finisher;
        readonly PublicationLogWriter logWriter;
        readonly PublishingIdentity identity;
        readonly CycleFinishSettings settings;
        readonly ICycleFaults faults;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="CycleCommitter"/> class.
        /// </summary>
        public CycleCommitter(IPublisherStateStore state, PendingCycleFinisher finisher, PublicationLogWriter logWriter, PublishingIdentity identity, CycleFinishSettings settings, ICycleFaults faults, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(finisher);
            ArgumentNullException.ThrowIfNull(logWriter);
            ArgumentNullException.ThrowIfNull(identity);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(faults);
            ArgumentNullException.ThrowIfNull(timeProvider);
            this.state = state;
            this.finisher = finisher;
            this.logWriter = logWriter;
            this.identity = identity;
            this.settings = settings;
            this.faults = faults;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// Commits <paramref name="build"/>.
        /// </summary>
        /// <returns>The marker as the cycle leaves it.</returns>
        public async Task<MarkerRead> CommitAsync(CycleBuild build, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(build);
            if (build.PublishesNothing)
            {
                if (build.Effects.IsEmpty == false)
                {
                    await state.ApplyEffectsAsync(build.Effects, cancellationToken);
                    faults.Reached(FaultPoint.CycleAppliedWithoutFiles);
                }
                await finisher.PurgeAsync(cancellationToken);
                return build.Marker;
            }

            var marker = build.Marker;
            var now = timeProvider.GetUtcNow();
            var date = OutputNames.RecordedDate(now);
            var files = new List<PendingFileRow>();
            foreach (var file in build.DataFiles)
            {
                var path = OutputNames.DataFilePath(file.TableName, date, file.FileName);
                var expectedLocal = LocalCopies.LocalPath(settings.WorkingDirectory, build.CycleNumber, path);
                if (string.Equals(Path.GetFullPath(file.Built.Path), Path.GetFullPath(expectedLocal), StringComparison.Ordinal) == false)
                {
                    throw new InvalidOperationException($"{file.FileName} was built at {file.Built.Path}, not in cycle {build.CycleNumber}'s folder.");
                }
                files.Add(new PendingFileRow(0, build.CycleNumber, PendingFileRole.Data, path, file.TableName, file.Kind, file.StreamServiceId, file.PositionFirst, file.PositionLast,
                    file.RunNumber, file.ChunkNumber, file.PartNumber, file.Built.KeyFrom, file.Built.KeyTo, file.ReadBounds, file.Built.RowCount, file.Built.SizeBytes, file.Built.Sha256, file.Built.Md5, PendingFileState.Recorded));
            }
            var cycle = new PendingCycleRow(build.CycleNumber, Guid.NewGuid(), build.LogNumber, marker.Content.Generation, marker.Content.GenerationToken, marker.StoreVersion, build.Effects.ToJson(),
                new CycleLogEvents(now.UtcDateTime, build.Events).ToJson());
            var logPath = OutputNames.LogFilePath(date, OutputNames.LogFile(cycle.Generation, cycle.GenerationToken, cycle.LogNumber));
            var logLocal = LocalCopies.LocalPath(settings.WorkingDirectory, build.CycleNumber, logPath);
            Directory.CreateDirectory(Path.GetDirectoryName(logLocal)!);
            var log = logWriter.Write(logLocal, identity.LogIdentity(cycle.Generation, cycle.GenerationToken), cycle.LogNumber, PendingCycleFinisher.GetLogEvents(cycle, files));
            files.Add(new PendingFileRow(0, build.CycleNumber, PendingFileRole.Log, logPath, null, null, null, null, null, null, null, null, null, null, null, log.RowCount, log.SizeBytes, log.Sha256, log.Md5, PendingFileState.Recorded));

            var recorded = await state.RecordCycleAsync(cycle, files, cancellationToken);
            faults.Reached(FaultPoint.CycleRecorded);
            return await finisher.FinishAsync(new PendingCycleRecord(cycle, recorded), withoutEffects: false, marker, cancellationToken);
        }
    }
}
