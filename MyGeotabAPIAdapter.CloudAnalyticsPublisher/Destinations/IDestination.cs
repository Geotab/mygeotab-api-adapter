using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System.Security.Cryptography;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// Where the publisher's files go: an Amazon S3 bucket, an Azure Data Lake Storage Gen2 file system or a local folder.
    /// Every destination meets one contract, which a shared test suite checks on each:
    /// <list type="bullet">
    /// <item>a file is created only if its name is free, so a published name is never replaced, and nothing is ever
    /// deleted or overwritten apart from the marker;</item>
    /// <item>no consumer ever sees an incomplete file under a published name;</item>
    /// <item>a name that exists is reported with the checksum the store keeps for it, never taken for the file being
    /// written, so a create that committed although its caller saw an error ends with one file, not two;</item>
    /// <item>the marker is swapped only from the version its caller read, and created only where none exists.</item>
    /// </list>
    /// Paths are relative to the destination's root, with <c>/</c> separators (<see cref="DestinationPaths"/>). The
    /// marker's content is opaque here, and so are its versions.
    /// </summary>
    public interface IDestination
    {
        /// <summary>
        /// What the destination is, for log lines; never a credential.
        /// </summary>
        string Description { get; }

        /// <summary>
        /// Checks at start-up that the destination can be reached with the rights it needs, and on the local destination
        /// that the folder's file system publishes without ever replacing a name.
        /// </summary>
        /// <exception cref="DestinationException">It can't; the message says why.</exception>
        Task ProbeAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Returns the marker's content and version, or null when there's no marker.
        /// </summary>
        Task<MarkerState?> ReadMarkerAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Creates the marker, only if none exists, and returns its version.
        /// </summary>
        /// <exception cref="MarkerConflictException">A marker exists.</exception>
        Task<string> CreateMarkerAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

        /// <summary>
        /// Replaces the marker, only if it's still at <paramref name="expectedVersion"/>, and returns its new version.
        /// </summary>
        /// <exception cref="MarkerConflictException">The marker is at another version, or there's none.</exception>
        Task<string> ReplaceMarkerAsync(ReadOnlyMemory<byte> content, string expectedVersion, CancellationToken cancellationToken);

        /// <summary>
        /// Looks a file up: absent, or complete with the checksum the store keeps for it and its size. A name only ever
        /// holds a complete file.
        /// </summary>
        Task<DestinationFileState> GetFileAsync(string path, CancellationToken cancellationToken);

        /// <summary>
        /// Looks a file up as <see cref="GetFileAsync"/> does and, when the name holds the file with
        /// <paramref name="checksums"/>, makes sure its consumers have been told about it: for recovery, when a publish
        /// may have been cut short and the local copy is gone. On ADLS Gen2 a publish renames the file into place and then
        /// raises the event consumers act on with a closing flush, so a crash between the two leaves a complete file
        /// unannounced; the closing flush is sent again. S3 and the local destination announce a file by creating it, so
        /// they only look it up.
        /// </summary>
        Task<DestinationFileState> AnnounceFileAsync(string path, FileChecksums checksums, CancellationToken cancellationToken);

        /// <summary>
        /// Publishes <paramref name="localFile"/> at <paramref name="path"/> only if the name is free, storing its checksum
        /// with it. Returns <see cref="CreateFileOutcome.Created"/>, or <see cref="CreateFileOutcome.AlreadyExists"/> with
        /// the existing file's checksum, which the caller compares with the file's own (<see cref="CreateFileResult.HoldsFile"/>).
        /// A name that already holds this file is announced again, as <see cref="AnnounceFileAsync"/> does.
        /// </summary>
        /// <param name="path">The file's path, relative to the root.</param>
        /// <param name="localFile">The built file in the working directory, closed and flushed to disk.</param>
        /// <param name="checksums">The file's size and checksums, as recorded when it was built.</param>
        /// <param name="cancellationToken">Cancels the publish; redoing it is safe.</param>
        /// <exception cref="LocalFileChangedException">The local file's bytes don't match <paramref name="checksums"/>;
        /// nothing was published under the name.</exception>
        Task<CreateFileResult> CreateFileIfAbsentAsync(string path, string localFile, FileChecksums checksums, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the temporary files a crash left behind in <c>_publisher/tmp/</c> (the local destination's and ADLS
        /// Gen2's; S3 has none), never a published name, and returns how many it deleted. Start-up step 13.
        /// </summary>
        Task<int> DeleteLeftoverTemporaryFilesAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// The marker as read: its bytes and the version a swap must name.
    /// </summary>
    /// <param name="Content">The marker's bytes.</param>
    /// <param name="Version">Its version: the store's ETag, or on the local destination the SHA-256 of its bytes.</param>
    public sealed record MarkerState(byte[] Content, string Version);

    /// <summary>
    /// A checksum algorithm a store keeps.
    /// </summary>
    public enum ChecksumAlgorithm
    {
        /// <summary>SHA-256: S3's <c>x-amz-checksum-sha256</c>, and the local destination's.</summary>
        Sha256,

        /// <summary>MD5: ADLS Gen2's <c>Content-MD5</c>.</summary>
        Md5
    }

    /// <summary>
    /// The checksum a store keeps for a file, in lowercase hexadecimal.
    /// </summary>
    /// <param name="Algorithm">Which checksum it is.</param>
    /// <param name="Value">Its value, lowercase hexadecimal.</param>
    public sealed record StoredChecksum(ChecksumAlgorithm Algorithm, string Value)
    {
        /// <summary>
        /// Whether the stored checksum is the file's.
        /// </summary>
        public bool Matches(FileChecksums checksums)
        {
            return Algorithm switch
            {
                ChecksumAlgorithm.Sha256 => string.Equals(Value, checksums.Sha256, StringComparison.Ordinal),
                ChecksumAlgorithm.Md5 => string.Equals(Value, checksums.Md5, StringComparison.Ordinal),
                _ => false
            };
        }

        /// <summary>
        /// The checksum from its base64 form, as the cloud stores send it.
        /// </summary>
        public static StoredChecksum FromBase64(ChecksumAlgorithm algorithm, string base64) => FromBytes(algorithm, Convert.FromBase64String(base64));

        /// <summary>
        /// The checksum from its bytes.
        /// </summary>
        public static StoredChecksum FromBytes(ChecksumAlgorithm algorithm, byte[] bytes) => new(algorithm, Convert.ToHexStringLower(bytes));

        /// <inheritdoc/>
        public override string ToString() => $"{(Algorithm == ChecksumAlgorithm.Sha256 ? "SHA-256" : "MD5")} {Value}";
    }

    /// <summary>
    /// A built file's size and checksums, as recorded when it was built (<see cref="BuiltFile"/>).
    /// </summary>
    public sealed record FileChecksums
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="FileChecksums"/> record.
        /// </summary>
        /// <param name="sizeBytes">The file's size.</param>
        /// <param name="sha256">Its SHA-256, 64 lowercase hexadecimal characters.</param>
        /// <param name="md5">Its MD5, 32 lowercase hexadecimal characters.</param>
        public FileChecksums(long sizeBytes, string sha256, string md5)
        {
            if (sizeBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sizeBytes), sizeBytes, "A file's size can't be negative.");
            }
            SizeBytes = sizeBytes;
            Sha256 = IsLowercaseHex(sha256, 64) ? sha256 : throw new ArgumentException($"'{sha256}' is not a SHA-256: 64 lowercase hexadecimal characters.", nameof(sha256));
            Md5 = IsLowercaseHex(md5, 32) ? md5 : throw new ArgumentException($"'{md5}' is not an MD5: 32 lowercase hexadecimal characters.", nameof(md5));
        }

        /// <summary>The file's size.</summary>
        public long SizeBytes { get; }

        /// <summary>Its SHA-256, lowercase hexadecimal.</summary>
        public string Sha256 { get; }

        /// <summary>Its MD5, lowercase hexadecimal.</summary>
        public string Md5 { get; }

        /// <summary>
        /// The checksums of a built file.
        /// </summary>
        public static FileChecksums Of(BuiltFile file) => new(file.SizeBytes, file.Sha256, file.Md5);

        /// <summary>
        /// Measures the file at <paramref name="path"/> as it is now: its size, SHA-256 and MD5.
        /// </summary>
        public static FileChecksums Measure(string path, CancellationToken cancellationToken)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            var buffer = new byte[1 << 20];
            long sizeBytes = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sha256.AppendData(buffer, 0, read);
                md5.AppendData(buffer, 0, read);
                sizeBytes += read;
            }
            return new FileChecksums(sizeBytes, Convert.ToHexStringLower(sha256.GetHashAndReset()), Convert.ToHexStringLower(md5.GetHashAndReset()));
        }

        /// <summary>
        /// Throws <see cref="LocalFileChangedException"/> unless the built file <paramref name="localFile"/> is there with
        /// this size: the cheap check before its bytes go anywhere.
        /// </summary>
        internal void CheckSizeOf(string localFile)
        {
            var file = new FileInfo(localFile);
            if (file.Exists == false)
            {
                throw new LocalFileChangedException($"The built file {localFile} is missing; nothing was published.");
            }
            if (file.Length != SizeBytes)
            {
                throw new LocalFileChangedException($"The built file {localFile} holds {file.Length} bytes, not the {SizeBytes} recorded for it; nothing was published.");
            }
        }

        static bool IsLowercaseHex(string value, int length) => value != null && value.Length == length && value.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');
    }

    /// <summary>
    /// What a destination holds under a name.
    /// </summary>
    public enum DestinationFileStatus
    {
        /// <summary>Nothing.</summary>
        Absent,

        /// <summary>A complete file.</summary>
        Complete
    }

    /// <summary>
    /// What a destination holds under a name.
    /// </summary>
    /// <param name="Status">Absent or complete.</param>
    /// <param name="Checksum">A complete file's stored checksum; null when the store keeps none for it.</param>
    /// <param name="SizeBytes">A complete file's size.</param>
    public sealed record DestinationFileState(DestinationFileStatus Status, StoredChecksum? Checksum, long? SizeBytes)
    {
        /// <summary>Nothing under the name.</summary>
        public static DestinationFileState Absent { get; } = new(DestinationFileStatus.Absent, null, null);

        /// <summary>A complete file.</summary>
        public static DestinationFileState Complete(StoredChecksum? checksum, long sizeBytes) => new(DestinationFileStatus.Complete, checksum, sizeBytes);

        /// <summary>
        /// Whether the name holds the file with <paramref name="checksums"/>: complete, its size, and the checksum the
        /// store keeps for it.
        /// </summary>
        public bool Holds(FileChecksums checksums) => Status == DestinationFileStatus.Complete && SizeBytes == checksums.SizeBytes && Checksum?.Matches(checksums) == true;
    }

    /// <summary>
    /// What a create found.
    /// </summary>
    public enum CreateFileOutcome
    {
        /// <summary>The name was free, and now holds the file.</summary>
        Created,

        /// <summary>The name holds a complete file already: this one, from an earlier attempt that committed, or another.</summary>
        AlreadyExists
    }

    /// <summary>
    /// What a create found, and the existing file's checksum when the name was taken.
    /// </summary>
    /// <param name="Outcome">Created, or already there.</param>
    /// <param name="ExistingChecksum">The existing file's stored checksum; null when created, or when the store keeps
    /// none for it.</param>
    public sealed record CreateFileResult(CreateFileOutcome Outcome, StoredChecksum? ExistingChecksum)
    {
        /// <summary>The file was published.</summary>
        public static CreateFileResult Created { get; } = new(CreateFileOutcome.Created, null);

        /// <summary>The name holds a complete file already.</summary>
        public static CreateFileResult AlreadyExists(StoredChecksum? existingChecksum) => new(CreateFileOutcome.AlreadyExists, existingChecksum);

        /// <summary>
        /// Whether the name now holds the file with <paramref name="checksums"/>: created now, or by an earlier attempt
        /// that committed. Otherwise the name holds some other file, and the caller must not take it for this one.
        /// </summary>
        public bool HoldsFile(FileChecksums checksums) => Outcome == CreateFileOutcome.Created || ExistingChecksum?.Matches(checksums) == true;
    }
}
