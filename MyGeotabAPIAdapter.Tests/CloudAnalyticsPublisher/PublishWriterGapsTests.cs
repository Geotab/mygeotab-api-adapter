using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Writer gaps through whole cycles: a copy restarted with the switch off opens a gap at the second cycle that sees
    /// it, whose repair holds while it's open; a copy restarted with the switch on records a writer gap, which ends it.
    /// The ended repair waits until its own stream has a batch above every position it used before the cycle, another
    /// stream's batch not counting, then publishes the rows written unannounced within its keys and stamps at that
    /// batch's id, and logs the gap once, a crash after the cycle's announcement included. A writer status silent for
    /// more than seven days is deleted at a cycle's start, unless it's its service's last announcer.
    /// </summary>
    public sealed class PublishWriterGapsTests : IDisposable
    {
        static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-writer-gaps-tests", Guid.NewGuid().ToString("N"));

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

        static long EpochMicros(DateTime time) => (time - DateTime.UnixEpoch).Ticks / 10;

        // A world whose first cycle consumed LogRecords2's empty batch. A copy on another machine then runs the service
        // with the switch off, which opens a gap at the second cycle that sees it; it stops, and a copy restarts with the
        // switch on, whose writer gap ends the gap at the next cycle's start.
        async Task<(PublishWorld World, Publisher Publisher, ExportRunRow Open, ExportRunRow Ended, long Batch)> EndedAsync()
        {
            var world = PublishWorld.Create("Local", root);
            var batch = world.AddEmptyBatch("LogRecords2");
            var publisher = world.Start();
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var stamp = PublishWorld.Stamp;

            var index = world.Source.TrackingRows.FindIndex(row => row.ServiceId == "LogRecordProcessor2");
            world.Source.TrackingRows[index] = new TrackingRow("LogRecordProcessor2", "ADAPTER-2", stamp.AddMinutes(5));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.State.ExportRuns);
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            var open = Assert.Single(world.State.ExportRuns);

            world.State.AddWriterGap(new WriterGapRow(0, "LogRecordProcessor2", "LogRecords2", "ADAPTER-2", stamp, stamp.AddMinutes(5)));
            world.Source.TrackingRows[index] = new TrackingRow("LogRecordProcessor2", "ADAPTER-2", stamp.AddMinutes(10));
            // The service moved to ADAPTER-2: ADAPTER-1's copy of it stopped, so one copy runs it. It stopped before
            // the database's clock (stamp plus a minute), as a stop a cycle's start reads always is: one at or after
            // the start's clock is a copy that ran during the build.
            world.State.SetWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, stamp, stamp, stamp.AddSeconds(30), stamp));
            world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-2", true, stamp.AddMinutes(10), stamp.AddMinutes(10), null, stamp.AddMinutes(10)));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            return (world, publisher, open, Assert.Single(world.State.ExportRuns), batch);
        }

        // The rows the copy wrote unannounced: two the repair reads, at both ends of its keys and of its stamps; and three
        // it doesn't, stamped after its stamps, before them, and keyed before its keys.
        static long[] AddUnannouncedRows(PublishWorld world, ExportRunRow ended)
        {
            var inside = ended.KeyMin.Value.AddDays(10);
            foreach (var (id, key, stamped) in new (long, DateTime, DateTime)[]
            {
                (3_000_001, ended.KeyMin.Value, ended.StampMin.Value),
                (3_000_002, ended.KeyMax.Value, ended.StampMax.Value),
                (3_000_003, inside, ended.StampMax.Value.AddTicks(1)),
                (3_000_004, inside, ended.StampMin.Value.AddTicks(-1)),
                (3_000_005, ended.KeyMin.Value.AddTicks(-1), ended.StampMin.Value),
            })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, stamped));
            }
            return [3_000_001, 3_000_002];
        }

        [Fact]
        public async Task ACopyRestartedWithTheSwitchOff_OpensAGap_WhichTheWriterGapOfACopyRestartedWithItOnEnds()
        {
            var (world, _, open, ended, _) = await EndedAsync();
            var stamp = PublishWorld.Stamp;

            Assert.Equal(("LogRecords2", RunKind.Repair, RunReasons.WriterGap, RunState.Registered, 0L, stamp - Margin, (DateTime?)null), (open.TableName, open.Kind, open.Reason, open.State, open.PositionTag, open.StampMin.Value, open.StampMax));
            Assert.Empty(world.State.WriterGapRows);
            // Ended, and waiting: its stream has used every id it has.
            Assert.Equal((open.RunNumber, stamp - Margin, stamp.AddMinutes(5) + Margin, RunState.Registered, 0L), (ended.RunNumber, ended.StampMin.Value, ended.StampMax.Value, ended.State, ended.PositionTag));
        }

        [Fact]
        public async Task TheEndedGapsRepair_WaitsForItsStreamsNextBatch_ThenPublishesTheUnannouncedRowsAtItsId_AndLogsTheGapOnce()
        {
            var (world, publisher, _, ended, _) = await EndedAsync();
            var read = AddUnannouncedRows(world, ended);

            // Another stream's batch takes a higher id, and the identity issues one more, unused: it still waits, while the
            // cycle consumes that batch unread, its table switched off.
            world.AddEmptyBatch("StatusData2");
            world.State.SetIssuedIdentity(world.State.ManifestEntries.Max(entry => entry.Id) + 1);
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((RunState.Registered, 0L), (world.State.ExportRuns.Single().State, world.State.ExportRuns.Single().PositionTag));
            Assert.Empty(world.PublishedKinds("LogRecords2"));

            // Its own stream's next batch, which the cycle's stream consumes before the repair starts at its id.
            var next = world.AddEmptyBatch("LogRecords2");
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));

            var done = world.State.ExportRuns.Single();
            Assert.Equal((RunState.Done, next, 2L), (done.State, done.PositionTag, done.RecordsWritten));
            Assert.Equal(read.Select(id => (id, next, "repair")), world.PublishedKinds("LogRecords2"));
            var marker = (await publisher.Markers.ReadAsync(Token)).Content;
            Assert.Equal((next, next), (marker.Runs["LogRecords2"].MaxTag, marker.Runs["LogRecords2"].MaxTagFingerprint.Id));

            // The gap, once: the repair's keys, the reason, and its details, found by observation and ended by the writer
            // gap; no completion event for a repair.
            var gap = Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal(("LogRecords2", (long?)null, (long?)null, (long?)null, RunEvents.WriterGapReason), (gap.TableName, gap.PositionFirst, gap.PositionLast, gap.RowCount, gap.Reason));
            Assert.Equal([("LogRecords2", (string)null, (long?)EpochMicros(ended.KeyMin.Value), (long?)EpochMicros(ended.KeyMax.Value))], world.PublishedGapKeys());
            using (var detail = JsonDocument.Parse(gap.Detail))
            {
                Assert.Equal(("LogRecordProcessor2", "ADAPTER-2", WriterGapDetail.Observed, WriterGapDetail.EndedByRow, ended.RunNumber), (detail.RootElement.GetProperty("service").GetString(), detail.RootElement.GetProperty("machine").GetString(), detail.RootElement.GetProperty("found").GetString(), detail.RootElement.GetProperty("ended_by").GetString(), detail.RootElement.GetProperty("run").GetInt32()));
            }
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.TableName == "LogRecords2" && logged.Event is not ("file" or "gap"));

            // Nothing more to read, and the gap isn't logged again.
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        // A device whose clock runs ahead keys a row later than the gap's end, though the copy wrote it within the gap:
        // the repair reads keys a day past the end, so it publishes the row.
        [Fact]
        public async Task ARowKeyedHoursAfterTheGapsEnd_ButStampedWithinIt_IsPublishedByTheRepair()
        {
            var (world, publisher, _, ended, _) = await EndedAsync();
            world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(3_000_006, PublishWorld.DeviceId, ended.StampMax.Value.AddHours(2), ended.StampMax.Value));
            var next = world.AddEmptyBatch("LogRecords2");

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));

            Assert.Equal([(3_000_006L, next, "repair")], world.PublishedKinds("LogRecords2"));
            Assert.Equal(ended.StampMax.Value + TimeSpan.FromDays(1), ended.KeyMax.Value);
        }

        [Fact]
        public async Task ACrashAfterTheCyclesAnnouncement_LeavesTheRepairUntagged_AndTheFinishedCycleTagsIt_AndLogsTheGapOnce()
        {
            var (world, _, _, ended, _) = await EndedAsync();
            var read = AddUnannouncedRows(world, ended);
            var next = world.AddEmptyBatch("LogRecords2");
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleAnnounced;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.Equal((RunState.Registered, 0L), (world.State.ExportRuns.Single().State, world.State.ExportRuns.Single().PositionTag));

            // A fresh publisher finishes the announced cycle from its record, the tag its effects carry included, and finds
            // nothing more: a later batch can't move the tag.
            world.AddEmptyBatch("LogRecords2");
            var fresh = world.Start();
            Assert.Equal(CycleOutcome.Published, await fresh.Cycle.RunAsync(Token));
            Assert.Equal(CycleOutcome.NothingToDo, await fresh.Cycle.RunAsync(Token));

            var done = world.State.ExportRuns.Single();
            Assert.Equal((RunState.Done, next), (done.State, done.PositionTag));
            Assert.Equal(read.Select(id => (id, next, "repair")), world.PublishedKinds("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        // A stopped copy of LogRecordProcessor2 on ADAPTER-9, silent for eight days, which announced an earlier write
        // than ADAPTER-1's: the next cycle's start deletes its writer status, and keeps ADAPTER-1's.
        [Fact]
        public async Task AWriterStatusSilentForEightDays_IsDeletedAtTheNextCyclesStart_ButItsServicesLastAnnouncerStays()
        {
            var world = PublishWorld.Create("Local", root);
            var stamp = PublishWorld.Stamp;
            world.State.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-9", true, stamp.AddDays(-9), stamp.AddDays(-8), stamp.AddDays(-8), stamp.AddDays(-9)));
            var publisher = world.Start();

            await publisher.Cycle.RunAsync(Token);

            var left = (await world.State.ReadWriterStatusesAsync(Token)).Where(status => status.ServiceId == "LogRecordProcessor2").Select(status => status.MachineName);
            Assert.Equal(["ADAPTER-1"], left);
        }
    }
}
