using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A cycle's commit and its recovery on every destination: the steps in order; a cycle that publishes nothing; a
    /// crash after every write, then a fresh publisher that loses nothing, makes no second name and writes one log per
    /// number; a name holding the file's checksum counts as written, one holding other content stops; a torn or lost
    /// local copy is rebuilt, never uploaded; and the log describes a rebuilt file whichever attempt rebuilt it.
    /// </summary>
    public sealed class CycleCommitterTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-cycle-tests", Guid.NewGuid().ToString("N"));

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

        public static TheoryData<string> Destinations => new() { "Local", "S3", "AdlsGen2" };

        public static TheoryData<string, FaultPoint, int> Crashes
        {
            get
            {
                var data = new TheoryData<string, FaultPoint, int>();
                (FaultPoint Point, int Times)[] points =
                [
                    (FaultPoint.CycleRecorded, 1), (FaultPoint.CycleAnnounced, 1), (FaultPoint.DataFileUploaded, 3), (FaultPoint.DataFileMarkedWritten, 3),
                    (FaultPoint.LogUploaded, 1), (FaultPoint.LogMarkedWritten, 1), (FaultPoint.MarkerSwapped, 1), (FaultPoint.CycleApplied, 1), (FaultPoint.PurgeChunkDeleted, 1),
                ];
                foreach (var kind in new[] { "Local", "S3", "AdlsGen2" })
                {
                    foreach (var (point, times) in points)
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

        // The published log is the one generated from the cycle's files as published, with these files' rows.
        async Task AssertLogDescribesAsync(CycleWorld world, CycleBuild build, IReadOnlyDictionary<string, long> rows)
        {
            var generation = build.Marker.Content.Generation;
            var token = build.Marker.Content.GenerationToken;
            var files = build.DataFiles.Select(file => new PendingFileRow(0, build.CycleNumber, PendingFileRole.Data, world.PathOf(file), file.TableName, file.Kind, file.StreamServiceId, file.PositionFirst, file.PositionLast,
                null, null, file.PartNumber, file.Built.KeyFrom, file.Built.KeyTo, file.ReadBounds, rows.TryGetValue(file.FileName, out var count) ? count : file.Built.RowCount, 0, string.Empty, string.Empty, PendingFileState.Written)).ToList();
            var cycle = new PendingCycleRow(build.CycleNumber, Guid.Empty, build.LogNumber, generation, token, string.Empty, string.Empty, new CycleLogEvents(world.Clock.GetUtcNow().UtcDateTime, []).ToJson());
            var expected = new PublicationLogWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default))
                .Write(Path.Combine(root, Guid.NewGuid().ToString("N") + ".parquet"), CycleWorld.Identity.LogIdentity(generation, token), build.LogNumber, PendingCycleFinisher.GetLogEvents(cycle, files));
            Assert.True((await world.Destination.GetFileAsync(world.LogPathOf(build, build.LogNumber), Token)).Holds(LocalCopies.Checksums(expected)), "The published log doesn't describe the files as published.");
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ACycle_CommitsInOrder_AndLeavesTheMarkerTheProgressAndTheManifestAsPublished(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var publisher = world.Start();
            var build = await world.BuildAsync(publisher);
            var marker = await publisher.Committer.CommitAsync(build, Token);

            FaultPoint[] file = [FaultPoint.DataFileUploaded, FaultPoint.DataFileMarkedWritten];
            Assert.Equal(
                [FaultPoint.CycleRecorded, FaultPoint.CycleAnnounced, .. file, .. file, .. file, FaultPoint.LogUploaded, FaultPoint.LogMarkedWritten, FaultPoint.MarkerSwapped, FaultPoint.CycleApplied, FaultPoint.PurgeChunkDeleted],
                publisher.Faults.Points);
            Assert.Equal(build.CycleNumber, marker.Content.CycleNumber);
            await world.AssertPublishedAsync(build);
            Assert.Empty(world.Rebuilder.Calls);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task FourUploadsAtOnce_PublishTheSameCycle(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var publisher = world.Start(CycleFinishSettings.DefaultUploadParallelism);
            var build = await world.BuildAsync(publisher, dataFiles: 9);
            await publisher.Committer.CommitAsync(build, Token);
            await world.AssertPublishedAsync(build);
            Assert.Equal(9, publisher.Faults.Points.Count(point => point == FaultPoint.DataFileMarkedWritten));
        }

        [Fact]
        public async Task ACycleThatPublishesNothing_AppliesItsEffectsAndLeavesTheMarkerAlone()
        {
            var world = await CycleWorld.CreateAsync("Local", root);
            var publisher = world.Start();
            var before = await publisher.Markers.ReadAsync(Token);
            var build = await world.BuildAsync(publisher, dataFiles: 0);
            var marker = await publisher.Committer.CommitAsync(build, Token);

            Assert.Equal([FaultPoint.CycleAppliedWithoutFiles, FaultPoint.PurgeChunkDeleted], publisher.Faults.Points);
            Assert.Equal(before.StoreVersion, marker.StoreVersion);
            Assert.Equal(before.StoreVersion, (await publisher.Markers.ReadAsync(Token)).StoreVersion);
            Assert.Equal(build.Effects.Streams[0].LastConsumed.Id, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            Assert.Empty(world.State.ManifestEntries);
            Assert.Equal(build.Marker.Content.LogNumber, (await world.State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
        }

        [Theory]
        [MemberData(nameof(Crashes))]
        public async Task ACrashAfterAnyWrite_IsFinishedByAFreshPublisher_LosingNothingAndNamingNothingTwice(string kind, FaultPoint point, int occurrence)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = point;
            crashed.Faults.CrashAtOccurrence = occurrence;
            var build = await world.BuildAsync(crashed);
            var crash = await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            Assert.Equal(point, crash.Point);

            var fresh = world.Start();
            await world.RecoverAsync(fresh);
            await world.AssertPublishedAsync(build);
            Assert.Empty(world.Rebuilder.Calls);

            // A second start finds nothing left to do.
            var again = world.Start();
            await world.RecoverAsync(again);
            Assert.DoesNotContain(again.Faults.Points, reached => reached != FaultPoint.PurgeChunkDeleted);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ANameHoldingTheFilesChecksum_CountsAsWritten(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var publisher = world.Start();
            var build = await world.BuildAsync(publisher);
            var first = build.DataFiles[0];
            Assert.Equal(CreateFileOutcome.Created, (await world.Destination.CreateFileIfAbsentAsync(world.PathOf(first), first.Built.Path, LocalCopies.Checksums(first.Built), Token)).Outcome);

            await publisher.Committer.CommitAsync(build, Token);
            await world.AssertPublishedAsync(build);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ANameHoldingOtherContent_StopsThePublisher_AndTheCycleStaysPending(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var publisher = world.Start();
            var build = await world.BuildAsync(publisher);
            var other = Path.Combine(root, "other.parquet");
            var otherBuilt = CycleWorld.WriteLocal(other, Encoding.UTF8.GetBytes("someone else's file"), 1);
            await world.Destination.CreateFileIfAbsentAsync(world.PathOf(build.DataFiles[1]), other, LocalCopies.Checksums(otherBuilt), Token);

            var stop = await Assert.ThrowsAsync<PublisherStopException>(() => publisher.Committer.CommitAsync(build, Token));
            Assert.Contains(world.PathOf(build.DataFiles[1]), stop.Message);
            Assert.Single((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.Equal(build.Marker.Content.CycleNumber, (await publisher.Markers.ReadAsync(Token)).Content.CycleNumber);
            Assert.DoesNotContain(FaultPoint.MarkerSwapped, publisher.Faults.Points);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task AMarkerChangedAfterStepOne_StopsThePublisher_UnannouncedAndUnpublished(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleRecorded;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            var other = world.Start();
            var current = await other.Markers.ReadAsync(Token);
            await other.Markers.SwapAsync(current, current.Content with { Source = "another_db" }, Token);

            var fresh = world.Start();
            var stop = await Assert.ThrowsAsync<PublisherStopException>(() => world.RecoverAsync(fresh));
            Assert.Contains("marker changed after cycle 1 was recorded", stop.Message);
            Assert.Null((await fresh.Markers.ReadAsync(Token)).Content.AnnouncedCycleId);
            foreach (var file in build.DataFiles)
            {
                Assert.Equal(DestinationFileStatus.Absent, (await world.Destination.GetFileAsync(world.PathOf(file), Token)).Status);
            }
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ATornLocalCopy_IsRebuilt_NeverUploaded(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleRecorded;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            var torn = build.DataFiles[1].Built.Path;
            await File.WriteAllBytesAsync(torn, (await File.ReadAllBytesAsync(torn, Token))[..5], Token);

            var fresh = world.Start();
            await world.RecoverAsync(fresh);
            Assert.Equal([build.DataFiles[1].FileName], world.Rebuilder.Calls);
            await world.AssertPublishedAsync(build);
            Assert.DoesNotContain(FaultPoint.LogRegeneratedRecorded, fresh.Faults.Points);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ALostLocalCopyRebuiltWithOtherRows_IsLoggedAsRebuilt(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleRecorded;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            var lost = build.DataFiles[0];
            File.Delete(lost.Built.Path);
            var newer = Encoding.UTF8.GetBytes("part 1 again, with a row a later batch updated meanwhile");
            world.Rebuilder.Contents[lost.FileName] = (newer, 11);

            var fresh = world.Start();
            await world.RecoverAsync(fresh);
            Assert.Contains(FaultPoint.RebuiltFileRecorded, fresh.Faults.Points);
            Assert.Contains(FaultPoint.LogRegeneratedRecorded, fresh.Faults.Points);
            await world.AssertPublishedAsync(build, new Dictionary<string, byte[]> { [lost.FileName] = newer });
            await AssertLogDescribesAsync(world, build, new Dictionary<string, long> { [lost.FileName] = 11 });
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ACrashAfterARebuiltFilesRowWasUpdated_StillLogsTheRebuiltFile(string kind)
        {
            var world = await CycleWorld.CreateAsync(kind, root);
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleRecorded;
            var build = await world.BuildAsync(crashed);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Committer.CommitAsync(build, Token));
            var lost = build.DataFiles[2];
            File.Delete(lost.Built.Path);
            world.Rebuilder.Contents[lost.FileName] = (Encoding.UTF8.GetBytes("part 3 again, one row fewer"), 29);

            // The rebuild is recorded, then the publisher crashes before the log is generated again.
            var rebuilding = world.Start();
            rebuilding.Faults.CrashAt = FaultPoint.RebuiltFileRecorded;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => world.RecoverAsync(rebuilding));

            // The next start finds the rebuilt copy intact, uploads it without building it again, and still logs it as
            // rebuilt.
            var fresh = world.Start();
            await world.RecoverAsync(fresh);
            Assert.Single(world.Rebuilder.Calls);
            Assert.Contains(FaultPoint.LogRegeneratedRecorded, fresh.Faults.Points);
            await world.AssertPublishedAsync(build);
            await AssertLogDescribesAsync(world, build, new Dictionary<string, long> { [lost.FileName] = 29 });
        }
    }
}
