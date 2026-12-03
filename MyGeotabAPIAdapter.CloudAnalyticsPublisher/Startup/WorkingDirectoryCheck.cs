using System.Security.Cryptography;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// The working directory's start-up check, before any database step: the folder is created, locked against a second
    /// publisher for the process's life, and probed for a write. Every cycle deletes the cycle folders it finds there, so
    /// two publishers sharing it would delete each other's files. On Linux and macOS the lock is advisory: other
    /// publishers honour it, other programs needn't.
    /// </summary>
    public static class WorkingDirectoryCheck
    {
        /// <summary>
        /// The file held open, unshared, while the publisher runs.
        /// </summary>
        internal const string LockFileName = "publisher.lock";

        /// <summary>
        /// Creates the folder, takes its lock and probes a write. Disposing the result releases the lock.
        /// </summary>
        /// <exception cref="StartupRefusedException">Another publisher (or another program) holds the lock, or the
        /// folder can't be created or written.</exception>
        public static IDisposable Prepare(string workingDirectory)
        {
            try
            {
                Directory.CreateDirectory(workingDirectory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw CantBeWritten(workingDirectory, exception);
            }

            FileStream lockStream;
            try
            {
                lockStream = new FileStream(Path.Combine(workingDirectory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            // A path problem is an IOException too, but no sign of another publisher.
            catch (Exception exception) when (exception is PathTooLongException or DirectoryNotFoundException)
            {
                throw CantBeWritten(workingDirectory, exception);
            }
            // Most likely another publisher holds the lock; another program holding the file (a scanner, a backup)
            // reads the same, so the system's own message goes with it.
            catch (IOException exception)
            {
                throw new StartupRefusedException($"The working directory {workingDirectory} can't be locked: another Cloud Analytics Publisher, or another program, may hold {LockFileName} ({exception.Message}). Give each publisher its own PublisherSettings:WorkingDirectory.", exception);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw CantBeWritten(workingDirectory, exception);
            }

            try
            {
                var probe = Path.Combine(workingDirectory, $"publisher-probe-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}.tmp");
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(1);
                    stream.Flush(flushToDisk: true);
                }
                File.Delete(probe);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lockStream.Dispose();
                throw CantBeWritten(workingDirectory, exception);
            }
            return lockStream;
        }

        static StartupRefusedException CantBeWritten(string workingDirectory, Exception exception)
        {
            return new StartupRefusedException($"The working directory {workingDirectory} can't be created or written: {exception.Message}", exception);
        }
    }
}
