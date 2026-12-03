using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// The local destination's calls on Windows. A file is published by <c>MoveFileExW</c> with
    /// <c>MOVEFILE_WRITE_THROUGH</c> and without <c>MOVEFILE_REPLACE_EXISTING</c>: atomic on a local disk and on an SMB
    /// share alike, it fails if the name exists (183 or 80), and returns only once the move is on disk. Without
    /// <c>MOVEFILE_COPY_ALLOWED</c> a move across volumes fails (17) instead of copying where a reader could see it.
    /// A directory created on the way is flushed where the file system allows it. Paths reach the native calls in their
    /// extended form (<c>\\?\</c>), so the 260-character limit doesn't apply.
    /// </summary>
    public sealed class WindowsLocalFileSystem : ILocalFileSystem
    {
        const uint MoveFileReplaceExisting = 0x1;
        const uint MoveFileWriteThrough = 0x8;
        const uint GenericWrite = 0x40000000;
        const uint FileShareReadWriteDelete = 0x7;
        const uint OpenExisting = 3;
        const uint FileFlagBackupSemantics = 0x02000000;
        const int ErrorFileNotFound = 2;
        const int ErrorFileExists = 80;
        const int ErrorAlreadyExists = 183;

        /// <inheritdoc/>
        public bool PublishesWithHardLinks => false;

        /// <inheritdoc/>
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        /// <summary>
        /// Flushes a directory created on the way, where the file system allows it: <c>FlushFileBuffers</c> on a directory
        /// handle works on NTFS. A share that refuses it is left to its server, as the write-through move is.
        /// </summary>
        public void FlushDirectory(string path)
        {
            using var handle = CreateFileW(ExtendedPath(path), GenericWrite, FileShareReadWriteDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid == false)
            {
                FlushFileBuffers(handle);
            }
        }

        /// <inheritdoc/>
        public FileStream CreateNew(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);

        /// <inheritdoc/>
        public void FlushFile(FileStream stream) => stream.Flush(flushToDisk: true);

        /// <inheritdoc/>
        public bool TryLink(string existingPath, string newPath) => throw new NotSupportedException("Windows publishes with write-through moves, not hard links.");

        /// <inheritdoc/>
        public bool TryMoveWriteThrough(string source, string destination)
        {
            if (MoveFileExW(ExtendedPath(source), ExtendedPath(destination), MoveFileWriteThrough))
            {
                return true;
            }
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorAlreadyExists || error == ErrorFileExists)
            {
                return false;
            }
            throw MoveFailed(source, destination, error);
        }

        /// <inheritdoc/>
        public void ReplaceWriteThrough(string source, string destination)
        {
            if (MoveFileExW(ExtendedPath(source), ExtendedPath(destination), MoveFileReplaceExisting | MoveFileWriteThrough) == false)
            {
                throw MoveFailed(source, destination, Marshal.GetLastPInvokeError());
            }
        }

        /// <inheritdoc/>
        public void DeleteFile(string path) => File.Delete(path);

        /// <summary>
        /// Returns a full path in the extended form the native calls take beyond 260 characters: <c>\\?\C:\...</c>, or
        /// <c>\\?\UNC\server\share\...</c> for a share.
        /// </summary>
        internal static string ExtendedPath(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return fullPath;
            }
            return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
        }

        static IOException MoveFailed(string source, string destination, int error)
        {
            var message = $"Moving {source} to {destination} failed: {new Win32Exception(error).Message} (Windows error {error}).";
            return error == ErrorFileNotFound ? new FileNotFoundException(message, source) : new IOException(message, unchecked((int)0x80070000) | error);
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool MoveFileExW(string existingFileName, string newFileName, uint flags);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FlushFileBuffers(SafeFileHandle handle);
    }
}
