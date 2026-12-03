using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// An Azure Data Lake Storage Gen2 file system, under an optional directory.
    /// <list type="bullet">
    /// <item>A file is written under a temporary name of its own in <c>_publisher/tmp/</c>, which no consumer's path
    /// covers, through the Data Lake API: a create with <c>If-None-Match: *</c>, appends of 8 MiB each with its MD5 (which
    /// the service verifies), and a flush setting the file's MD5 as its <c>Content-MD5</c>. The service stores that MD5
    /// without checking it, so the built file is hashed before the create, and the bytes sent are compared with its
    /// checksums before the flush.</item>
    /// <item>The temporary file is then renamed to its final name with <c>If-None-Match: *</c>. So the final name only
    /// ever holds a complete file, whatever a consumer lists and whenever a crash comes. A rename doesn't create the
    /// destination's folder: when it's missing, it's created and the rename tried once more.</item>
    /// <item>A closing flush at the final name, with no data, the MD5 and <c>If-Match</c> on the file's ETag, raises the
    /// <c>FlushWithClose</c> event that consumers' event modes act on; a rename raises none they act on. A close whose
    /// condition fails is read back and, still holding this file, sent again on the ETag read.</item>
    /// <item>A name that exists is read. Holding this file, it's closed again, since a crash may have come between its
    /// rename and its close; a second event is harmless, since both consumers take each path once. Holding anything
    /// else, it's reported with its <c>Content-MD5</c> and never written to. A copy of this file written through the Blob
    /// API can't be closed, so it's a permanent failure that says so.</item>
    /// <item>The marker goes through the Blob API: Put Blob with <c>If-None-Match: *</c> or <c>If-Match</c>, and a
    /// download; its version is its ETag. Every lookup goes to the Blob endpoint too. Only <c>BlobNotFound</c> means
    /// absent; a missing file system is an error.</item>
    /// <item>The probe creates <c>_publisher/tmp/</c> if it's absent (the credential, the account, the file system and
    /// the right to create), reads the marker's properties (the Blob endpoint), then tries a create, a rename and a
    /// delete in <c>_publisher/tmp/</c>, the rights a publish needs. Start-up deletes the temporary files a crash left
    /// there, and nothing else.</item>
    /// </list>
    /// </summary>
    public sealed class AdlsGen2Destination : IDestination
    {
        /// <summary>
        /// The size of one append.
        /// </summary>
        public const int AppendBytes = 8 * 1024 * 1024;

        /// <summary>
        /// The folder, under the root, of the files being written.
        /// </summary>
        public const string TemporaryFolder = DestinationPaths.ControlFolder + "/tmp";

        /// <summary>
        /// The ending of every temporary file's name: never <c>.parquet</c>, so an event filter on that suffix passes none.
        /// </summary>
        public const string TemporarySuffix = ".tmp";

        /// <summary>
        /// How many times a close is sent when its condition keeps failing.
        /// </summary>
        const int CloseAttempts = 3;

        const string RightsHint = " The publisher's identity needs the Storage Blob Data Contributor role on the file system, or ACLs granting read, write and execute along the directory.";
        const string BlobApiHint = " It was written through the Blob API, so it can't be closed to raise the event consumers act on; remove it to have it published again.";

        readonly string accountName;
        readonly DataLakeFileSystemClient fileSystem;
        readonly BlobContainerClient container;
        readonly string directory;

        /// <summary>
        /// Initializes a new instance of the <see cref="AdlsGen2Destination"/> class.
        /// </summary>
        /// <param name="accountName">The storage account's name, for messages.</param>
        /// <param name="fileSystem">The file system through the Data Lake endpoint.</param>
        /// <param name="container">The same file system through the Blob endpoint.</param>
        /// <param name="directory">The directory the root is; none for the file system's root.</param>
        public AdlsGen2Destination(string accountName, DataLakeFileSystemClient fileSystem, BlobContainerClient container, string? directory)
        {
            this.accountName = accountName;
            this.fileSystem = fileSystem;
            this.container = container;
            this.directory = DestinationPaths.NormalizePrefix(directory);
        }

        /// <summary>
        /// Builds the destination's clients: the Data Lake and Blob endpoints, the credential, and the SDKs' default
        /// retries (5, exponential from 0.8 seconds). Tests pass a transport that answers in memory and a shorter delay.
        /// </summary>
        public static AdlsGen2Destination Create(string accountName, Uri dfsEndpoint, Uri blobEndpoint, string fileSystemName, string? directory, TokenCredential credential, HttpPipelineTransport? transport = null, TimeSpan? retryDelay = null)
        {
            var fileSystem = new DataLakeServiceClient(dfsEndpoint, credential, Configure(new DataLakeClientOptions(), transport, retryDelay)).GetFileSystemClient(fileSystemName);
            var container = new BlobServiceClient(blobEndpoint, credential, Configure(new BlobClientOptions(), transport, retryDelay)).GetBlobContainerClient(fileSystemName);
            return new AdlsGen2Destination(accountName, fileSystem, container, directory);
        }

        /// <summary>
        /// The Blob endpoint that goes with a Data Lake endpoint: its host's <c>.dfs.</c> turned into <c>.blob.</c>, as
        /// the SDK derives it, sovereign clouds included.
        /// </summary>
        /// <exception cref="DestinationException">The host has no <c>.dfs.</c> to turn, so the Blob endpoint must be set.</exception>
        public static Uri BlobEndpointFor(Uri dfsEndpoint)
        {
            var host = dfsEndpoint.Host;
            var index = host.IndexOf(".dfs.", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                throw new DestinationException($"The Data Lake endpoint {dfsEndpoint} has no '.dfs.' in its host to derive the Blob endpoint from; set PublisherSettings:Destination:AdlsGen2:BlobEndpoint.", isPermanent: true);
            }
            return new UriBuilder(dfsEndpoint) { Host = string.Concat(host.AsSpan(0, index), ".blob.", host.AsSpan(index + 5)) }.Uri;
        }

        /// <inheritdoc/>
        public string Description => directory.Length == 0 ? $"ADLS Gen2 account {accountName}, file system {fileSystem.Name}" : $"ADLS Gen2 account {accountName}, file system {fileSystem.Name}, directory {directory}/";

        /// <inheritdoc/>
        public async Task ProbeAsync(CancellationToken cancellationToken)
        {
            var temporaryFolder = PathOf(TemporaryFolder);
            await CreateFolderIfAbsentAsync(temporaryFolder, cancellationToken);
            var marker = PathOf(DestinationPaths.MarkerPath);
            try
            {
                await container.GetBlobClient(marker).GetPropertiesAsync(cancellationToken: cancellationToken);
            }
            catch (RequestFailedException exception) when (IsBlobNotFound(exception))
            {
                // No marker yet: the Blob endpoint answered.
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Reading the properties of", marker, exception);
            }

            // The rights a publish needs, tried on a file of the probe's own. Its names are random, so a name found taken,
            // or a source found gone, can only be an SDK retry meeting the request its first try made.
            var name = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var probe = $"{temporaryFolder}/probe-{name}{TemporarySuffix}";
            var renamed = $"{temporaryFolder}/probe-{name}-renamed{TemporarySuffix}";
            await CreateOwnFileAsync(probe, "Creating the probe file", cancellationToken);
            try
            {
                await fileSystem.GetFileClient(probe).RenameAsync(renamed, destinationConditions: IfAbsent(), cancellationToken: cancellationToken);
            }
            catch (RequestFailedException exception) when (IsNameTaken(exception) || exception.Status == 404 && exception.ErrorCode == "SourcePathNotFound")
            {
                // Renamed by the first try.
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                await DeleteQuietlyAsync(probe, cancellationToken);
                throw Failed("Renaming the probe file", probe, exception);
            }
            try
            {
                await fileSystem.GetFileClient(renamed).DeleteIfExistsAsync(cancellationToken: cancellationToken);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Deleting the probe file", renamed, exception);
            }
        }

        /// <inheritdoc/>
        public async Task<MarkerState?> ReadMarkerAsync(CancellationToken cancellationToken)
        {
            var marker = PathOf(DestinationPaths.MarkerPath);
            try
            {
                var result = (await container.GetBlobClient(marker).DownloadContentAsync(cancellationToken)).Value;
                return new MarkerState(result.Content.ToArray(), result.Details.ETag.ToString());
            }
            catch (RequestFailedException exception) when (IsBlobNotFound(exception))
            {
                return null;
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Reading the marker", marker, exception);
            }
        }

        /// <inheritdoc/>
        public Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => PutMarkerAsync(content, expectedVersion: null, cancellationToken);

        /// <inheritdoc/>
        public Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken) => PutMarkerAsync(content, expectedVersion, cancellationToken);

        /// <inheritdoc/>
        public async Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken)
        {
            DestinationPaths.ValidateFilePath(path);
            return (await PropertiesAsync(PathOf(path), cancellationToken)).State ?? DestinationFileState.Absent;
        }

        /// <inheritdoc/>
        public async Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken)
        {
            DestinationPaths.ValidateFilePath(path);
            var target = PathOf(path);
            var (state, etag) = await PropertiesAsync(target, cancellationToken);
            if (state == null)
            {
                return DestinationFileState.Absent;
            }
            return state.Holds(checksums) ? await CloseAsync(target, etag, checksums, cancellationToken) : state;
        }

        /// <inheritdoc/>
        public async Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            DestinationPaths.ValidateFilePath(path);
            checksums.CheckSizeOf(localFile);
            if (checksums.SizeBytes == 0)
            {
                throw new ArgumentException($"The built file {localFile} is empty; the publisher's files never are, and an empty file at a final name is taken for another writer's.", nameof(localFile));
            }
            var measured = FileChecksums.Measure(localFile, cancellationToken);
            if (measured != checksums)
            {
                throw new LocalFileChangedException($"The built file {localFile} holds {measured.SizeBytes} bytes with MD5 {measured.Md5}, not the {checksums.SizeBytes} bytes with MD5 {checksums.Md5} recorded for it; nothing was published.");
            }
            var target = PathOf(path);
            var temporary = PathOf($"{TemporaryFolder}/{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}{TemporarySuffix}");
            var temp = fileSystem.GetFileClient(temporary);
            var created = false;
            (RenameOutcome Outcome, ETag? ETag) renamed;
            try
            {
                await CreateOwnFileAsync(temporary, "Creating the temporary file", cancellationToken);
                created = true;
                await WriteAsync(temp, temporary, localFile, checksums, cancellationToken);
                renamed = await RenameIntoPlaceAsync(temp, temporary, target, cancellationToken);
            }
            catch (Exception) when (created && cancellationToken.IsCancellationRequested == false)
            {
                // Best effort: start-up deletes what's left.
                await DeleteQuietlyAsync(temporary, cancellationToken);
                throw;
            }
            switch (renamed.Outcome)
            {
                case RenameOutcome.Renamed:
                    var closed = await CloseAsync(target, renamed.ETag, checksums, cancellationToken);
                    return closed.Holds(checksums) ? CreateFileResult.Created : CreateFileResult.AlreadyExists(closed.Checksum);
                case RenameOutcome.NameTaken:
                    await DeleteQuietlyAsync(temporary, cancellationToken);
                    return await ExistingAsync(target, checksums, cancellationToken);
                default:
                    // The temporary file is gone: an earlier try of this rename committed although its response was lost,
                    // or another process deleted it.
                    return await ExistingAsync(target, checksums, cancellationToken);
            }
        }

        /// <inheritdoc/>
        public async Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken)
        {
            var folder = PathOf(TemporaryFolder);
            var names = new List<string>();
            try
            {
                await foreach (var item in fileSystem.GetPathsAsync(folder, recursive: false, userPrincipalName: false, cancellationToken: cancellationToken))
                {
                    if (item.IsDirectory != true && IsTemporaryFileIn(folder, item.Name))
                    {
                        names.Add(item.Name);
                    }
                }
            }
            catch (RequestFailedException exception) when (exception.Status == 404 && exception.ErrorCode == "PathNotFound")
            {
                // No temporary folder yet.
                return 0;
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Listing", folder, exception);
            }
            var deleted = 0;
            foreach (var name in names)
            {
                try
                {
                    if ((await fileSystem.GetFileClient(name).DeleteIfExistsAsync(cancellationToken: cancellationToken)).Value)
                    {
                        deleted++;
                    }
                }
                catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
                {
                    throw Failed("Deleting the temporary file", name, exception);
                }
            }
            return deleted;
        }

        string PathOf(string path) => DestinationPaths.Join(directory, path);

        /// <summary>
        /// Whether <paramref name="name"/>, a path from the file system's root, is a temporary file directly in
        /// <paramref name="folder"/>.
        /// </summary>
        static bool IsTemporaryFileIn(string folder, string name) => name.Length > folder.Length + 1 && name.StartsWith(folder + "/", StringComparison.Ordinal) && name.IndexOf('/', folder.Length + 1) < 0 && name.EndsWith(TemporarySuffix, StringComparison.Ordinal);

        static DataLakeRequestConditions IfAbsent() => new() { IfNoneMatch = ETag.All };

        /// <summary>
        /// Appends the built file to the temporary file in 8 MiB pieces, each with its MD5, compares what was sent with the
        /// checksums, then flushes it, without closing, with the file's MD5.
        /// </summary>
        async Task WriteAsync(DataLakeFileClient temp, string temporary, string localFile, FileChecksums checksums, CancellationToken cancellationToken)
        {
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            long position = 0;
            await using (var source = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                var buffer = new byte[AppendBytes];
                int read;
                while ((read = await ReadFullyAsync(source, buffer, cancellationToken)) > 0)
                {
                    md5.AppendData(buffer, 0, read);
                    // The piece's MD5 goes as transfer validation: the options' ContentHash sends nothing.
                    var validation = new UploadTransferValidationOptions { ChecksumAlgorithm = StorageChecksumAlgorithm.MD5, PrecalculatedChecksum = MD5.HashData(buffer.AsSpan(0, read)) };
                    try
                    {
                        await temp.AppendAsync(new MemoryStream(buffer, 0, read, writable: false), position, new DataLakeFileAppendOptions { TransferValidation = validation }, cancellationToken);
                    }
                    catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
                    {
                        throw Failed("Appending to", temporary, exception);
                    }
                    position += read;
                }
            }
            var sent = md5.GetHashAndReset();
            if (position != checksums.SizeBytes || Convert.ToHexStringLower(sent) != checksums.Md5)
            {
                throw new LocalFileChangedException($"The built file {localFile} changed while it was sent to {Where(temporary)}: {position} bytes with MD5 {Convert.ToHexStringLower(sent)}, not the {checksums.SizeBytes} bytes with MD5 {checksums.Md5} recorded for it. Nothing was published.");
            }
            try
            {
                // No condition: the temporary file is this attempt's alone, so an SDK retry of a flush that committed
                // simply flushes again.
                await temp.FlushAsync(position, new DataLakeFileFlushOptions { Close = false, HttpHeaders = new PathHttpHeaders { ContentHash = sent } }, cancellationToken);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Flushing", temporary, exception);
            }
        }

        static async Task<int> ReadFullyAsync(Stream source, byte[] buffer, CancellationToken cancellationToken)
        {
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await source.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0)
            {
                total += read;
            }
            return total;
        }

        /// <summary>
        /// Renames the temporary file to <paramref name="target"/>, only if the name is free. A missing destination folder
        /// is created, the temporary file's properties are read (a field report has the same error for a folder that
        /// exists, cleared by reading the source), and the rename is tried once more.
        /// </summary>
        async Task<(RenameOutcome Outcome, ETag? ETag)> RenameIntoPlaceAsync(DataLakeFileClient temp, string temporary, string target, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var response = await temp.RenameAsync(target, destinationConditions: IfAbsent(), cancellationToken: cancellationToken);
                    // The rename's ETag is the file's own, kept through the rename. It's read from the raw header, which
                    // keeps the quotes If-Match needs: the parsed header drops them. None means it's read before the close.
                    return (RenameOutcome.Renamed, response.GetRawResponse().Headers.TryGetValue("ETag", out var etag) && string.IsNullOrEmpty(etag) == false ? new ETag(etag) : null);
                }
                catch (RequestFailedException exception) when (IsNameTaken(exception))
                {
                    return (RenameOutcome.NameTaken, null);
                }
                catch (RequestFailedException exception) when (exception.Status == 404 && exception.ErrorCode == "SourcePathNotFound")
                {
                    return (RenameOutcome.SourceGone, null);
                }
                catch (RequestFailedException exception) when (exception.Status == 404 && exception.ErrorCode == "RenameDestinationParentPathNotFound" && attempt == 1)
                {
                    await CreateFolderIfAbsentAsync(target[..target.LastIndexOf('/')], cancellationToken);
                    await ReadPropertiesQuietlyAsync(temporary, cancellationToken);
                }
                catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
                {
                    throw Failed("Renaming a temporary file to", target, exception);
                }
            }
        }

        /// <summary>
        /// Sends the closing flush at <paramref name="target"/>: no data, <c>close</c>, the file's MD5, and <c>If-Match</c>
        /// on <paramref name="etag"/>, or on the ETag read first when there's none. A failed condition is read back: still
        /// this file, the close is sent again on the ETag read; anything else is left as it is. Returns what the name
        /// holds.
        /// </summary>
        async Task<DestinationFileState> CloseAsync(string target, ETag? etag, FileChecksums checksums, CancellationToken cancellationToken)
        {
            var file = fileSystem.GetFileClient(target);
            var md5 = Convert.FromHexString(checksums.Md5);
            for (var attempt = 1; ; attempt++)
            {
                if (etag == null)
                {
                    var (state, read) = await PropertiesAsync(target, cancellationToken);
                    if (state == null)
                    {
                        throw new DestinationException($"Closing {Where(target)} found nothing there; it's retried later.", isPermanent: false);
                    }
                    if (state.Holds(checksums) == false)
                    {
                        return state;
                    }
                    etag = read;
                }
                try
                {
                    await file.FlushAsync(checksums.SizeBytes, new DataLakeFileFlushOptions { Close = true, HttpHeaders = new PathHttpHeaders { ContentHash = md5 }, Conditions = new DataLakeRequestConditions { IfMatch = etag } }, cancellationToken);
                    return DestinationFileState.Complete(StoredChecksum.FromBytes(ChecksumAlgorithm.Md5, md5), checksums.SizeBytes);
                }
                catch (RequestFailedException exception) when (exception.Status == 412)
                {
                    // The file changed since its ETag was read: an SDK retry met the close it made, or another writer
                    // touched the file. A close that may not have happened is sent again rather than assumed.
                    if (attempt == CloseAttempts)
                    {
                        throw new DestinationException($"Closing {Where(target)} failed its condition {CloseAttempts} times (412 {exception.ErrorCode}); it's retried later.", isPermanent: false, exception);
                    }
                    etag = null;
                }
                catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
                {
                    throw Failed("Closing", target, exception);
                }
            }
        }

        /// <summary>
        /// The name exists: holding this file, it's closed again; holding anything else, it's reported with its MD5.
        /// </summary>
        async Task<CreateFileResult> ExistingAsync(string target, FileChecksums checksums, CancellationToken cancellationToken)
        {
            var (state, etag) = await PropertiesAsync(target, cancellationToken);
            if (state == null)
            {
                throw new DestinationException($"Publishing {Where(target)} found the name taken or its temporary file gone, then nothing at the name; it's retried later.", isPermanent: false);
            }
            if (state.Holds(checksums) == false)
            {
                return CreateFileResult.AlreadyExists(state.Checksum);
            }
            return CreateFileResult.AlreadyExists((await CloseAsync(target, etag, checksums, cancellationToken)).Checksum);
        }

        /// <summary>
        /// Creates a file of the publisher's own under a random name, with <c>If-None-Match: *</c>. A failed condition can
        /// only be an SDK retry meeting the create its first try made, so the file is there, empty, and its.
        /// </summary>
        async Task CreateOwnFileAsync(string path, string what, CancellationToken cancellationToken)
        {
            try
            {
                await fileSystem.GetFileClient(path).CreateAsync(new DataLakePathCreateOptions { Conditions = IfAbsent() }, cancellationToken);
            }
            catch (RequestFailedException exception) when (IsExistsCondition(exception))
            {
                // Created by the first try.
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed(what, path, exception);
            }
        }

        async Task CreateFolderIfAbsentAsync(string folder, CancellationToken cancellationToken)
        {
            try
            {
                await fileSystem.GetDirectoryClient(folder).CreateAsync(new DataLakePathCreateOptions { Conditions = IfAbsent() }, cancellationToken);
            }
            catch (RequestFailedException exception) when (IsExistsCondition(exception))
            {
                // The folder is there already.
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Creating the folder", folder, exception);
            }
        }

        async Task ReadPropertiesQuietlyAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                await container.GetBlobClient(path).GetPropertiesAsync(cancellationToken: cancellationToken);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                // Only a nudge; the rename that follows says whether it worked.
            }
        }

        /// <summary>
        /// Deletes a temporary file, best effort: start-up deletes what's left.
        /// </summary>
        async Task DeleteQuietlyAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                await fileSystem.GetFileClient(path).DeleteIfExistsAsync(cancellationToken: cancellationToken);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                // Left for start-up.
            }
        }

        async Task<string> PutMarkerAsync(ReadOnlyMemory<byte> content, string? expectedVersion, CancellationToken cancellationToken)
        {
            var marker = PathOf(DestinationPaths.MarkerPath);
            var options = new BlobUploadOptions
            {
                Conditions = expectedVersion == null ? new BlobRequestConditions { IfNoneMatch = ETag.All } : new BlobRequestConditions { IfMatch = new ETag(expectedVersion) },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                TransferValidation = new UploadTransferValidationOptions { ChecksumAlgorithm = StorageChecksumAlgorithm.MD5 },
            };
            try
            {
                var info = (await container.GetBlobClient(marker).UploadAsync(new BinaryData(content), options, cancellationToken)).Value;
                return info.ETag.ToString();
            }
            catch (RequestFailedException exception) when (expectedVersion == null && (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists" || exception.Status == 412))
            {
                // The documentation says 412 for an existing blob; the service answers 409 BlobAlreadyExists.
                throw new MarkerConflictException($"The marker {Where(marker)} exists already ({exception.Status} {exception.ErrorCode}), so it wasn't created.", exception);
            }
            catch (RequestFailedException exception) when (expectedVersion != null && (exception.Status == 412 || IsBlobNotFound(exception)))
            {
                throw new MarkerConflictException($"The marker {Where(marker)} isn't at version {expectedVersion} ({exception.Status} {exception.ErrorCode}), so it wasn't replaced.", exception);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed(expectedVersion == null ? "Creating the marker" : "Replacing the marker", marker, exception);
            }
        }

        /// <summary>
        /// Get Blob Properties: the path's state and ETag, or a null state when there's nothing there. A directory counts
        /// as a complete file with no checksum, which never matches, and so does an empty file, which is never the
        /// publisher's.
        /// </summary>
        async Task<(DestinationFileState? State, ETag ETag)> PropertiesAsync(string target, CancellationToken cancellationToken)
        {
            BlobProperties properties;
            try
            {
                properties = (await container.GetBlobClient(target).GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
            }
            catch (RequestFailedException exception) when (IsBlobNotFound(exception))
            {
                return (null, default);
            }
            catch (Exception exception) when (IsStoreFailure(exception, cancellationToken))
            {
                throw Failed("Looking up", target, exception);
            }
            if (properties.Metadata != null && properties.Metadata.TryGetValue("hdi_isfolder", out var isFolder) && string.Equals(isFolder, "true", StringComparison.OrdinalIgnoreCase))
            {
                return (DestinationFileState.Complete(null, 0), properties.ETag);
            }
            var checksum = properties.ContentHash is { Length: 16 } md5 ? StoredChecksum.FromBytes(ChecksumAlgorithm.Md5, md5) : null;
            return (DestinationFileState.Complete(checksum, properties.ContentLength), properties.ETag);
        }

        string Where(string target) => $"{fileSystem.Name}/{target} on ADLS Gen2 account {accountName}";

        DestinationException Failed(string what, string target, Exception exception)
        {
            if (exception is RequestFailedException failure && failure.Status != 0)
            {
                var hint = failure.Status switch
                {
                    403 => RightsHint,
                    404 when failure.ErrorCode is "FilesystemNotFound" or "ContainerNotFound" => $" The file system {fileSystem.Name} doesn't exist in account {accountName}.",
                    409 when failure.ErrorCode == "InvalidFlushOperation" => BlobApiHint,
                    _ => string.Empty
                };
                return new DestinationException($"{what} {Where(target)} failed: {failure.Status} {failure.ErrorCode}: {FirstLine(failure.Message)}{hint}", IsPermanent(failure), exception);
            }
            var permanent = exception is CredentialUnavailableException || exception is AuthenticationFailedException;
            return new DestinationException($"{what} {Where(target)} failed: {exception.GetType().Name}: {FirstLine(exception.Message)}", permanent, exception);
        }

        static string FirstLine(string message)
        {
            var end = message.IndexOfAny(['\r', '\n']);
            return end < 0 ? message : message[..end];
        }

        /// <summary>
        /// Whether the store's answer needs the operator: access denied, a missing file system, a request the service
        /// won't take. Throttling, server errors and timeouts pass on their own.
        /// </summary>
        static bool IsPermanent(RequestFailedException exception) => exception.Status is not (>= 500 or 408 or 429);

        /// <summary>
        /// Whether a create's <c>If-None-Match: *</c> failed: 409 <c>PathAlreadyExists</c>, what the service answers, or
        /// 412, what the conditional-headers page implies.
        /// </summary>
        static bool IsExistsCondition(RequestFailedException exception) => exception.Status == 409 && exception.ErrorCode == "PathAlreadyExists" || exception.Status == 412;

        /// <summary>
        /// Whether a rename found its destination taken: as a create's failed condition, or 403
        /// <c>UnauthorizedBlobOverwrite</c>, which a field report has for a rename onto an existing name, the rights
        /// checked before the rename.
        /// </summary>
        static bool IsNameTaken(RequestFailedException exception) => IsExistsCondition(exception) || exception.Status == 403 && exception.ErrorCode == "UnauthorizedBlobOverwrite";

        static bool IsBlobNotFound(RequestFailedException exception) => exception.Status == 404 && exception.ErrorCode == "BlobNotFound";

        /// <summary>
        /// Whether an exception is the store's, the network's or the credential's, as opposed to the caller's
        /// cancellation or a bug. A dropped connection comes as an AggregateException of the SDK's attempts.
        /// </summary>
        static bool IsStoreFailure(Exception exception, CancellationToken cancellationToken) => exception switch
        {
            OperationCanceledException when cancellationToken.IsCancellationRequested => false,
            RequestFailedException or AuthenticationFailedException or AggregateException or HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException => true,
            _ => false
        };

        static T Configure<T>(T options, HttpPipelineTransport? transport, TimeSpan? retryDelay) where T : ClientOptions
        {
            if (transport != null)
            {
                options.Transport = transport;
            }
            if (retryDelay is { } delay)
            {
                options.Retry.Delay = delay;
            }
            return options;
        }

        /// <summary>
        /// How a rename into place ended.
        /// </summary>
        enum RenameOutcome
        {
            /// <summary>The file is at its final name.</summary>
            Renamed,

            /// <summary>The final name exists; the temporary file is still there.</summary>
            NameTaken,

            /// <summary>The temporary file is gone.</summary>
            SourceGone
        }
    }
}
