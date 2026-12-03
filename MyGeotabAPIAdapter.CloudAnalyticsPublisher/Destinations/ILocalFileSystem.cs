namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// The local destination's system calls, the ones its guarantees rest on: creating a name without replacing one,
    /// replacing the marker, and making each name and directory durable. Linux and macOS publish with <c>link()</c>, then
    /// remove the temporary name and flush the directory; Windows moves with write-through. Everything else the
    /// destination does with .NET's own file APIs. Tests record these calls to check their order.
    /// </summary>
    public interface ILocalFileSystem
    {
        /// <summary>
        /// Whether files are published with a hard link and directory flushes (Linux, macOS) rather than a write-through
        /// move (Windows).
        /// </summary>
        bool PublishesWithHardLinks { get; }

        /// <summary>
        /// Creates the directory <paramref name="path"/>, whose parent exists; nothing happens if it exists already.
        /// </summary>
        void CreateDirectory(string path);

        /// <summary>
        /// Flushes the directory <paramref name="path"/> to disk, making the names it holds durable: after a directory is
        /// created in it, and, where <see cref="PublishesWithHardLinks"/>, after a name is linked or swapped in. On
        /// Windows it's best effort, since the write-through move covers the name itself.
        /// </summary>
        void FlushDirectory(string path);

        /// <summary>
        /// Creates the file <paramref name="path"/> for writing, failing if the name exists, so no temporary file is ever
        /// reopened.
        /// </summary>
        FileStream CreateNew(string path);

        /// <summary>
        /// Flushes a file's bytes to disk (FlushFileBuffers; fsync, or F_FULLFSYNC on macOS).
        /// </summary>
        void FlushFile(FileStream stream);

        /// <summary>
        /// Gives <paramref name="existingPath"/>'s file the second name <paramref name="newPath"/>, never replacing a file
        /// there. Returns false when <paramref name="newPath"/> exists. Called only where
        /// <see cref="PublishesWithHardLinks"/>.
        /// </summary>
        /// <exception cref="IOException">The link failed otherwise, for instance because the file system doesn't support
        /// hard links.</exception>
        bool TryLink(string existingPath, string newPath);

        /// <summary>
        /// Moves <paramref name="source"/> to <paramref name="destination"/> on the same volume, never replacing a file
        /// there, returning once the move is on disk. Returns false when <paramref name="destination"/> exists. Called
        /// only where <see cref="PublishesWithHardLinks"/> is false.
        /// </summary>
        bool TryMoveWriteThrough(string source, string destination);

        /// <summary>
        /// Renames <paramref name="source"/> over <paramref name="destination"/>, replacing it atomically: the marker's
        /// swap. On Windows the call returns once the rename is on disk.
        /// </summary>
        void ReplaceWriteThrough(string source, string destination);

        /// <summary>
        /// Deletes the file <paramref name="path"/>; nothing happens if it's gone.
        /// </summary>
        void DeleteFile(string path);
    }

    /// <summary>
    /// The current platform's <see cref="ILocalFileSystem"/>.
    /// </summary>
    public static class LocalFileSystems
    {
        /// <summary>
        /// Returns the calls for the platform the publisher runs on.
        /// </summary>
        public static ILocalFileSystem ForCurrentPlatform()
        {
            if (OperatingSystem.IsWindows())
            {
                return new WindowsLocalFileSystem();
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return new UnixLocalFileSystem(OperatingSystem.IsMacOS());
            }
            throw new PlatformNotSupportedException("The local destination runs on Windows, Linux and macOS.");
        }
    }
}
