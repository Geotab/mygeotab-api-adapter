using System.Runtime.InteropServices;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations
{
    /// <summary>
    /// The local destination's calls on Linux and macOS. A file is published by <c>link()</c>, which never replaces a
    /// name (<c>EEXIST</c>), then its temporary name is removed and the directory holding the new name is flushed. .NET's
    /// own move checks with <c>lstat()</c> and then calls a plain <c>rename()</c>, which would silently replace a file
    /// created in between, and .NET has no hard-link call, so <c>link()</c> comes from the C library. Directories are
    /// flushed with <c>fsync()</c> on a descriptor opened read-only; on macOS with <c>fcntl(F_FULLFSYNC)</c>, which asks
    /// the drive to write its cache too, falling back to <c>fsync()</c> where the file system doesn't support it. The
    /// marker's swap is a <c>rename()</c>, atomic on POSIX file systems.
    /// </summary>
    public sealed class UnixLocalFileSystem : ILocalFileSystem
    {
        const int EINTR = 4;
        const int EEXIST = 17;
        const int OpenReadOnly = 0;
        const int OpenCloseOnExecLinux = 0x80000;
        const int OpenCloseOnExecMacOS = 0x1000000;
        const int FcntlFullFsync = 51;

        readonly bool isMacOS;

        /// <summary>
        /// Initializes a new instance of the <see cref="UnixLocalFileSystem"/> class.
        /// </summary>
        /// <param name="isMacOS">Whether the host is macOS, whose flushes use <c>F_FULLFSYNC</c>.</param>
        public UnixLocalFileSystem(bool isMacOS)
        {
            this.isMacOS = isMacOS;
        }

        /// <inheritdoc/>
        public bool PublishesWithHardLinks => true;

        /// <inheritdoc/>
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        /// <inheritdoc/>
        public void FlushDirectory(string path)
        {
            var descriptor = Retry(() => Open(path, OpenReadOnly | (isMacOS ? OpenCloseOnExecMacOS : OpenCloseOnExecLinux)));
            if (descriptor < 0)
            {
                throw Failed("Opening the directory", path, Marshal.GetLastPInvokeError());
            }
            try
            {
                var flushed = isMacOS ? Retry(() => Fcntl(descriptor, FcntlFullFsync)) : -1;
                if (flushed < 0 && Retry(() => FSync(descriptor)) < 0)
                {
                    throw Failed("Flushing the directory", path, Marshal.GetLastPInvokeError());
                }
            }
            finally
            {
                Close(descriptor);
            }
        }

        /// <inheritdoc/>
        public FileStream CreateNew(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);

        /// <inheritdoc/>
        public void FlushFile(FileStream stream) => stream.Flush(flushToDisk: true);

        /// <inheritdoc/>
        public bool TryLink(string existingPath, string newPath)
        {
            if (Retry(() => Link(existingPath, newPath)) == 0)
            {
                return true;
            }
            var errno = Marshal.GetLastPInvokeError();
            if (errno == EEXIST)
            {
                return false;
            }
            throw Failed($"Linking {existingPath} as", newPath, errno);
        }

        /// <inheritdoc/>
        public bool TryMoveWriteThrough(string source, string destination) => throw new NotSupportedException("Linux and macOS publish with hard links, never with a move that could replace.");

        /// <inheritdoc/>
        public void ReplaceWriteThrough(string source, string destination) => File.Move(source, destination, overwrite: true);

        /// <inheritdoc/>
        public void DeleteFile(string path) => File.Delete(path);

        static int Retry(Func<int> call)
        {
            int result;
            while ((result = call()) < 0 && Marshal.GetLastPInvokeError() == EINTR)
            {
            }
            return result;
        }

        static IOException Failed(string what, string path, int errno)
        {
            return new IOException($"{what} {path} failed: {Marshal.GetPInvokeErrorMessage(errno)} (errno {errno}).", errno);
        }

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        static extern int FSync(int descriptor);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        static extern int Fcntl(int descriptor, int command);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        static extern int Close(int descriptor);
    }
}
