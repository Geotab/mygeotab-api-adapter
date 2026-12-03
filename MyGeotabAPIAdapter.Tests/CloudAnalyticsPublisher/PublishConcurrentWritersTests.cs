using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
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
    /// Two live copies of one adapter service, through whole cycles: the publisher holds the tables that service
    /// writes, its stream switched on or off and its tables' runs, publishes the rest, warns naming both machines, and
    /// resumes by itself once one copy stops. A copy that starts while a cycle is built has the cycle built again, even
    /// when the other copy has stopped by then.
    /// </summary>
    public sealed class PublishConcurrentWritersTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-concurrent-writers-tests", Guid.NewGuid().ToString("N"));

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

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        // A second copy of the service, on ADAPTER-2, enabled and refreshing its writer status beside ADAPTER-1's.
        static WriterStatusRow SecondCopy(string service = "LogRecordProcessor2") => new(service, "ADAPTER-2", true, PublishWorld.Stamp, PublishWorld.Stamp, null, PublishWorld.Stamp);

        static long Cursor(PublishWorld world, string table) => world.State.Progress.GetValueOrDefault((table, GcapStreamCatalog.GetByTableName(table).ServiceId));

        static bool Holds(PublishWorld world, string table) => world.Published.Keys.Any(key => key.StartsWith($"{table}/", StringComparison.Ordinal));

        // A BinaryData2 row and its batch: a stream of another service.
        static void AddBinaryData(PublishWorld world)
        {
            var stamp = PublishWorld.Stamp;
            var key = Utc(2025, 3, 1, 1);
            world.AddRow("BinaryData2", new Dictionary<string, object> { ["id"] = new Guid("00000000-0000-0000-0000-000000000001"), ["GeotabId"] = "b1", ["ControllerId"] = "controller", ["Data"] = new byte[] { 1, 2 }, ["DateTime"] = key, ["DeviceId"] = PublishWorld.DeviceId, ["RecordCreationTimeUtc"] = stamp });
            world.AddStreamEntry("BinaryData2", 1, stamp, stamp, key, key);
        }

        [Fact]
        public async Task TwoLiveCopiesOfAService_HoldItsTables_AndOneStopping_ResumesThem()
        {
            var world = PublishWorld.Create("Local", root);
            world.State.AddWriterStatus(SecondCopy());
            var batch = world.AddBatch(2, Utc(2025, 3, 1));
            AddBinaryData(world);
            var publisher = world.Start(tables: ["LogRecords2", "BinaryData2"], initialExport: ExportStart.All);
            using var capture = new LogLineCapture(typeof(WriterGapWatch));

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));

            // The other service's stream and export publish; LogRecords2's stream, cursor and export stay put.
            Assert.True(Holds(world, "BinaryData2"));
            Assert.False(Holds(world, "LogRecords2"));
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            var export = world.State.ExportRuns.Single(run => run.TableName == "LogRecords2");
            Assert.Equal((RunState.Registered, 1, 0L), (export.State, export.NextChunkNumber, export.RecordsWritten));
            Assert.Contains(capture.Lines, line => line.StartsWith("WARN|LogRecordProcessor2 runs on more than one copy of the adapter: on ADAPTER-1 and ADAPTER-2, ", StringComparison.Ordinal)
                && line.Contains("the publisher holds LogRecords2 until only one copy runs", StringComparison.Ordinal));

            // ADAPTER-2's copy stops cleanly: the next cycle publishes the backlog, and says publishing resumes.
            world.State.SetWriterStatus(SecondCopy() with { StoppedUtc = PublishWorld.Stamp });
            await publisher.Cycle.RunAsync(Token);

            Assert.True(Holds(world, "LogRecords2"));
            Assert.Equal(batch, Cursor(world, "LogRecords2"));
            Assert.Contains("INFO|LogRecordProcessor2 runs on one copy again (ADAPTER-1): publishing LogRecords2 resumes.", capture.Lines);
        }

        [Fact]
        public async Task AHeldServicesSwitchedOffTable_IsntConsumedUnread_UntilItsHoldLifts()
        {
            var world = PublishWorld.Create("Local", root);
            world.State.AddWriterStatus(SecondCopy());
            var batch = world.AddBatch(2, Utc(2025, 3, 1));
            AddBinaryData(world);
            // LogRecords2 is switched off: its stream is consumed unread, once its service isn't held.
            var publisher = world.Start(tables: ["BinaryData2"]);

            await publisher.Cycle.RunAsync(Token);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Null(world.State.PublishedTable("LogRecords2").SkippedKeyMin);

            world.State.SetWriterStatus(SecondCopy() with { StoppedUtc = PublishWorld.Stamp });
            await publisher.Cycle.RunAsync(Token);
            Assert.Equal(batch, Cursor(world, "LogRecords2"));
            Assert.Equal(Utc(2025, 3, 1), world.State.PublishedTable("LogRecords2").SkippedKeyMin);
        }

        [Fact]
        public async Task ASecondCopyStartingWhileTheCycleIsBuilt_DiscardsTheBuild_AndTheNextCycleHolds()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(2, Utc(2025, 3, 1));
            var publisher = world.Start();
            var started = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && started == false)
                {
                    started = true;
                    world.State.AddWriterStatus(SecondCopy());
                }
            };

            Assert.Equal(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));

            // Nothing recorded, moved or published.
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Empty(world.Published);

            // The next cycle holds LogRecords2.
            await publisher.Cycle.RunAsync(Token);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.False(Holds(world, "LogRecords2"));
        }

        // A rolling deploy whose whole overlap falls within one cycle: the new copy on ADAPTER-2 starts after the cycle's
        // start read and commits batch y, which the build reads, while the old copy on ADAPTER-1 holds the lower id x
        // open; then the old copy commits x and stops cleanly before the re-read, which finds one live copy. The build is
        // discarded all the same, and the next cycle publishes x and y.
        [Fact]
        public async Task ACopyStartingWhileTheCycleIsBuilt_AsTheOtherStopsCleanly_DiscardsTheBuild_SoNoBatchIsPassed()
        {
            var world = PublishWorld.Create("Local", root);
            // Room below y for x.
            world.State.SetIssuedIdentity(10);
            var y = world.AddBatch(2, Utc(2025, 3, 1));
            var publisher = world.Start();
            long x = 0;
            var started = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && started == false)
                {
                    started = true;
                    // The new copy recorded its writer status before it wrote y.
                    world.State.AddWriterStatus(SecondCopy());
                    world.State.SetIssuedIdentity(9);
                    x = world.AddBatch(3, Utc(2025, 3, 2));
                    world.State.SetIssuedIdentity(y);
                    world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, PublishWorld.Stamp, PublishWorld.Stamp, PublishWorld.Stamp, PublishWorld.Stamp));
                }
            };
            using var capture = new LogLineCapture(typeof(PublishCycle));

            Assert.Equal(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));

            Assert.True(x < y);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Empty(world.Published);
            Assert.Contains("INFO|LogRecordProcessor2 started on ADAPTER-2 while the cycle was built; the cycle is built again.", capture.Lines);

            // One copy runs: the next cycle reads both batches.
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(y, Cursor(world, "LogRecords2"));
            Assert.Equal(5, world.PublishedRows("LogRecords2").Count);
        }

        // A copy whose whole life falls within one build: the new copy on ADAPTER-2 starts after the cycle's start
        // read, commits batch y, which the build reads, while the old copy on ADAPTER-1 holds the lower id x open, and
        // stops cleanly before the re-read; the old copy commits x and stays live. At the re-read one copy is live, on
        // a machine live at the start, but ADAPTER-2's status shows a heartbeat and a clean stop after the start's
        // clock, so the build is discarded all the same, and the next cycle publishes x and y.
        [Fact]
        public async Task ACopyStartingAndStoppingWhileTheCycleIsBuilt_AsTheOtherStaysLive_DiscardsTheBuild_SoNoBatchIsPassed()
        {
            var world = PublishWorld.Create("Local", root);
            // Room below y for x.
            world.State.SetIssuedIdentity(10);
            var y = world.AddBatch(2, Utc(2025, 3, 1));
            var publisher = world.Start();
            long x = 0;
            var started = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && started == false)
                {
                    started = true;
                    // The new copy recorded its writer status before it wrote y, and its clean stop after, all by the
                    // database's clock, after the start read it.
                    var after = world.Source.DatabaseUtcNow.AddSeconds(30);
                    world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", true, PublishWorld.Stamp, after, after, after));
                    world.State.SetIssuedIdentity(9);
                    x = world.AddBatch(3, Utc(2025, 3, 2));
                    world.State.SetIssuedIdentity(y);
                    world.Source.DatabaseUtcNow = after.AddSeconds(30);
                }
            };
            using var capture = new LogLineCapture(typeof(PublishCycle));

            Assert.Equal(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));

            Assert.True(x < y);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Empty(world.Published);
            Assert.Contains("INFO|LogRecordProcessor2 started on ADAPTER-2 while the cycle was built; the cycle is built again.", capture.Lines);

            // ADAPTER-2 stopped before this cycle's start: it reads both batches.
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(y, Cursor(world, "LogRecords2"));
            Assert.Equal(5, world.PublishedRows("LogRecords2").Count);
        }

        // A copy that starts after the cycle's start read with the service switched on, commits batch y, which the
        // build reads, while the copy on ADAPTER-1 holds the lower id x open, and is then restarted with the service
        // switched off, all before the re-read. The restart overwrites its writer status, so at the re-read it's
        // switched off and isn't live; but its start, by the database's clock, is after the cycle's start, so the
        // build is discarded all the same, and the next cycle publishes x and y.
        [Fact]
        public async Task ACopyWritingAndRestartingSwitchedOffWhileTheCycleIsBuilt_DiscardsTheBuild_SoNoBatchIsPassed()
        {
            var world = PublishWorld.Create("Local", root);
            // Room below y for x.
            world.State.SetIssuedIdentity(10);
            var y = world.AddBatch(2, Utc(2025, 3, 1));
            var publisher = world.Start();
            long x = 0;
            var started = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && started == false)
                {
                    started = true;
                    var after = world.Source.DatabaseUtcNow.AddSeconds(30);
                    world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", true, after, after, null, after));
                    world.State.SetIssuedIdentity(9);
                    x = world.AddBatch(3, Utc(2025, 3, 2));
                    world.State.SetIssuedIdentity(y);
                    // The restart: switched off, its start, heartbeat and announced tracking refresh after the start's
                    // clock.
                    var restarted = after.AddSeconds(30);
                    world.Source.TrackingRows.RemoveAll(row => row.ServiceId == "LogRecordProcessor2");
                    world.Source.TrackingRows.Add(new TrackingRow("LogRecordProcessor2", "ADAPTER-2", restarted));
                    world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", false, restarted, restarted, null, restarted));
                    world.Source.DatabaseUtcNow = restarted.AddSeconds(30);
                }
            };
            using var capture = new LogLineCapture(typeof(PublishCycle));

            Assert.Equal(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));

            Assert.True(x < y);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Empty(world.Published);
            Assert.Contains("INFO|LogRecordProcessor2 started on ADAPTER-2 while the cycle was built; the cycle is built again.", capture.Lines);

            // ADAPTER-2 is switched off: the next cycle reads both batches.
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(y, Cursor(world, "LogRecords2"));
            Assert.Equal(5, world.PublishedRows("LogRecords2").Count);
        }

        // A copy whose whole life falls within the cycle's start reads: the new copy on ADAPTER-2 records its writer
        // status after the start has read the database's clock, commits batch y and stops cleanly, all before the start
        // reads the statuses, while the copy on ADAPTER-1 holds the lower id x open until the build has read y. The
        // start finds ADAPTER-2 stopped and holds nothing; at the re-read, its heartbeat and clean stop are after the
        // start's clock, because the start reads the clock first, so the build is discarded, and the next cycle
        // publishes x and y. A clock read after the statuses would be newer than the stop, and x would be passed.
        [Fact]
        public async Task ACopyStartingAndStoppingAfterTheStartReadsTheClock_DiscardsTheBuild_SoNoBatchIsPassed()
        {
            var world = PublishWorld.Create("Local", root);
            var publisher = world.Start();
            // A first cycle prepares, so that the next cycle's first read of the tracking rows is its start's, right
            // after its read of the clock.
            Assert.NotEqual(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));
            // Room below y for x.
            world.State.SetIssuedIdentity(10);
            var y = world.AddBatch(2, Utc(2025, 3, 1));
            var stopped = false;
            world.Source.OnReadTrackingRows = () =>
            {
                if (stopped == false)
                {
                    stopped = true;
                    var after = world.Source.DatabaseUtcNow.AddSeconds(30);
                    world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", true, PublishWorld.Stamp, after, after, after));
                    world.Source.DatabaseUtcNow = after.AddSeconds(30);
                }
            };
            long x = 0;
            var built = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && built == false)
                {
                    built = true;
                    world.State.SetIssuedIdentity(9);
                    x = world.AddBatch(3, Utc(2025, 3, 2));
                    world.State.SetIssuedIdentity(y);
                }
            };
            using var capture = new LogLineCapture(typeof(PublishCycle));

            Assert.Equal(CycleOutcome.Rebuild, await publisher.Cycle.RunAsync(Token));

            Assert.True(stopped);
            Assert.True(x < y);
            Assert.Equal(0, Cursor(world, "LogRecords2"));
            Assert.Contains("INFO|LogRecordProcessor2 started on ADAPTER-2 while the cycle was built; the cycle is built again.", capture.Lines);

            // ADAPTER-2 stopped before this cycle's start: it reads both batches.
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(y, Cursor(world, "LogRecords2"));
            Assert.Equal(5, world.PublishedRows("LogRecords2").Count);
        }

        // A copy with the service switched off: the adapter records and refreshes a writer status for every streamed
        // service, switched on or off, every 2 minutes, but a switched-off copy writes no batch of it. Its heartbeat
        // landing while the cycle is built doesn't discard the build: on another machine (the feed split across
        // machines) or on the only one (the table's earlier batches still unpublished).
        [Theory]
        [InlineData("ADAPTER-2")]
        [InlineData("ADAPTER-1")]
        public async Task ASwitchedOffCopyRefreshingItsStatusWhileTheCycleIsBuilt_DoesNotDiscardTheBuild(string machine)
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(2, Utc(2025, 3, 1));
            world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", machine, false, PublishWorld.Stamp, PublishWorld.Stamp, null, PublishWorld.Stamp));
            var publisher = world.Start();
            var refreshed = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && refreshed == false)
                {
                    refreshed = true;
                    var after = world.Source.DatabaseUtcNow.AddSeconds(30);
                    world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", machine, false, PublishWorld.Stamp, after, null, PublishWorld.Stamp));
                    world.Source.DatabaseUtcNow = after.AddSeconds(30);
                }
            };

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));

            Assert.True(refreshed);
            Assert.Equal(2, world.PublishedRows("LogRecords2").Count);
        }

        // A switched-off copy whose host's clock runs ahead of the database's: it started before the cycle, by the
        // database's clock, but its start's tracking refresh, announced in its writer status, carries the host's clock,
        // minutes after the cycle's start. Only its heartbeat lands while the cycle is built, so the build isn't
        // discarded: a copy counts as started since by its start time, on the database's clock.
        [Fact]
        public async Task ASwitchedOffCopyWhoseAnnouncedWriteIsAheadOfTheStartsClock_WithoutARestart_DoesNotDiscardTheBuild()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(2, Utc(2025, 3, 1));
            var ahead = world.Source.DatabaseUtcNow.AddMinutes(5);
            world.Source.TrackingRows.RemoveAll(row => row.ServiceId == "LogRecordProcessor2");
            world.Source.TrackingRows.Add(new TrackingRow("LogRecordProcessor2", "ADAPTER-2", ahead));
            world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", false, ahead, PublishWorld.Stamp, null, PublishWorld.Stamp));
            var publisher = world.Start();
            var refreshed = false;
            publisher.Faults.OnReached = point =>
            {
                if (point == FaultPoint.CycleBuilt && refreshed == false)
                {
                    refreshed = true;
                    var after = world.Source.DatabaseUtcNow.AddSeconds(30);
                    world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", false, ahead, after, null, PublishWorld.Stamp));
                    world.Source.DatabaseUtcNow = after.AddSeconds(30);
                }
            };

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));

            Assert.True(refreshed);
            Assert.Equal(2, world.PublishedRows("LogRecords2").Count);
        }
    }
}
