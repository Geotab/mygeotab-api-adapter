using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// ADLS Gen2 after things go wrong: a crash at every request of a publish and of the probe; the announcement, which
    /// recovery uses without the local copy; the start-up sweep of temporary files; and the probe, its refusals and its
    /// own lost responses. After every request, no final name may hold an incomplete file of the publisher's.
    /// </summary>
    public sealed class AdlsGen2RecoveryTests : IDisposable
    {
        const string Root = "geotab/analytics";
        const string TemporaryFolder = Root + "/" + AdlsGen2Destination.TemporaryFolder;
        readonly string folder = Path.Combine(Path.GetTempPath(), "gcap-destination-tests", Guid.NewGuid().ToString("N"));
        readonly FakeAdlsGen2 store = new("gcapfakeaccount", "analytics");
        readonly AdlsGen2Destination destination;

        public AdlsGen2RecoveryTests()
        {
            Directory.CreateDirectory(folder);
            destination = store.Destination(Root);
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
            Assert.Empty(store.Violations);
            Assert.Empty(store.ContentWritesAtFinalNames);
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string NewDataPath() => $"LogRecords2/2026/10/22/LogRecords2_20261022170000_0a1b2c3d4e5f_stream_{Guid.NewGuid():N}.parquet";

        static string Md5Of(FileChecksums checksums) => Convert.ToBase64String(Convert.FromHexString(checksums.Md5));

        (string Path, FileChecksums Checksums) LocalFile(string content) => DestinationTestFiles.Write(folder, content);

        IEnumerable<string> Shapes => store.Requests.Select(request => request.Shape);

        /// <summary>
        /// Runs <paramref name="operation"/> on a new file system once for each of the requests it makes uninterrupted
        /// (<paramref name="shapes"/>), ending it with a crash at that request, before the store applied it and then
        /// after; then <paramref name="recover"/>, as the next start, with a way to report what's wrong. Returns every
        /// run's failures, with the fake's own checks: nothing sent after the crash, no incomplete file at a final name,
        /// no content written at one, and no deletion outside the temporary folder.
        /// </summary>
        async Task<List<string>> CrashAtEveryRequestAsync(IReadOnlyList<string> shapes, Func<AdlsGen2Destination, CancellationToken, Task> operation, Func<FakeAdlsGen2, Action<string>, Task> recover)
        {
            var failures = new List<string>();
            foreach (var afterApplying in new[] { false, true })
            {
                for (var crashAt = 0; crashAt < shapes.Count; crashAt++)
                {
                    var when = $"A crash {(afterApplying ? "after" : "before")} request {crashAt + 1} ({shapes[crashAt]})";
                    var fake = new FakeAdlsGen2(store.Account, store.FileSystem);
                    using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    var seen = 0;
                    fake.Inject(afterApplying ? FakeAdlsFault.CrashAfterApplying(caller) : FakeAdlsFault.CrashBeforeApplying(caller), _ => seen++ == crashAt);
                    try
                    {
                        await operation(fake.Destination(Root), caller.Token);
                        failures.Add($"{when}: the call went on.");
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    if (fake.Requests.Count != crashAt + 1)
                    {
                        failures.Add($"{when}: {fake.Requests.Count - crashAt - 1} requests were sent after it.");
                    }
                    await recover(fake, failure => failures.Add($"{when}: {failure}"));
                    failures.AddRange(fake.Violations.Select(violation => $"{when}: {violation}"));
                    failures.AddRange(fake.ContentWritesAtFinalNames.Select(write => $"{when}: a content write at a final name: {write}."));
                    failures.AddRange(fake.Deleted.Where(path => path.StartsWith(TemporaryFolder + "/", StringComparison.Ordinal) == false).Select(path => $"{when}: {path} was deleted."));
                }
            }
            return failures;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACrashAtAnyRequestOfAPublish_NeverLeavesAnIncompleteFileAtItsName_AndRecoveryClosesItThere(bool byAnnouncing)
        {
            var bytes = Encoding.UTF8.GetBytes("PAR1 a crash at any request PAR1");
            var file = DestinationTestFiles.Write(folder, bytes);
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var clean = new FakeAdlsGen2(store.Account, store.FileSystem);
            Assert.Equal(CreateFileOutcome.Created, (await clean.Destination(Root).CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token)).Outcome);
            var shapes = clean.Requests.Select(request => request.Shape).ToList();
            // A new day's folder, so every kind of request is in it.
            Assert.Equal(["dfs PUT file", "dfs PATCH append", "dfs PATCH flush", "dfs PUT rename", "dfs PUT directory", "blob HEAD", "dfs PUT rename", "dfs PATCH flush close"], shapes);

            var failures = await CrashAtEveryRequestAsync(shapes, (crashing, token) => crashing.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, token), async (fake, fail) =>
            {
                // The next start: a new process sweeps, then recovers the file, with its local copy or without it.
                var restarted = fake.Destination(Root);
                await restarted.DeleteLeftoverTemporaryFilesAsync(Token);
                var announced = byAnnouncing ? await restarted.AnnounceFileAsync(path, file.Checksums, Token) : DestinationFileState.Absent;
                if (announced.Status == DestinationFileStatus.Absent)
                {
                    // Not at its name: built again, the same bytes, and published.
                    var result = await restarted.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
                    if (result.HoldsFile(file.Checksums) == false)
                    {
                        fail($"the new attempt ended {result.Outcome} with another file.");
                    }
                }
                else if (announced.Holds(file.Checksums) == false)
                {
                    fail("the announcement found another file.");
                }
                if (fake.ContentOf(target) is not { } content || content.AsSpan().SequenceEqual(bytes) == false)
                {
                    fail("the name doesn't hold the file.");
                }
                var atName = fake.Events.Where(entry => entry.Path == target).ToList();
                if (atName.Count == 0 || atName[^1] != ("FlushWithClose", target, bytes.Length))
                {
                    fail($"the name's last event is {(atName.Count == 0 ? "none" : atName[^1].Api)}, not FlushWithClose.");
                }
                if (atName.Any(entry => entry.Api == "FlushWithClose" && entry.ContentLength != bytes.Length))
                {
                    fail("a FlushWithClose at the name has another length.");
                }
                if (fake.TemporaryFiles.Count > 0)
                {
                    fail($"{string.Join(", ", fake.TemporaryFiles)} left.");
                }
            });

            Assert.Empty(failures);
        }

        [Fact]
        public async Task ACrashAtAnyRequestOfTheProbe_LeavesOnlyTemporaryFiles_WhichTheSweepDeletes()
        {
            var clean = new FakeAdlsGen2(store.Account, store.FileSystem);
            await clean.Destination(Root).ProbeAsync(Token);
            var shapes = clean.Requests.Select(request => request.Shape).ToList();
            Assert.Equal(["dfs PUT directory", "blob HEAD", "dfs PUT file", "dfs PUT rename", "dfs DELETE"], shapes);

            var failures = await CrashAtEveryRequestAsync(shapes, (crashing, token) => crashing.ProbeAsync(token), async (fake, fail) =>
            {
                await fake.Destination(Root).DeleteLeftoverTemporaryFilesAsync(Token);
                if (fake.Files.Count > 0)
                {
                    fail($"{string.Join(", ", fake.Files)} left after the sweep.");
                }
            });

            Assert.Empty(failures);
        }

        [Fact]
        public async Task AnAnnouncement_ClosesThisFileAgainOnTheETagRead_AndOnlyReadsAnythingElse()
        {
            var path = NewDataPath();
            var target = $"{Root}/{path}";
            var file = LocalFile("PAR1 announced again PAR1");
            await destination.CreateFileIfAbsentAsync(path, file.Path, file.Checksums, Token);
            var published = store.ETagOf(target);
            store.ClearRequests();

            var announced = await destination.AnnounceFileAsync(path, file.Checksums, Token);

            Assert.True(announced.Holds(file.Checksums));
            Assert.Equal(["blob HEAD", "dfs PATCH flush close"], Shapes);
            var close = store.Requests[1];
            Assert.Equal(target, close.Path);
            Assert.Equal(published, close.Header("If-Match"));
            Assert.Equal(file.Checksums.SizeBytes.ToString(CultureInfo.InvariantCulture), close.Query["position"]);
            Assert.Equal(Md5Of(file.Checksums), close.Header("x-ms-content-md5"));
            Assert.Equal(2, store.Events.Count(entry => entry == ("FlushWithClose", target, file.Checksums.SizeBytes)));

            store.ClearRequests();
            var other = LocalFile("PAR1 another file PAR1");
            var untouched = await destination.AnnounceFileAsync(path, other.Checksums, Token);
            Assert.False(untouched.Holds(other.Checksums));
            Assert.True(untouched.Checksum.Matches(file.Checksums));
            Assert.Equal(["blob HEAD"], Shapes);

            store.ClearRequests();
            Assert.Equal(DestinationFileState.Absent, await destination.AnnounceFileAsync(NewDataPath(), file.Checksums, Token));
            Assert.Equal(["blob HEAD"], Shapes);
        }

        [Fact]
        public async Task TheSweep_DeletesTheTemporaryFilesInItsFolder_OverEveryPage_AndNothingElse()
        {
            store.ListPageSize = 2;
            var leftovers = Enumerable.Range(1, 5).Select(i => $"{TemporaryFolder}/{i:x32}.tmp").ToList();
            foreach (var leftover in leftovers)
            {
                store.Seed(leftover, Encoding.UTF8.GetBytes("PAR1 left by a crash"));
            }
            string[] kept = [$"{TemporaryFolder}/notes.txt", $"{TemporaryFolder}/sub/deeper.tmp", $"{Root}/_publisher/marker.json", $"{Root}/LogRecords2/2026/10/22/kept.tmp"];
            foreach (var path in kept)
            {
                store.Seed(path, Encoding.UTF8.GetBytes("PAR1 not a leftover PAR1"));
            }

            Assert.Equal(5, await destination.DeleteLeftoverTemporaryFilesAsync(Token));

            // Seven names in the folder, two to a page, then each leftover's delete.
            Assert.Equal(["dfs GET filesystem", "dfs GET filesystem", "dfs GET filesystem", "dfs GET filesystem", "dfs DELETE", "dfs DELETE", "dfs DELETE", "dfs DELETE", "dfs DELETE"], Shapes);
            Assert.All(store.Requests.Take(4), request =>
            {
                Assert.Equal(TemporaryFolder, request.Query["directory"]);
                Assert.Equal("false", request.Query["recursive"]);
            });
            Assert.Equal(leftovers, store.Deleted);
            Assert.Equal(kept.Order(StringComparer.Ordinal), store.Files);
        }

        [Fact]
        public async Task TheSweep_OfAFolderNotThereYet_DeletesNothing()
        {
            Assert.Equal(0, await destination.DeleteLeftoverTemporaryFilesAsync(Token));
            Assert.Equal(["dfs GET filesystem"], Shapes);
        }

        [Fact]
        public async Task TheSweep_RefusedItsListingOrItsDeletes_IsAPermanentFailure_WithTheRightsHint()
        {
            var leftover = $"{TemporaryFolder}/{1:x32}.tmp";
            store.Seed(leftover, Encoding.UTF8.GetBytes("PAR1 left by a crash"));
            store.CanRead = false;
            var unlisted = await Assert.ThrowsAsync<DestinationException>(() => destination.DeleteLeftoverTemporaryFilesAsync(Token));
            Assert.True(unlisted.IsPermanent);
            Assert.StartsWith($"Listing analytics/{TemporaryFolder} on ADLS Gen2 account gcapfakeaccount failed: 403 AuthorizationPermissionMismatch", unlisted.Message);
            Assert.Contains("Storage Blob Data Contributor", unlisted.Message);

            store.CanRead = true;
            store.CanDelete = false;
            var undeleted = await Assert.ThrowsAsync<DestinationException>(() => destination.DeleteLeftoverTemporaryFilesAsync(Token));
            Assert.True(undeleted.IsPermanent);
            Assert.StartsWith($"Deleting the temporary file analytics/{leftover} on ADLS Gen2 account gcapfakeaccount failed: 403 AuthorizationPermissionMismatch", undeleted.Message);
            Assert.Equal([leftover], store.TemporaryFiles);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheProbe_CreatesTheTemporaryFolder_ReadsTheMarkersProperties_ThenCreatesRenamesAndDeletesAFileThere(bool documentedStatuses)
        {
            store.DocumentedStatuses = documentedStatuses;

            await destination.ProbeAsync(Token);

            Assert.Equal(["dfs PUT directory", "blob HEAD", "dfs PUT file", "dfs PUT rename", "dfs DELETE"], Shapes);
            var requests = store.Requests;
            Assert.Equal(TemporaryFolder, requests[0].Path);
            Assert.Equal("*", requests[0].Header("If-None-Match"));
            Assert.Equal($"{Root}/_publisher/marker.json", requests[1].Path);
            Assert.Matches($"^{Regex.Escape(TemporaryFolder)}/probe-[0-9a-f]{{16}}\\.tmp$", requests[2].Path);
            Assert.Equal("*", requests[2].Header("If-None-Match"));
            Assert.Equal(requests[2].Path.Replace(".tmp", "-renamed.tmp"), requests[3].Path);
            Assert.Equal($"/analytics/{requests[2].Path}", requests[3].Header("x-ms-rename-source"));
            Assert.Equal("*", requests[3].Header("If-None-Match"));
            Assert.Equal(requests[3].Path, requests[4].Path);
            Assert.Empty(store.Files);

            // The folder is there now, and its create's failed condition is fine.
            store.ClearRequests();
            await destination.ProbeAsync(Token);
            Assert.Equal(["dfs PUT directory", "blob HEAD", "dfs PUT file", "dfs PUT rename", "dfs DELETE"], Shapes);
            Assert.Empty(store.Files);
        }

        [Fact]
        public async Task TheProbe_RefusesAMissingFileSystem_AndDeniedWritesReadsRenamesAndDeletes()
        {
            store.FileSystemExists = false;
            var missing = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(missing.IsPermanent);
            Assert.Contains("404 FilesystemNotFound", missing.Message);
            Assert.Contains("doesn't exist in account gcapfakeaccount", missing.Message);

            store.FileSystemExists = true;
            store.CanWrite = false;
            var denied = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(denied.IsPermanent);
            Assert.StartsWith($"Creating the folder analytics/{TemporaryFolder} on ADLS Gen2 account gcapfakeaccount failed: 403 AuthorizationPermissionMismatch", denied.Message);
            Assert.Contains("Storage Blob Data Contributor", denied.Message);

            store.CanWrite = true;
            store.CanRead = false;
            var unreadable = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(unreadable.IsPermanent);
            Assert.StartsWith($"Reading the properties of analytics/{Root}/_publisher/marker.json", unreadable.Message);
            Assert.Contains("403 AuthorizationPermissionMismatch", unreadable.Message);

            store.CanRead = true;
            store.CanRename = false;
            var unrenamed = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(unrenamed.IsPermanent);
            Assert.StartsWith($"Renaming the probe file analytics/{TemporaryFolder}/probe-", unrenamed.Message);
            Assert.Contains("403 AuthorizationPermissionMismatch", unrenamed.Message);
            Assert.Contains("Storage Blob Data Contributor", unrenamed.Message);
            // Its file is deleted.
            Assert.Empty(store.Files);

            store.CanRename = true;
            store.CanDelete = false;
            var undeleted = await Assert.ThrowsAsync<DestinationException>(() => destination.ProbeAsync(Token));
            Assert.True(undeleted.IsPermanent);
            Assert.StartsWith($"Deleting the probe file analytics/{TemporaryFolder}/probe-", undeleted.Message);
            Assert.Contains("Storage Blob Data Contributor", undeleted.Message);
            Assert.Single(store.TemporaryFiles);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheProbe_ToleratesItsOwnLostResponses_AndLeavesNothing(bool renameChecksSourceFirst)
        {
            for (var lost = 0; lost < 5; lost++)
            {
                var fake = new FakeAdlsGen2(store.Account, store.FileSystem) { RenameChecksSourceFirst = renameChecksSourceFirst };
                var seen = 0;
                fake.Inject(FakeAdlsFault.DropAfterApplying, _ => seen++ == lost);

                await fake.Destination(Root).ProbeAsync(Token);

                // The five requests and the SDK's retry of the one whose response was lost.
                Assert.Equal(6, fake.Requests.Count);
                Assert.Empty(fake.Files);
            }
        }
    }
}
