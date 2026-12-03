using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publish cycle crashed after every write, from the first start's to the purge's, on every destination; then a
    /// fresh publisher on the same state and destination publishes until it finds nothing. Every row is published once, at
    /// its group's position; log numbers are consecutive from 1, and every file is in exactly one log; the cursor and the
    /// marker end where the last batch is. The same holds for a location stream, on the local destination. A file already
    /// at the destination is kept when the working directory is lost, and an uploaded log when the restart is another release.
    /// </summary>
    public sealed class PublishCycleCrashTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-crash-tests", Guid.NewGuid().ToString("N"));

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        // Every write, and how many times a cycle of the tests' batches makes it.
        static readonly (FaultPoint Point, int Times)[] Points =
        [
            (FaultPoint.GenerationIntentRecorded, 1), (FaultPoint.GenerationReserved, 1), (FaultPoint.GenerationStartCompleted, 1), (FaultPoint.StreamProgressEnsured, 1),
            (FaultPoint.CycleBuilt, 1), (FaultPoint.CycleRecorded, 1), (FaultPoint.CycleAnnounced, 1), (FaultPoint.DataFileUploaded, 2), (FaultPoint.DataFileMarkedWritten, 2),
            (FaultPoint.LogUploaded, 1), (FaultPoint.LogMarkedWritten, 1), (FaultPoint.MarkerSwapped, 1), (FaultPoint.CycleApplied, 1), (FaultPoint.PurgeChunkDeleted, 1),
        ];

        public static TheoryData<string, FaultPoint, int> Crashes
        {
            get
            {
                var data = new TheoryData<string, FaultPoint, int>();
                foreach (var kind in new[] { "Local", "S3", "AdlsGen2" })
                {
                    foreach (var (point, times) in Points)
                    {
                        for (var occurrence = 1; occurrence <= times; occurrence++)
                        {
                            data.Add(kind, point, occurrence);
                        }
                    }
                }
                return data;
            }
        }

        public static TheoryData<FaultPoint, int> LocationCrashes
        {
            get
            {
                var data = new TheoryData<FaultPoint, int>();
                foreach (var (point, times) in Points)
                {
                    for (var occurrence = 1; occurrence <= times; occurrence++)
                    {
                        data.Add(point, occurrence);
                    }
                }
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Crashes))]
        public async Task ACrashAfterAnyWrite_IsFinishedByAFreshPublisher_PublishingEveryRowOnce(string kind, FaultPoint point, int occurrence)
        {
            var world = PublishWorld.Create(kind, root);
            world.AddBatch(6, ReadPlanScenario.At(1, 0));
            world.AddBatch(4, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1));
            var last = world.AddBatch(5, ReadPlanScenario.At(3, 0), PublishWorld.Stamp.AddSeconds(2));

            // Parts of a few rows each, so a crash can fall between files.
            var crashed = world.Start(targetBytes: 300);
            crashed.Faults.CrashAt = point;
            crashed.Faults.CrashAtOccurrence = occurrence;
            var crash = await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.Equal(point, crash.Point);

            var fresh = world.Start(targetBytes: 300);
            var runs = 0;
            while (await fresh.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++runs < 4, "The fresh publisher kept finding work.");
            }

            Assert.Equal(world.SourceRowIds().Select(id => (id, last)), world.PublishedRows("LogRecords2"));
            var log = world.PublishedLog();
            var logNumbers = log.Select(logged => logged.LogNumber).Distinct().Order().ToList();
            Assert.Equal(Enumerable.Range(1, logNumbers.Count).Select(number => (long)number), logNumbers);
            var dataFiles = world.Published.Keys.Where(path => path.StartsWith("LogRecords2/", StringComparison.Ordinal)).Order().ToList();
            Assert.Equal(dataFiles, log.Where(logged => logged.Event == "file").Select(logged => logged.FilePath).Order());
            Assert.Single(log, logged => logged.Event == "generation_started");
            Assert.Equal(last, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            Assert.Equal(last, (await fresh.Markers.ReadAsync(Token)).Content.Streams["LogRecords2"].LastConsumed.Id);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.Empty(world.State.ManifestEntries);
        }

        [Theory]
        [MemberData(nameof(LocationCrashes))]
        public async Task ACrashAfterAnyWrite_OnALocationStream_IsFinishedByAFreshPublisher_PublishingEveryRowOnce(FaultPoint point, int occurrence)
        {
            const string table = "StatusDataLocations2";
            var world = PublishWorld.Create("Local", root);
            long nextId = 1;
            long last = 0;
            foreach (var (hour, rows, seconds) in new[] { (1, 6, 10), (2, 4, 20), (3, 5, 30) })
            {
                var stamp = PublishWorld.Stamp.AddSeconds(seconds);
                for (var row = 0; row < rows; row++)
                {
                    world.AddRow(table, new Dictionary<string, object> { ["id"] = nextId++, ["DeviceId"] = PublishWorld.DeviceId, ["DateTime"] = ReadPlanScenario.At(hour, row), ["LongLatProcessed"] = true, ["RecordLastChangedUtc"] = stamp });
                }
                last = world.AddStreamEntry(table, rows, stamp, stamp, ReadPlanScenario.At(hour, 0), ReadPlanScenario.At(hour, rows - 1));
            }

            var crashed = world.Start(targetBytes: 300, tables: [table]);
            crashed.Faults.CrashAt = point;
            crashed.Faults.CrashAtOccurrence = occurrence;
            var crash = await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.Equal(point, crash.Point);

            var fresh = world.Start(targetBytes: 300, tables: [table]);
            var runs = 0;
            while (await fresh.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++runs < 4, "The fresh publisher kept finding work.");
            }

            Assert.Equal(Enumerable.Range(1, 15).Select(id => ((object)(long)id, last)), world.PublishedIds(table));
            var log = world.PublishedLog();
            var logNumbers = log.Select(logged => logged.LogNumber).Distinct().Order().ToList();
            Assert.Equal(Enumerable.Range(1, logNumbers.Count).Select(number => (long)number), logNumbers);
            var dataFiles = world.Published.Keys.Where(path => path.StartsWith(table + "/", StringComparison.Ordinal)).Order().ToList();
            Assert.True(dataFiles.Count > 1, $"{dataFiles.Count} file(s): the parts should fall between rows.");
            Assert.Equal(dataFiles, log.Where(logged => logged.Event == "file").Select(logged => logged.FilePath).Order());
            Assert.Single(log, logged => logged.Event == "generation_started");
            Assert.Equal(last, world.State.Progress[(table, "StatusDataLocationService2")]);
            Assert.Equal(last, (await fresh.Markers.ReadAsync(Token)).Content.Streams[table].LastConsumed.Id);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.Empty(world.State.ManifestEntries);
        }

        // A crash after the first data file's rename into place (complete at its name, not yet closed, so no FlushWithClose),
        // then the working directory lost, as a reinstall into a new folder or a lost disk leaves it. The recovery must
        // close that file at its name (the event Snowpipe and Auto Loader's event modes act on) and mark it written.
        [Fact]
        public async Task ALostLocalCopy_OfAFileRenamedIntoPlaceButNotClosed_IsClosedAndKeptByTheRecovery()
        {
            var lake = new FakeAdlsGen2("gcapfakeaccount", "analytics");
            var world = await CycleWorld.CreateAsync(lake.Destination("geotab/analytics"), root);
            var crashed = world.Start();
            var build = await world.BuildAsync(crashed);
            var first = build.DataFiles[0];
            // The day's folder exists already, so the first rename is the one that moves the file into place.
            var target = "geotab/analytics/" + world.PathOf(first);
            lake.SeedDirectory(target[..target.LastIndexOf('/')]);
            using var caller = new CancellationTokenSource();
            lake.Inject(FakeAdlsFault.CrashAfterApplying(caller), request => request.IsRename && request.Path.EndsWith("/" + first.FileName, StringComparison.Ordinal));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => crashed.Committer.CommitAsync(build, caller.Token));
            Assert.NotNull(lake.ContentOf(target));
            Assert.DoesNotContain(lake.Events, entry => entry.Api == "FlushWithClose" && entry.Path == target);
            Directory.Delete(world.WorkingDirectory, recursive: true);

            var fresh = world.Start();
            await world.RecoverAsync(fresh);

            await world.AssertPublishedAsync(build);
            foreach (var file in build.DataFiles)
            {
                var path = "geotab/analytics/" + world.PathOf(file);
                Assert.True(lake.Events.Any(entry => entry.Api == "FlushWithClose" && entry.Path == path), $"{path} was never closed at its name, so no consumer's event mode sees it.");
            }
            Assert.Equal(build.DataFiles.Skip(1).Select(file => file.FileName).Order(StringComparer.Ordinal), world.Rebuilder.Calls.Order(StringComparer.Ordinal));
        }

        // The log's twin: a crash after the log's rename into place, not yet closed, and the publisher restarted as another
        // release, so the log it generates again (another publisher.version in its footer) isn't the one its row records,
        // and the recovery looks the recorded one up at the destination. It must close that log at its name, as it does a
        // data file, or no consumer's event mode sees it.
        [Fact]
        public async Task ALogRenamedIntoPlaceButNotClosed_IsClosedByTheRecovery_WhenThePublisherRestartsAsAnotherRelease()
        {
            var lake = new FakeAdlsGen2("gcapfakeaccount", "analytics");
            var world = await CycleWorld.CreateAsync(lake.Destination("geotab/analytics"), root);
            var crashed = world.Start();
            var build = await world.BuildAsync(crashed);
            var logPath = "geotab/analytics/" + world.LogPathOf(build, build.LogNumber);
            lake.SeedDirectory(logPath[..logPath.LastIndexOf('/')]);
            using var caller = new CancellationTokenSource();
            lake.Inject(FakeAdlsFault.CrashAfterApplying(caller), request => request.IsRename && request.Path.EndsWith(logPath[logPath.LastIndexOf('/')..], StringComparison.Ordinal));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => crashed.Committer.CommitAsync(build, caller.Token));
            Assert.NotNull(lake.ContentOf(logPath));
            Assert.DoesNotContain(lake.Events, entry => entry.Api == "FlushWithClose" && entry.Path == logPath);

            var upgraded = CycleWorld.Identity with { PublisherVersion = "5.3.1.0" };
            var markers = new MarkerStore(world.Destination, upgraded.PublisherVersion, world.Clock);
            var logWriter = new PublicationLogWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default));
            var finisher = new PendingCycleFinisher(world.State, world.State, markers, world.Destination, world.Rebuilder, logWriter, upgraded, new CycleFinishSettings(world.WorkingDirectory, 1), new TestCycleFaults());
            var pending = await world.State.ReadPendingAsync(Token);
            await finisher.FinishAsync(pending.Cycles[0], withoutEffects: false, await markers.ReadAsync(Token), Token);

            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.True(lake.Events.Any(entry => entry.Api == "FlushWithClose" && entry.Path == logPath), $"{logPath} was never closed at its name, so no consumer's event mode sees it.");
        }

        // The same where an object exists only once complete: the file uploaded before the crash, its local copy lost.
        [Theory]
        [InlineData("S3")]
        [InlineData("Local")]
        public async Task ALostLocalCopy_OfAFileUploadedButNotMarkedWritten_IsKeptByTheRecovery(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.DataFileUploaded;
            crashed.Faults.CrashAtOccurrence = 1;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            Directory.Delete(world.WorkingDirectory, recursive: true);

            var fresh = world.Start();
            await world.RecoverAsync(fresh);

            await world.AssertPublishedAsync(build);
            Assert.Equal(2, world.Rebuilder.Calls.Count);
        }

        // A crash after the log's upload, before its row was marked written; the publisher restarted as another release, so
        // the log it generates again carries another publisher.version in its footer. The uploaded log is the cycle's.
        [Theory]
        [InlineData("Local")]
        [InlineData("S3")]
        [InlineData("AdlsGen2")]
        public async Task ALogUploadedBeforeACrash_IsKept_WhenThePublisherRestartsAsAnotherRelease(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.LogUploaded;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));

            var upgraded = CycleWorld.Identity with { PublisherVersion = "5.3.1.0" };
            var markers = new MarkerStore(world.Destination, upgraded.PublisherVersion, world.Clock);
            var logWriter = new PublicationLogWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default));
            var finisher = new PendingCycleFinisher(world.State, world.State, markers, world.Destination, world.Rebuilder, logWriter, upgraded, new CycleFinishSettings(world.WorkingDirectory, 1), new TestCycleFaults());
            var pending = await world.State.ReadPendingAsync(Token);
            await finisher.FinishAsync(pending.Cycles[0], withoutEffects: false, await markers.ReadAsync(Token), Token);

            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.Equal(build.CycleNumber, (await markers.ReadAsync(Token)).Content.CycleNumber);
        }
    }
}
