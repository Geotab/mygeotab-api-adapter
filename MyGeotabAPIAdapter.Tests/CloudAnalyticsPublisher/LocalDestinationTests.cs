using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination contract on a local folder, through this platform's own calls.
    /// </summary>
    public sealed class LocalDestinationContractTests : DestinationContractTests
    {
        readonly RecordingLocalFileSystem fileSystem;
        readonly LocalDestination destination;

        public LocalDestinationContractTests()
        {
            var root = Path.Combine(WorkFolder, "root");
            fileSystem = new RecordingLocalFileSystem(LocalFileSystems.ForCurrentPlatform(), root);
            destination = new LocalDestination(root, fileSystem, TimeProvider.System);
        }

        protected override IDestination Destination => destination;

        protected override bool CanInjectFaults => true;

        protected override void InjectAmbiguousCreate(string path) => fileSystem.FailAfterPublishOf = path;

        protected override void InjectTransientFailure() => fileSystem.CreateNewFailures.Enqueue(new IOException("The specified network name is no longer available."));

        protected override void InjectAccessDenied()
        {
            for (var i = 0; i < 10; i++)
            {
                fileSystem.CreateNewFailures.Enqueue(new UnauthorizedAccessException("Access to the path is denied."));
            }
        }

        protected override (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced)? Mutations => LocalMutations.Of(fileSystem);
    }

    /// <summary>
    /// The destination contract through the Linux and macOS sequence (<c>link()</c>, the temporary name removed, the
    /// directory flushed), run here on NTFS hard links. On Linux and macOS the class above runs the real calls.
    /// </summary>
    public sealed class LocalDestinationLinkSequenceContractTests : DestinationContractTests
    {
        readonly RecordingLocalFileSystem fileSystem;
        readonly LocalDestination destination;

        public LocalDestinationLinkSequenceContractTests()
        {
            var root = Path.Combine(WorkFolder, "root");
            fileSystem = new RecordingLocalFileSystem(OperatingSystem.IsWindows() ? new EmulatedUnixLocalFileSystem() : LocalFileSystems.ForCurrentPlatform(), root);
            destination = new LocalDestination(root, fileSystem, TimeProvider.System);
        }

        protected override IDestination Destination => destination;

        protected override bool CanInjectFaults => true;

        protected override void InjectAmbiguousCreate(string path) => fileSystem.FailAfterPublishOf = path;

        protected override void InjectTransientFailure() => fileSystem.CreateNewFailures.Enqueue(new IOException("Stale file handle."));

        protected override void InjectAccessDenied()
        {
            for (var i = 0; i < 10; i++)
            {
                fileSystem.CreateNewFailures.Enqueue(new UnauthorizedAccessException("Access to the path is denied."));
            }
        }

        protected override (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced)? Mutations => LocalMutations.Of(fileSystem);
    }

    /// <summary>
    /// The published names a local destination deleted or replaced, from its recorded calls: every deletion must be a
    /// temporary file, every replacement the marker.
    /// </summary>
    static class LocalMutations
    {
        public static (IReadOnlyCollection<string> Deleted, IReadOnlyCollection<string> Replaced) Of(RecordingLocalFileSystem fileSystem)
        {
            var deleted = new List<string>();
            var replaced = new List<string>();
            foreach (var call in fileSystem.Calls)
            {
                var parts = call.Split(' ');
                if (parts[0] == "DeleteFile" && parts[1].StartsWith("_publisher/tmp/", StringComparison.Ordinal) == false && parts[1] != "_publisher/marker.json.tmp")
                {
                    deleted.Add(parts[1]);
                }
                else if (parts[0] == "ReplaceWriteThrough")
                {
                    replaced.Add(parts[2]);
                }
            }
            return (deleted, replaced);
        }
    }

    /// <summary>
    /// The local destination's own guarantees: a polling reader never sees a partial file;
    /// racing publishes of one name leave the first file; two destinations on one folder swap the marker one at a time,
    /// and the lock goes with a killed holder; the durability calls in order on each platform; the probe's refusals; the
    /// sweep deletes the publisher's temporary files only; and a link at the control or temporary folder is refused.
    /// </summary>
    public sealed class LocalDestinationTests : IDisposable
    {
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));
        readonly string root;

        public LocalDestinationTests()
        {
            root = Path.Combine(folder, "root");
            Directory.CreateDirectory(folder);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        LocalDestination Destination(ILocalFileSystem fileSystem = null, TimeSpan? lockTimeout = null) => new(root, fileSystem ?? LocalFileSystems.ForCurrentPlatform(), TimeProvider.System, lockTimeout);

        string Final(string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

        [Fact]
        public async Task APollingReaderNeverSeesAPartialFile()
        {
            var destination = Destination();
            var bytes = RandomNumberGenerator.GetBytes(24 << 20);
            var file = DestinationTestFiles.Write(folder, bytes);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var path = $"LogRecords2/2026/10/21/polled_{attempt}.parquet";
                var final = Final(path);
                var seen = new List<string>();
                using var done = new CancellationTokenSource();
                var poller = Task.Run(() =>
                {
                    while (true)
                    {
                        var finished = done.IsCancellationRequested;
                        try
                        {
                            using var stream = new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            seen.Add(Convert.ToHexStringLower(SHA256.HashData(stream)));
                        }
                        catch (Exception exception) when (exception is FileNotFoundException || exception is DirectoryNotFoundException)
                        {
                        }
                        if (finished)
                        {
                            return;
                        }
                    }
                }, Token);
                Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
                await done.CancelAsync();
                await poller;
                Assert.NotEmpty(seen);
                Assert.All(seen, sha256 => Assert.Equal(file.Checksums.Sha256, sha256));
            }
        }

        [Fact]
        public async Task RacingPublishesOfOneName_LeaveTheFirstFile()
        {
            var destination = Destination();
            var path = "Trips2/2026/10/21/raced.parquet";
            var files = Enumerable.Range(1, 8).Select(i => DestinationTestFiles.Write(folder, $"PAR1 contender {i} {new string('z', i * 1000)} PAR1")).ToList();

            var results = await Task.WhenAll(files.Select(file => Task.Run(() => destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token), Token)));

            var winners = results.Select((result, index) => (result, index)).Where(pair => pair.result.Outcome == CreateFileOutcome.Created).ToList();
            var winner = Assert.Single(winners).index;
            var winnerBytes = await File.ReadAllBytesAsync(Final(path), Token);
            Assert.Equal(await File.ReadAllBytesAsync(files[winner].Path, Token), winnerBytes);
            Assert.All(results.Where((result, index) => index != winner), result =>
            {
                Assert.Equal(CreateFileOutcome.AlreadyExists, result.Outcome);
                Assert.True(result.ExistingChecksum.Matches(files[winner].Checksums));
            });
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "_publisher", "tmp")));
        }

        [Fact]
        public async Task TwoDestinationsOnOneFolder_SwapTheMarkerOneAtATime()
        {
            var first = Destination();
            var second = Destination();
            var version = await first.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            await Assert.ThrowsAsync<MarkerConflictException>(() => second.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1,\"second\":true}"), Token));
            Assert.Equal(version, (await second.ReadMarkerAsync(Token)).Version);

            var swaps = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
            {
                var destination = i % 2 == 0 ? first : second;
                try
                {
                    await destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes($"{{\"version\":2,\"writer\":{i}}}"), version, Token);
                    return i;
                }
                catch (MarkerConflictException)
                {
                    return 0;
                }
            }, Token)));

            var writer = Assert.Single(swaps, i => i != 0);
            Assert.Equal($"{{\"version\":2,\"writer\":{writer}}}", Encoding.UTF8.GetString((await first.ReadMarkerAsync(Token)).Content));
        }

        [Fact]
        public async Task TheMarkersLock_IsReleasedWhenAChildProcessHoldingItIsKilled()
        {
            var destination = Destination(lockTimeout: TimeSpan.FromSeconds(1));
            await destination.ProbeAsync(Token);
            var version = await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            var lockPath = Path.Combine(root, "_publisher", "marker.lock");

            using var child = Process.Start(LockHolder(lockPath));
            Assert.Equal("locked", await child.StandardOutput.ReadLineAsync(Token));
            try
            {
                var held = await Assert.ThrowsAsync<DestinationException>(() => destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token));
                Assert.False(held.IsPermanent);
                Assert.Contains("held elsewhere", held.Message);
            }
            finally
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(Token);
            }
            var replaced = await destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token);
            Assert.Equal(replaced, (await destination.ReadMarkerAsync(Token)).Version);
        }

        /// <summary>
        /// A child process that takes the lock as the publisher does (a share mode on Windows; flock elsewhere, which .NET's
        /// FileShare.None also takes there), says so, and waits to be killed.
        /// </summary>
        static ProcessStartInfo LockHolder(string lockPath)
        {
            var startInfo = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", $"$f = [System.IO.File]::Open('{lockPath}', 'OpenOrCreate', 'ReadWrite', 'None'); [Console]::Out.WriteLine('locked'); [Console]::Out.Flush(); Start-Sleep -Seconds 600"])
                : new ProcessStartInfo("perl", ["-e", "use Fcntl qw(:flock); open(my $f, '>>', $ARGV[0]) or die; flock($f, LOCK_EX) or die; $| = 1; print \"locked\\n\"; sleep 600;", lockPath]);
            startInfo.RedirectStandardOutput = true;
            startInfo.UseShellExecute = false;
            return startInfo;
        }

        [Fact]
        public async Task OnWindows_APublishIsAWriteThroughMove_AfterEachNewDirectoryIsFlushed()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows's sequence.");
            var fileSystem = new RecordingLocalFileSystem(LocalFileSystems.ForCurrentPlatform(), root);
            var destination = Destination(fileSystem);
            await destination.ProbeAsync(Token);
            fileSystem.ClearCalls();
            var file = DestinationTestFiles.Write(folder, "PAR1 windows PAR1");

            await destination.CreateFileIfAbsentAsync("LogRecords2/2026/10/21/w.parquet", file.Path, file.Checksums, Token);

            Assert.Equal(
            [
                "CreateDirectory LogRecords2",
                "FlushDirectory .",
                "CreateDirectory LogRecords2/2026",
                "FlushDirectory LogRecords2",
                "CreateDirectory LogRecords2/2026/10",
                "FlushDirectory LogRecords2/2026",
                "CreateDirectory LogRecords2/2026/10/21",
                "FlushDirectory LogRecords2/2026/10",
                "CreateNew _publisher/tmp/<temp>",
                "FlushFile _publisher/tmp/<temp>",
                "TryMoveWriteThrough _publisher/tmp/<temp> LogRecords2/2026/10/21/w.parquet",
            ], fileSystem.Calls);
        }

        [Fact]
        public async Task TheLinkSequence_FlushesEachNewDirectoryThenTheName()
        {
            var fileSystem = new RecordingLocalFileSystem(OperatingSystem.IsWindows() ? new EmulatedUnixLocalFileSystem() : LocalFileSystems.ForCurrentPlatform(), root);
            var destination = Destination(fileSystem);
            await destination.ProbeAsync(Token);
            fileSystem.ClearCalls();
            var file = DestinationTestFiles.Write(folder, "PAR1 links PAR1");

            await destination.CreateFileIfAbsentAsync("LogRecords2/2026/10/21/u.parquet", file.Path, file.Checksums, Token);
            var again = await destination.CreateFileIfAbsentAsync("LogRecords2/2026/10/21/u.parquet", file.Path, file.Checksums, Token);

            Assert.Equal(CreateFileOutcome.AlreadyExists, again.Outcome);
            Assert.Equal(
            [
                "CreateDirectory LogRecords2",
                "FlushDirectory .",
                "CreateDirectory LogRecords2/2026",
                "FlushDirectory LogRecords2",
                "CreateDirectory LogRecords2/2026/10",
                "FlushDirectory LogRecords2/2026",
                "CreateDirectory LogRecords2/2026/10/21",
                "FlushDirectory LogRecords2/2026/10",
                "CreateNew _publisher/tmp/<temp>",
                "FlushFile _publisher/tmp/<temp>",
                "TryLink _publisher/tmp/<temp> LogRecords2/2026/10/21/u.parquet",
                "DeleteFile _publisher/tmp/<temp>",
                "FlushDirectory LogRecords2/2026/10/21",
                "CreateNew _publisher/tmp/<temp>",
                "FlushFile _publisher/tmp/<temp>",
                "TryLink _publisher/tmp/<temp> LogRecords2/2026/10/21/u.parquet",
                "DeleteFile _publisher/tmp/<temp>",
                "FlushDirectory LogRecords2/2026/10/21",
            ], fileSystem.Calls);
        }

        [Fact]
        public async Task TheMarkersSwap_WritesAndFlushesItsCopy_ThenRenamesIt_ThenFlushesTheFolder()
        {
            var linked = new RecordingLocalFileSystem(OperatingSystem.IsWindows() ? new EmulatedUnixLocalFileSystem() : LocalFileSystems.ForCurrentPlatform(), root);
            var destination = Destination(linked);
            await destination.ProbeAsync(Token);
            linked.ClearCalls();
            var version = await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            await destination.ReplaceMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":2}"), version, Token);

            Assert.Equal(
            [
                "DeleteFile _publisher/marker.json.tmp",
                "CreateNew _publisher/marker.json.tmp",
                "FlushFile _publisher/marker.json.tmp",
                "TryLink _publisher/marker.json.tmp _publisher/marker.json",
                "DeleteFile _publisher/marker.json.tmp",
                "FlushDirectory _publisher",
                "DeleteFile _publisher/marker.json.tmp",
                "CreateNew _publisher/marker.json.tmp",
                "FlushFile _publisher/marker.json.tmp",
                "ReplaceWriteThrough _publisher/marker.json.tmp _publisher/marker.json",
                "FlushDirectory _publisher",
            ], linked.Calls);
        }

        [Fact]
        public async Task TheProbe_CreatesTheFolders_AndLeavesNoProbeFile()
        {
            Assert.False(Directory.Exists(root));
            await Destination().ProbeAsync(Token);
            Assert.True(Directory.Exists(Path.Combine(root, "_publisher", "tmp")));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "_publisher", "tmp")));
            Assert.Equal(["marker.lock"], Directory.GetFiles(Path.Combine(root, "_publisher")).Select(Path.GetFileName));
            Assert.Equal(["_publisher"], Directory.GetDirectories(root).Select(Path.GetFileName));
        }

        [Fact]
        public async Task TheProbe_RefusesAFileSystemThatRefusesHardLinks()
        {
            var fileSystem = new RecordingLocalFileSystem(OperatingSystem.IsWindows() ? new EmulatedUnixLocalFileSystem() : LocalFileSystems.ForCurrentPlatform(), root)
            {
                LinkFailure = new IOException("Linking failed: Operation not permitted (errno 1).", 1),
            };
            var exception = await Assert.ThrowsAsync<DestinationException>(() => Destination(fileSystem).ProbeAsync(Token));
            Assert.True(exception.IsPermanent);
            Assert.Contains("hard links", exception.Message);
            Assert.Contains(root, exception.Message);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "_publisher", "tmp")));
        }

        [Fact]
        public async Task TheProbe_RefusesAFileSystemThatReplacesAPublishedName()
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows's move.");
            var fileSystem = new RecordingLocalFileSystem(LocalFileSystems.ForCurrentPlatform(), root) { MoveReplaces = true };
            var exception = await Assert.ThrowsAsync<DestinationException>(() => Destination(fileSystem).ProbeAsync(Token));
            Assert.True(exception.IsPermanent);
            Assert.Contains("replaced a published name", exception.Message);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "_publisher", "tmp")));
        }

        [Fact]
        public async Task TheSweep_DeletesTemporaryFilesOnly()
        {
            var destination = Destination();
            await destination.ProbeAsync(Token);
            var file = DestinationTestFiles.Write(folder, "PAR1 kept PAR1");
            await destination.CreateFileIfAbsentAsync("LogRecords2/2026/10/21/kept.parquet", file.Path, file.Checksums, Token);
            await destination.CreateMarkerAsync(Encoding.UTF8.GetBytes("{\"version\":1}"), Token);
            var temporary = Path.Combine(root, "_publisher", "tmp");
            await File.WriteAllTextAsync(Path.Combine(temporary, "0123456789abcdef0123456789abcdef.tmp"), "left by a crash", Token);
            await File.WriteAllTextAsync(Path.Combine(temporary, "probe-0123456789abcdef-1.tmp"), "left by a probe", Token);
            await File.WriteAllTextAsync(Path.Combine(root, "_publisher", "marker.json.tmp"), "left by a swap", Token);
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;

            Assert.Equal(3, await destination.DeleteLeftoverTemporaryFilesAsync(Token));

            Assert.Equal(before - 3, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            Assert.True(File.Exists(Final("LogRecords2/2026/10/21/kept.parquet")));
            Assert.True(File.Exists(Path.Combine(root, "_publisher", "marker.json")));
            Assert.Empty(Directory.GetFiles(temporary));
            Assert.Equal(0, await destination.DeleteLeftoverTemporaryFilesAsync(Token));
        }

        [Fact]
        public async Task TheSweep_DeletesOnlyThePublishersTemporaryNames()
        {
            var temporary = Path.Combine(root, "_publisher", "tmp");
            Directory.CreateDirectory(temporary);
            await File.WriteAllTextAsync(Path.Combine(temporary, "0123456789abcdef0123456789abcdef.tmp"), "left by a crash", Token);
            await File.WriteAllTextAsync(Path.Combine(temporary, "probe-0123456789abcdef-2.tmp"), "left by a probe", Token);
            await File.WriteAllTextAsync(Path.Combine(temporary, "notes.txt"), "not the publisher's", Token);

            Assert.Equal(2, await Destination().DeleteLeftoverTemporaryFilesAsync(Token));

            Assert.Equal(["notes.txt"], Directory.GetFiles(temporary).Select(Path.GetFileName));
        }

        [Theory]
        [InlineData("_publisher")]
        [InlineData("_publisher/tmp")]
        public async Task ALinkInPlaceOfTheControlOrTemporaryFolder_IsRefused_AndNothingBehindItIsDeleted(string linked)
        {
            var victim = Path.Combine(folder, "victim");
            Directory.CreateDirectory(Path.Combine(victim, "tmp"));
            var victimFile = Path.Combine(victim, "0123456789abcdef0123456789abcdef.tmp");
            var victimTemporaryFile = Path.Combine(victim, "tmp", "0123456789abcdef0123456789abcdef.tmp");
            await File.WriteAllTextAsync(victimFile, "not the publisher's", Token);
            await File.WriteAllTextAsync(victimTemporaryFile, "not the publisher's", Token);
            var link = Path.Combine(root, linked.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            CreateFolderLinkOrSkip(link, victim);
            var destination = Destination();

            var sweep = await Record.ExceptionAsync(() => destination.DeleteLeftoverTemporaryFilesAsync(Token));
            var probe = await Record.ExceptionAsync(() => destination.ProbeAsync(Token));

            Assert.True(File.Exists(victimFile), $"{victimFile} was deleted through the link.");
            Assert.True(File.Exists(victimTemporaryFile), $"{victimTemporaryFile} was deleted through the link.");
            foreach (var exception in new[] { sweep, probe })
            {
                var refused = Assert.IsType<DestinationException>(exception);
                Assert.True(refused.IsPermanent);
                Assert.StartsWith($"{link} is a link (a junction or symbolic link).", refused.Message);
            }
        }

        /// <summary>
        /// Makes <paramref name="link"/> a link to the folder <paramref name="target"/>: a symbolic link, or on Windows
        /// without the privilege for one, a junction; skips the test when neither can be made.
        /// </summary>
        static void CreateFolderLinkOrSkip(string link, string target)
        {
            try
            {
                Directory.CreateSymbolicLink(link, target);
                return;
            }
            catch (Exception exception) when (OperatingSystem.IsWindows() && (exception is IOException || exception is UnauthorizedAccessException))
            {
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Assert.Skip($"Couldn't create a symbolic link: {exception.Message}");
            }
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            mklink.WaitForExit();
            Assert.SkipUnless(mklink.ExitCode == 0 && Directory.Exists(link), $"Couldn't create a symbolic link or a junction: {mklink.StandardError.ReadToEnd()}");
        }

        [Fact]
        public async Task ALongPathPublishes()
        {
            var deepRoot = Path.Combine(folder, new string('d', 120), new string('e', 60));
            var destination = new LocalDestination(deepRoot, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
            var path = $"StatusDataLocations2/2026/10/21/StatusDataLocations2_20261021170000_0a1b2c3d4e5f_stream_0000000000000123456-0000000000000123999_000001.parquet";
            Assert.True(Path.Combine(deepRoot, path).Length > 300);
            var file = DestinationTestFiles.Write(folder, "PAR1 deep PAR1");

            Assert.Equal(CreateFileOutcome.Created, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
            Assert.Equal(CreateFileOutcome.AlreadyExists, (await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
            Assert.True((await destination.GetFileAsync(path, Token)).Checksum.Matches(file.Checksums));
        }

        [Fact]
        public async Task TheProbe_RefusesARootThatCantBeCreated()
        {
            var blocker = Path.Combine(folder, "a-file");
            await File.WriteAllTextAsync(blocker, "not a folder", Token);
            var destination = new LocalDestination(Path.Combine(blocker, "root"), LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(exception.IsPermanent);
            Assert.StartsWith($"Preparing the folder {Path.Combine(blocker, "root")} and its _publisher/tmp/ failed: ", exception.Message);
        }

        [Fact]
        public void TheRootMustBeAFullPath()
        {
            Assert.Throws<ArgumentException>(() => new LocalDestination(Path.Combine("relative", "root"), LocalFileSystems.ForCurrentPlatform(), TimeProvider.System));
        }

        [Fact]
        public async Task ADiskFullOnTheDestination_IsTheDestinationsTransientFailure()
        {
            var fileSystem = new RecordingLocalFileSystem(LocalFileSystems.ForCurrentPlatform(), root);
            var destination = Destination(fileSystem);
            await destination.ProbeAsync(Token);
            fileSystem.CreateNewFailures.Enqueue(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));
            var file = DestinationTestFiles.Write(folder, "PAR1 no room PAR1");

            var exception = await Assert.ThrowsAsync<DestinationException>(() => destination.CreateFileIfAbsentAsync("LogRecords2/2026/10/21/full.parquet", file.Path, file.Checksums, Token));
            Assert.False(exception.IsPermanent);
            Assert.Contains("local destination", exception.Message);
        }
    }
}
