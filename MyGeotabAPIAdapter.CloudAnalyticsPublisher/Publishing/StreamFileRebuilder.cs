using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Builds a recorded data file again from the read bounds its row holds, under the same name: a stream file from its
    /// groups, a run's chunk from its explicit range.
    /// </summary>
    public sealed class StreamFileRebuilder : IPendingFileRebuilder
    {
        readonly StreamFileWriter writer;
        readonly RunChunkWriter runs;
        readonly PublishingIdentity identity;

        /// <summary>
        /// Initializes a new instance of the <see cref="StreamFileRebuilder"/> class.
        /// </summary>
        public StreamFileRebuilder(StreamFileWriter writer, RunChunkWriter runs, PublishingIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(runs);
            ArgumentNullException.ThrowIfNull(identity);
            this.writer = writer;
            this.runs = runs;
            this.identity = identity;
        }

        /// <inheritdoc/>
        public async Task<BuiltFile> RebuildAsync(PendingCycleRow cycle, PendingFileRow file, string localPath, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(cycle);
            ArgumentNullException.ThrowIfNull(file);
            if (file.ReadBounds == null || file.Kind is not (OutputKind.Stream or OutputKind.Export or OutputKind.Snapshot or OutputKind.Repair))
            {
                throw new NotSupportedException($"{file.FilePath} is a {file.Kind?.ToOutputName() ?? "log"} file, which this release doesn't build again from read bounds.");
            }
            var directory = Path.GetDirectoryName(localPath)!;
            // The cycle's folder is gone when the working directory went with its machine.
            Directory.CreateDirectory(directory);
            var settings = new StreamFileSettings(identity.PublisherVersion, identity.AdapterDatabaseVersion, identity.SourceEngine, identity.SourceName, cycle.Generation, cycle.GenerationToken, directory, 1);
            var (fileName, built) = file.Kind == OutputKind.Stream
                ? await RebuildStreamFileAsync(settings, file, cancellationToken)
                : await RebuildRunChunkAsync(settings, file, cancellationToken);
            if (string.Equals(fileName, Path.GetFileName(localPath), StringComparison.Ordinal) == false)
            {
                throw new InvalidOperationException($"{file.FilePath}'s bounds build {fileName}, not the file its row records.");
            }
            return built;
        }

        async Task<(string FileName, BuiltFile Built)> RebuildStreamFileAsync(StreamFileSettings settings, PendingFileRow file, CancellationToken cancellationToken)
        {
            var bounds = StreamReadBounds.Parse(file.ReadBounds!);
            var table = Declaration(file, bounds.TableName);
            var stream = GcapStreamCatalog.Streams.FirstOrDefault(candidate => string.Equals(candidate.TableName, bounds.TableName, StringComparison.Ordinal) && string.Equals(candidate.ServiceId, bounds.ServiceId, StringComparison.Ordinal))
                ?? throw new InvalidDataException($"{file.FilePath}'s bounds are {bounds.TableName}'s by {bounds.ServiceId}, a stream this release doesn't read.");
            var rebuilt = await writer.RebuildAsync(settings, table, stream, bounds, cancellationToken);
            return (rebuilt.FileName, rebuilt.Built);
        }

        async Task<(string FileName, BuiltFile Built)> RebuildRunChunkAsync(StreamFileSettings settings, PendingFileRow file, CancellationToken cancellationToken)
        {
            var bounds = RunReadBounds.Parse(file.ReadBounds!);
            if (bounds.Kind != file.Kind || bounds.RunNumber != file.RunNumber || string.Equals(bounds.TableName, file.TableName, StringComparison.Ordinal) == false)
            {
                throw new InvalidDataException($"{file.FilePath}'s bounds are {bounds.TableName}'s {bounds.Kind.ToOutputName()} run {bounds.RunNumber}, not the file's.");
            }
            var chunkNumber = (file.Kind == OutputKind.Snapshot ? file.PartNumber : file.ChunkNumber)
                ?? throw new InvalidDataException($"{file.FilePath} has no chunk or part number.");
            var tag = file.PositionFirst ?? throw new InvalidDataException($"{file.FilePath} has no tag.");
            var rebuilt = await runs.RebuildAsync(settings, Declaration(file, bounds.TableName), bounds, chunkNumber, tag, cancellationToken);
            return (rebuilt.FileName, rebuilt.Built);
        }

        static TableDeclaration Declaration(PendingFileRow file, string tableName) =>
            TableDeclarations.All.FirstOrDefault(candidate => string.Equals(candidate.TableName, tableName, StringComparison.Ordinal))
                ?? throw new InvalidDataException($"{file.FilePath}'s bounds are {tableName}'s, which this release doesn't publish.");
    }
}
