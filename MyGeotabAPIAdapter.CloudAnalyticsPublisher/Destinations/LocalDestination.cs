using NLog;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// A folder on a local disk or a network share, supported for production.
    /// <list type="bullet">
    /// <item>A file is copied into a temporary name of its own under <c>_publisher/tmp/</c> (random, created exclusively,
    /// so no temporary file is ever reopened), its bytes checked against its checksums on the way, flushed to disk and
    /// closed; then given its final name without replacing anything (<see cref="ILocalFileSystem"/>: a write-through move
    /// on Windows, <c>link()</c> then the temporary name removed and the directory flushed on Linux and macOS). Every
    /// directory created on the way is flushed too, all before the file counts as published. A
    /// final name only ever comes from those calls, so one that exists is a complete file; it's hashed for the
    /// comparison.</item>
    /// <item>The marker is swapped under an exclusive lock on <c>_publisher/marker.lock</c>, held through an open handle,
    /// so the operating system releases it if the process dies: read <c>marker.json</c>, compare its version (the SHA-256
    /// of its bytes), write <c>marker.json.tmp</c>, flush, rename it over the marker (write-through on Windows), flush
    /// the folder, release.</item>
    /// <item>The probe creates the root's folders as needed and checks, in <c>_publisher/tmp/</c>, that a publish onto a
    /// free name works and one onto a taken name is refused: a file system that refuses hard links, or that replaces,
    /// can't keep write-once names.</item>
    /// <item>The temporary files a crash left are deleted at start-up, never a final name. One left between
    /// <c>link()</c> and the removal of its temporary name is a second name for a published file, and deleting that name
    /// leaves the file as it is. Only the names the publisher gives its temporary files are deleted, and a link (a
    /// junction or symbolic link) at <c>_publisher</c> or <c>_publisher/tmp/</c> is refused, by the probe and the
    /// sweep alike, so nothing outside the root is ever deleted.</item>
    /// </list>
    /// </summary>
    public sealed class LocalDestination : IDestination
    {
        /// <summary>
        /// How long a swap waits for the marker's lock before it fails as transient: the publisher's lock timeout.
        /// </summary>
        public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

        static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);
        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// The names the publisher gives its temporary files: a publish's (32 hex digits) and the probe's three.
        /// </summary>
        static readonly Regex TemporaryFileName = new(@"^(?:[0-9a-f]{32}|probe-[0-9a-f]{16}-(?:1|2|published))\.tmp\z", RegexOptions.CultureInvariant);

        const string TemporaryFolderName = "tmp";
        const string MarkerFileName = "marker.json";
        const string MarkerTemporaryFileName = "marker.json.tmp";
        const string LockFileName = "marker.lock";
        const int CopyBufferBytes = 1 << 20;

        readonly ILocalFileSystem fileSystem;
        readonly TimeProvider timeProvider;
        readonly TimeSpan lockTimeout;
        readonly string root;
        readonly string controlFolder;
        readonly string temporaryFolder;
        readonly string markerPath;
        readonly string markerTemporaryPath;
        readonly string lockPath;

        /// <summary>
        /// Initializes a new instance of the <see cref="LocalDestination"/> class.
        /// </summary>
        /// <param name="rootPath">The folder files are published to: a full path.</param>
        /// <param name="fileSystem">The platform's calls (<see cref="LocalFileSystems.ForCurrentPlatform"/>).</param>
        /// <param name="timeProvider">The clock, for the lock's wait.</param>
        /// <param name="lockTimeout">How long a swap waits for the lock; <see cref="DefaultLockTimeout"/> unless a test
        /// shortens it.</param>
        public LocalDestination(string rootPath, ILocalFileSystem fileSystem, TimeProvider timeProvider, TimeSpan? lockTimeout = null)
        {
            if (Path.IsPathFullyQualified(rootPath) == false)
            {
                throw new ArgumentException($"The local destination's root must be a full path, not '{rootPath}'.", nameof(rootPath));
            }
            this.fileSystem = fileSystem;
            this.timeProvider = timeProvider;
            this.lockTimeout = lockTimeout ?? DefaultLockTimeout;
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            controlFolder = Path.Combine(root, DestinationPaths.ControlFolder);
            temporaryFolder = Path.Combine(controlFolder, TemporaryFolderName);
            markerPath = Path.Combine(controlFolder, MarkerFileName);
            markerTemporaryPath = Path.Combine(controlFolder, MarkerTemporaryFileName);
            lockPath = Path.Combine(controlFolder, LockFileName);
        }

        /// <inheritdoc/>
        public string Description => $"local folder {root}";

        /// <inheritdoc/>
        public Task ProbeAsync(CancellationToken cancellationToken) => Task.Run(async () =>
        {
            try
            {
                RefuseLinks();
                EnsureDirectory(temporaryFolder);
                await ProbePublishingAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new DestinationException($"Preparing the folder {root} and its {DestinationPaths.ControlFolder}/{TemporaryFolderName}/ failed: {exception.Message}", isPermanent: true, exception);
            }
            await using (await AcquireLockAsync(cancellationToken))
            {
            }
        }, cancellationToken);

        /// <inheritdoc/>
        public Task<MarkerState?> ReadMarkerAsync(CancellationToken cancellationToken) => Task.Run(() =>
        {
            var content = Guard("Reading the marker", markerPath, () => TryReadAllBytes(markerPath));
            return content == null ? null : new MarkerState(content, MarkerVersion(content));
        }, cancellationToken);

        /// <inheritdoc/>
        public Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => Task.Run(async () =>
        {
            var bytes = content.ToArray();
            await using (await AcquireLockAsync(cancellationToken))
            {
                return Guard("Creating the marker", markerPath, () =>
                {
                    if (File.Exists(markerPath))
                    {
                        throw new MarkerConflictException($"The marker {markerPath} exists already, so it can't be created.");
                    }
                    WriteMarkerTemporaryFile(bytes);
                    if (PublishNoReplace(markerTemporaryPath, markerPath) == false)
                    {
                        fileSystem.DeleteFile(markerTemporaryPath);
                        throw new MarkerConflictException($"The marker {markerPath} exists already, so it can't be created.");
                    }
                    return MarkerVersion(bytes);
                });
            }
        }, cancellationToken);

        /// <inheritdoc/>
        public Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken) => Task.Run(async () =>
        {
            var bytes = content.ToArray();
            await using (await AcquireLockAsync(cancellationToken))
            {
                return Guard("Replacing the marker", markerPath, () =>
                {
                    var current = TryReadAllBytes(markerPath) ?? throw new MarkerConflictException($"The marker {markerPath} doesn't exist, so it can't be replaced from version {expectedVersion}.");
                    var currentVersion = MarkerVersion(current);
                    if (string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal) == false)
                    {
                        throw new MarkerConflictException($"The marker {markerPath} is at version {currentVersion}, not {expectedVersion}, so it wasn't replaced.");
                    }
                    WriteMarkerTemporaryFile(bytes);
                    fileSystem.ReplaceWriteThrough(markerTemporaryPath, markerPath);
                    if (fileSystem.PublishesWithHardLinks)
                    {
                        fileSystem.FlushDirectory(controlFolder);
                    }
                    return MarkerVersion(bytes);
                });
            }
        }, cancellationToken);

        /// <inheritdoc/>
        public Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken)
        {
            var finalPath = FinalPath(path);
            return Task.Run(() => Guard("Looking up", finalPath, () =>
            {
                var hashed = TryHash(finalPath, cancellationToken);
                return hashed == null ? DestinationFileState.Absent : DestinationFileState.Complete(hashed.Value.Checksum, hashed.Value.SizeBytes);
            }), cancellationToken);
        }

        /// <summary>
        /// Looks the file up: a final name appears only through a move or a link of a complete file, which is all a
        /// consumer of the folder sees, so there's nothing to raise again.
        /// </summary>
        public Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken) => GetFileAsync(path, cancellationToken);

        /// <inheritdoc/>
        public Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            var finalPath = FinalPath(path);
            return Task.Run(() =>
            {
                checksums.CheckSizeOf(localFile);
                return Guard("Publishing", finalPath, () => Publish(finalPath, localFile, checksums, cancellationToken));
            }, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => Task.Run(async () =>
        {
            Guard("Checking the folders of", temporaryFolder, RefuseLinks);
            var deleted = 0;
            if (Directory.Exists(temporaryFolder))
            {
                var others = 0;
                foreach (var file in Directory.EnumerateFiles(temporaryFolder))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TemporaryFileName.IsMatch(Path.GetFileName(file)) == false)
                    {
                        others++;
                        continue;
                    }
                    Guard("Deleting the temporary file", file, () => fileSystem.DeleteFile(file));
                    deleted++;
                }
                if (others > 0)
                {
                    logger.Debug($"Left {others.ToString(CultureInfo.InvariantCulture)} file(s) in {temporaryFolder}: their names aren't ones the publisher gives its temporary files.");
                }
            }
            if (File.Exists(markerTemporaryPath))
            {
                await using (await AcquireLockAsync(cancellationToken))
                {
                    if (File.Exists(markerTemporaryPath))
                    {
                        Guard("Deleting the temporary file", markerTemporaryPath, () => fileSystem.DeleteFile(markerTemporaryPath));
                        deleted++;
                    }
                }
            }
            return deleted;
        }, cancellationToken);

        /// <summary>
        /// The SHA-256 of the marker's bytes, its version on this destination.
        /// </summary>
        internal static string MarkerVersion(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

        CreateFileResult Publish(string finalPath, string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            EnsureDirectory(temporaryFolder);
            EnsureDirectory(Path.GetDirectoryName(finalPath)!);
            var temporaryPath = CopyToTemporaryFile(localFile, checksums, cancellationToken);
            try
            {
                if (PublishNoReplace(temporaryPath, finalPath))
                {
                    return CreateFileResult.Created;
                }
            }
            catch
            {
                DeleteQuietly(temporaryPath);
                throw;
            }
            fileSystem.DeleteFile(temporaryPath);
            if (fileSystem.PublishesWithHardLinks)
            {
                // An earlier attempt may have linked the name and failed before its flush.
                fileSystem.FlushDirectory(Path.GetDirectoryName(finalPath)!);
            }
            return CreateFileResult.AlreadyExists(TryHash(finalPath, cancellationToken)?.Checksum);
        }

        string FinalPath(string path)
        {
            DestinationPaths.ValidateFilePath(path);
            return Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>
        /// Gives <paramref name="temporaryPath"/> the name <paramref name="finalPath"/> unless it's taken, durably.
        /// Returns false, leaving the temporary file, when the name is taken.
        /// </summary>
        bool PublishNoReplace(string temporaryPath, string finalPath)
        {
            if (fileSystem.PublishesWithHardLinks == false)
            {
                return fileSystem.TryMoveWriteThrough(temporaryPath, finalPath);
            }
            if (fileSystem.TryLink(temporaryPath, finalPath) == false)
            {
                return false;
            }
            fileSystem.DeleteFile(temporaryPath);
            fileSystem.FlushDirectory(Path.GetDirectoryName(finalPath)!);
            return true;
        }

        /// <summary>
        /// Copies the local file into a new temporary file, hashing it on the way, and flushes it to disk. Throws
        /// <see cref="LocalFileChangedException"/>, leaving no temporary file, when the bytes don't match.
        /// </summary>
        string CopyToTemporaryFile(string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            var temporaryPath = Path.Combine(temporaryFolder, $"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}.tmp");
            long copied = 0;
            byte[] sha256;
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var source = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes, FileOptions.SequentialScan))
                using (var target = fileSystem.CreateNew(temporaryPath))
                {
                    var buffer = new byte[CopyBufferBytes];
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, read);
                        target.Write(buffer, 0, read);
                        copied += read;
                    }
                    fileSystem.FlushFile(target);
                }
                sha256 = hash.GetHashAndReset();
            }
            catch
            {
                DeleteQuietly(temporaryPath);
                throw;
            }
            var sha256Hex = Convert.ToHexStringLower(sha256);
            if (copied != checksums.SizeBytes || string.Equals(sha256Hex, checksums.Sha256, StringComparison.Ordinal) == false)
            {
                DeleteQuietly(temporaryPath);
                throw new LocalFileChangedException($"The built file {localFile} holds {copied} bytes with SHA-256 {sha256Hex}, not the {checksums.SizeBytes} bytes with SHA-256 {checksums.Sha256} recorded for it; nothing was published.");
            }
            return temporaryPath;
        }

        void WriteMarkerTemporaryFile(byte[] content)
        {
            DeleteQuietly(markerTemporaryPath);
            using var stream = fileSystem.CreateNew(markerTemporaryPath);
            stream.Write(content, 0, content.Length);
            fileSystem.FlushFile(stream);
        }

        /// <summary>
        /// Refuses a link (a junction or symbolic link) at <c>_publisher</c> or <c>_publisher/tmp/</c>: the publisher writes
        /// and deletes its temporary files there, so each must be a real folder under the root. The root itself may be a
        /// link.
        /// </summary>
        void RefuseLinks()
        {
            foreach (var folder in new[] { controlFolder, temporaryFolder })
            {
                var info = new DirectoryInfo(folder);
                if (info.LinkTarget != null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                {
                    throw new DestinationException($"{folder} is a link (a junction or symbolic link). The publisher writes and deletes its temporary files there, so it must be a real folder under the root; replace it with one.", isPermanent: true);
                }
            }
        }

        /// <summary>
        /// Creates <paramref name="directory"/> and any missing parent, one level at a time, flushing each new
        /// directory's parent before anything goes in it.
        /// </summary>
        void EnsureDirectory(string directory)
        {
            if (Directory.Exists(directory))
            {
                return;
            }
            var missing = new Stack<string>();
            for (var current = directory; current != null && Directory.Exists(current) == false; current = Path.GetDirectoryName(current))
            {
                missing.Push(current);
            }
            while (missing.Count > 0)
            {
                var next = missing.Pop();
                fileSystem.CreateDirectory(next);
                if (Path.GetDirectoryName(next) is { } parent)
                {
                    fileSystem.FlushDirectory(parent);
                }
            }
        }

        async Task ProbePublishingAsync(CancellationToken cancellationToken)
        {
            var probe = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var first = Path.Combine(temporaryFolder, $"probe-{probe}-1.tmp");
            var second = Path.Combine(temporaryFolder, $"probe-{probe}-2.tmp");
            var published = Path.Combine(temporaryFolder, $"probe-{probe}-published.tmp");
            try
            {
                WriteProbeFile(first, "first");
                WriteProbeFile(second, "second");
                bool firstPublished;
                bool secondPublished;
                try
                {
                    firstPublished = PublishNoReplace(first, published);
                    secondPublished = PublishNoReplace(second, published);
                }
                catch (IOException exception)
                {
                    throw new DestinationException($"The local destination's file system at {root} can't publish a file without risk of replacing one: {exception.Message} On Linux and macOS it must support hard links, as a local disk, an SMB share on a Windows server or NFS version 3 or later does.", isPermanent: true, exception);
                }
                if (firstPublished == false)
                {
                    throw new DestinationException($"The local destination's probe at {root} couldn't publish a file onto a free name in {temporaryFolder}.", isPermanent: true);
                }
                var survivor = await File.ReadAllTextAsync(published, cancellationToken);
                if (secondPublished || survivor != "first")
                {
                    throw new DestinationException($"The local destination's file system at {root} replaced a published name when another file was published onto it, so it can't keep names write-once. Use a local disk or a share that refuses to replace (an SMB share, or NFS version 3 or later); never a bucket mounted as a folder.", isPermanent: true);
                }
            }
            finally
            {
                DeleteQuietly(first);
                DeleteQuietly(second);
                DeleteQuietly(published);
            }
        }

        void WriteProbeFile(string path, string content)
        {
            using var stream = fileSystem.CreateNew(path);
            var bytes = System.Text.Encoding.ASCII.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
            fileSystem.FlushFile(stream);
        }

        /// <summary>
        /// Takes the marker's lock: an exclusive handle on <c>marker.lock</c>, retried while another process holds it,
        /// for up to the lock timeout.
        /// </summary>
        async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
        {
            Guard("Creating the folder of", lockPath, () => EnsureDirectory(controlFolder));
            var started = timeProvider.GetTimestamp();
            while (true)
            {
                try
                {
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException exception) when (IsHeldElsewhere(exception))
                {
                    // A sharing violation on Windows; flock's EWOULDBLOCK on Linux and macOS.
                    if (timeProvider.GetElapsedTime(started) >= lockTimeout)
                    {
                        throw new DestinationException($"The marker's lock {lockPath} has been held elsewhere for {lockTimeout.TotalSeconds} seconds: {exception.Message}", isPermanent: false, exception);
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    throw new DestinationException($"Opening the marker's lock {lockPath} on the local destination failed: {exception.Message}", isPermanent: exception is UnauthorizedAccessException, exception);
                }
                await Task.Delay(LockRetryDelay, timeProvider, cancellationToken);
            }
        }

        static bool IsHeldElsewhere(IOException exception) => exception is not FileNotFoundException && exception is not DirectoryNotFoundException && exception is not PathTooLongException;

        static byte[]? TryReadAllBytes(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                return memory.ToArray();
            }
            catch (Exception exception) when (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                return null;
            }
        }

        static (StoredChecksum Checksum, long SizeBytes)? TryHash(string path, CancellationToken cancellationToken)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyBufferBytes, FileOptions.SequentialScan);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[CopyBufferBytes];
                long size = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                    size += read;
                }
                return (StoredChecksum.FromBytes(ChecksumAlgorithm.Sha256, hash.GetHashAndReset()), size);
            }
            catch (Exception exception) when (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                return null;
            }
        }

        void DeleteQuietly(string path)
        {
            try
            {
                fileSystem.DeleteFile(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // A leftover temporary file is swept at the next start.
            }
        }

        /// <summary>
        /// Runs a file operation, turning the file system's failures into a transient <see cref="DestinationException"/>
        /// that names it, so they're never taken for the working directory's.
        /// </summary>
        static T Guard<T>(string what, string path, Func<T> operation)
        {
            try
            {
                return operation();
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new DestinationException($"{what} {path} on the local destination failed: {exception.Message}", isPermanent: exception is UnauthorizedAccessException, exception);
            }
        }

        static void Guard(string what, string path, Action operation) => Guard(what, path, () =>
        {
            operation();
            return true;
        });
    }
}
