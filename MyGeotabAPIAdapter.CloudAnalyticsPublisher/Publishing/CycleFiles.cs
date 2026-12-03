using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System.Globalization;
using System.Security.Cryptography;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// What every file a run of the publisher writes carries besides its generation: the publisher's version, the adapter
    /// database's version and engine, and the source.
    /// </summary>
    public sealed record PublishingIdentity(string PublisherVersion, string AdapterDatabaseVersion, DataAccessProviderType SourceEngine, string SourceName)
    {
        /// <summary>
        /// The publication log's identity under a generation.
        /// </summary>
        public PublicationLogIdentity LogIdentity(long generation, string generationToken) => new(PublisherVersion, AdapterDatabaseVersion, SourceEngine, SourceName, generation, generationToken);
    }

    /// <summary>
    /// A cycle's local copies: each in <c>cycle-&lt;number&gt;</c> under the working directory, by its name. No column
    /// holds a local path; a pending file's name is the last segment of its path, unique within its cycle.
    /// </summary>
    public static class LocalCopies
    {
        /// <summary>
        /// The folder a cycle builds into.
        /// </summary>
        public static string CycleDirectory(string workingDirectory, long cycleNumber) => Path.Combine(workingDirectory, "cycle-" + cycleNumber.ToString(CultureInfo.InvariantCulture));

        /// <summary>
        /// Deletes every cycle folder under <paramref name="workingDirectory"/>, and nothing else, so a working directory
        /// set to a folder that holds other files loses none of them.
        /// </summary>
        /// <returns>The folders deleted.</returns>
        public static int DeleteCycleDirectories(string workingDirectory)
        {
            if (Directory.Exists(workingDirectory) == false)
            {
                return 0;
            }
            var deleted = 0;
            foreach (var directory in Directory.EnumerateDirectories(workingDirectory, "cycle-*"))
            {
                var suffix = Path.GetFileName(directory)["cycle-".Length..];
                if (suffix.Length > 0 && suffix.All(char.IsAsciiDigit))
                {
                    Directory.Delete(directory, recursive: true);
                    deleted++;
                }
            }
            return deleted;
        }

        /// <summary>
        /// A pending file's local copy.
        /// </summary>
        public static string LocalPath(string workingDirectory, long cycleNumber, string filePath) => Path.Combine(CycleDirectory(workingDirectory, cycleNumber), FileName(filePath));

        /// <summary>
        /// The name a destination path ends with.
        /// </summary>
        public static string FileName(string filePath)
        {
            var name = filePath[(filePath.LastIndexOf('/') + 1)..];
            return name.Length > 0 ? name : throw new ArgumentException($"'{filePath}' doesn't end with a file name.", nameof(filePath));
        }

        /// <summary>
        /// A pending file's recorded size and checksums.
        /// </summary>
        public static FileChecksums Checksums(PendingFileRow file) => new(file.ByteSize, file.Sha256, file.Md5);

        /// <summary>
        /// A built file's size and checksums.
        /// </summary>
        public static FileChecksums Checksums(BuiltFile file) => new(file.SizeBytes, file.Sha256, file.Md5);

        /// <summary>
        /// Whether the local copy at <paramref name="path"/> is there with exactly <paramref name="checksums"/>: a host
        /// crash can leave a copy torn, and only an intact one is uploaded.
        /// </summary>
        public static async Task<bool> IsIntactAsync(string path, FileChecksums checksums, CancellationToken cancellationToken)
        {
            var info = new FileInfo(path);
            if (info.Exists == false || info.Length != checksums.SizeBytes)
            {
                return false;
            }
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan | FileOptions.Asynchronous);
            var buffer = new byte[1 << 20];
            long sizeBytes = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                md5.AppendData(buffer, 0, read);
                sizeBytes += read;
            }
            return sizeBytes == checksums.SizeBytes
                && string.Equals(Convert.ToHexStringLower(sha256.GetHashAndReset()), checksums.Sha256, StringComparison.Ordinal)
                && string.Equals(Convert.ToHexStringLower(md5.GetHashAndReset()), checksums.Md5, StringComparison.Ordinal);
        }
    }
}
