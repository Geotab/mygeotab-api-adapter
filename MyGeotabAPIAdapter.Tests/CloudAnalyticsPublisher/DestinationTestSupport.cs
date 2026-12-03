using Microsoft.Win32.SafeHandles;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Local files for the destination tests, with the checksums the publisher records for a built file.
    /// </summary>
    static class DestinationTestFiles
    {
        /// <summary>
        /// Writes <paramref name="content"/> to a new file in <paramref name="folder"/> and returns its path and checksums.
        /// </summary>
        public static (string Path, FileChecksums Checksums) Write(string folder, string content) => Write(folder, Encoding.UTF8.GetBytes(content));

        /// <summary>
        /// Writes <paramref name="bytes"/> to a new file in <paramref name="folder"/> and returns its path and checksums.
        /// </summary>
        public static (string Path, FileChecksums Checksums) Write(string folder, byte[] bytes)
        {
            var path = Path.Combine(folder, $"{Guid.NewGuid():N}.parquet");
            File.WriteAllBytes(path, bytes);
            return (path, ChecksumsOf(bytes));
        }

        /// <summary>
        /// The size and checksums of <paramref name="bytes"/>.
        /// </summary>
        public static FileChecksums ChecksumsOf(byte[] bytes) => new(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(MD5.HashData(bytes)));
    }

    /// <summary>
    /// Wraps a local destination's system calls, recording each one with its paths relative to the root (a temporary
    /// file's random name written <c>&lt;temp&gt;</c>), and injecting faults where a test asks.
    /// </summary>
    sealed class RecordingLocalFileSystem(ILocalFileSystem inner, string root) : ILocalFileSystem
    {
        readonly object gate = new();
        readonly List<string> calls = [];

        /// <summary>The calls made, in order.</summary>
        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (gate)
                {
                    return calls.ToList();
                }
            }
        }

        /// <summary>Thrown by the next <see cref="CreateNew"/> calls, then cleared: one per call.</summary>
        public Queue<Exception> CreateNewFailures { get; } = new();

        /// <summary>When set, thrown after the next publish to that final path (relative) has succeeded: the ambiguous
        /// commit.</summary>
        public string FailAfterPublishOf { get; set; }

        /// <summary>When set, <see cref="TryLink"/> throws this instead of linking.</summary>
        public Exception LinkFailure { get; set; }

        /// <summary>When true, <see cref="TryMoveWriteThrough"/> replaces an existing name, as a misbehaving file system
        /// would.</summary>
        public bool MoveReplaces { get; set; }

        public bool PublishesWithHardLinks => inner.PublishesWithHardLinks;

        public void ClearCalls()
        {
            lock (gate)
            {
                calls.Clear();
            }
        }

        public void CreateDirectory(string path)
        {
            Record($"CreateDirectory {Relative(path)}");
            inner.CreateDirectory(path);
        }

        public void FlushDirectory(string path)
        {
            Record($"FlushDirectory {Relative(path)}");
            inner.FlushDirectory(path);
        }

        public FileStream CreateNew(string path)
        {
            Record($"CreateNew {Relative(path)}");
            lock (gate)
            {
                if (CreateNewFailures.Count > 0)
                {
                    throw CreateNewFailures.Dequeue();
                }
            }
            return inner.CreateNew(path);
        }

        public void FlushFile(FileStream stream)
        {
            Record($"FlushFile {Relative(stream.Name)}");
            inner.FlushFile(stream);
        }

        public bool TryLink(string existingPath, string newPath)
        {
            Record($"TryLink {Relative(existingPath)} {Relative(newPath)}");
            if (LinkFailure != null)
            {
                throw LinkFailure;
            }
            var linked = inner.TryLink(existingPath, newPath);
            FailAfterPublish(linked, newPath);
            return linked;
        }

        public bool TryMoveWriteThrough(string source, string destination)
        {
            Record($"TryMoveWriteThrough {Relative(source)} {Relative(destination)}");
            bool moved;
            if (MoveReplaces)
            {
                File.Move(source, destination, overwrite: true);
                moved = true;
            }
            else
            {
                moved = inner.TryMoveWriteThrough(source, destination);
            }
            FailAfterPublish(moved, destination);
            return moved;
        }

        public void ReplaceWriteThrough(string source, string destination)
        {
            Record($"ReplaceWriteThrough {Relative(source)} {Relative(destination)}");
            inner.ReplaceWriteThrough(source, destination);
        }

        public void DeleteFile(string path)
        {
            Record($"DeleteFile {Relative(path)}");
            inner.DeleteFile(path);
        }

        void FailAfterPublish(bool published, string finalPath)
        {
            if (published && FailAfterPublishOf != null && Relative(finalPath) == FailAfterPublishOf)
            {
                FailAfterPublishOf = null;
                throw new IOException("The connection to the share was lost after the move.");
            }
        }

        void Record(string call)
        {
            lock (gate)
            {
                calls.Add(call);
            }
        }

        string Relative(string path)
        {
            var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
            var name = Path.GetFileName(relative);
            if (name.EndsWith(".tmp", StringComparison.Ordinal) && name.Length == 36 && name[..32].All(Uri.IsHexDigit))
            {
                relative = relative[..^name.Length] + "<temp>";
            }
            return relative;
        }
    }

    /// <summary>
    /// The Linux and macOS sequence run on Windows: NTFS hard links (<c>CreateHardLinkW</c>, which refuses an existing
    /// name as <c>link()</c> does) stand in for <c>link()</c>, and directories are flushed with <c>FlushFileBuffers</c>
    /// on a directory handle. It lets this VM run the destination's link path; the real Unix calls run on the platform
    /// pipeline.
    /// </summary>
    sealed class EmulatedUnixLocalFileSystem : ILocalFileSystem
    {
        const uint GenericWrite = 0x40000000;
        const uint ShareAll = 0x7;
        const uint OpenExisting = 3;
        const uint BackupSemantics = 0x02000000;
        const int ErrorAlreadyExists = 183;

        public bool PublishesWithHardLinks => true;

        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        public void FlushDirectory(string path)
        {
            using var handle = CreateFileW(WindowsLocalFileSystem.ExtendedPath(path), GenericWrite, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid || FlushFileBuffers(handle) == false)
            {
                throw new IOException($"Flushing the directory {path} failed (Windows error {Marshal.GetLastPInvokeError()}).");
            }
        }

        public FileStream CreateNew(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        public void FlushFile(FileStream stream) => stream.Flush(flushToDisk: true);

        public bool TryLink(string existingPath, string newPath)
        {
            if (CreateHardLinkW(WindowsLocalFileSystem.ExtendedPath(newPath), WindowsLocalFileSystem.ExtendedPath(existingPath), IntPtr.Zero))
            {
                return true;
            }
            var error = Marshal.GetLastPInvokeError();
            return error == ErrorAlreadyExists ? false : throw new IOException($"Linking {existingPath} as {newPath} failed (Windows error {error}).");
        }

        public bool TryMoveWriteThrough(string source, string destination) => throw new NotSupportedException("The link path never moves.");

        public void ReplaceWriteThrough(string source, string destination) => File.Move(source, destination, overwrite: true);

        public void DeleteFile(string path) => File.Delete(path);

        [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FlushFileBuffers(SafeFileHandle handle);
    }
}
