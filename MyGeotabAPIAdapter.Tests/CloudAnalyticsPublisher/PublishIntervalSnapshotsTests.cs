using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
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
    /// Snapshots on an interval over a world in memory. A class S table is snapshotted again once its interval has passed
    /// since its last snapshot began reading, by the publisher's clock, under a higher number and tag, with its newest rows;
    /// never while one of its snapshots is unfinished, however long that takes. A class R table is snapshotted on its
    /// interval at its stream's position. A crash after the registration's swap burns its number, and a fresh publisher
    /// registers the snapshot again; one after its insert leaves the snapshot for a fresh publisher to read, registering no
    /// other; and one after a snapshot's cycle was announced still records when the snapshot began.
    /// </summary>
    public sealed class PublishIntervalSnapshotsTests : IDisposable
    {
        static readonly TimeSpan Hour = TimeSpan.FromHours(1);

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-interval-tests", Guid.NewGuid().ToString("N"));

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

        static Dictionary<string, TimeSpan> Every(string table, TimeSpan interval) => new(StringComparer.Ordinal) { [table] = interval };

        static void AddDiagnosticIds(PublishWorld world, params long[] ids)
        {
            foreach (var id in ids)
            {
                world.AddRow("DiagnosticIds2", new Dictionary<string, object> { ["id"] = id, ["GeotabGUIDString"] = $"g{id}", ["GeotabId"] = $"d{id}", ["HasShimId"] = false, ["RecordLastChangedUtc"] = PublishWorld.Stamp });
            }
        }

        // Cycles until one finds nothing to do; returns those that did something.
        static async Task<int> RunUntilIdleAsync(Publisher publisher)
        {
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 20, "The publisher kept finding work.");
            }
            return cycles;
        }

        static List<ExportRunRow> Runs(PublishWorld world, string table) => world.State.ExportRuns.Where(run => run.TableName == table).OrderBy(run => run.RunNumber).ToList();

        static DateTime Now(PublishWorld world) => world.Clock.GetUtcNow().UtcDateTime;

        static DateTime? LastStarted(PublishWorld world, string table) => world.State.PublishedTable(table).LastSnapshotStartedUtc;

        static IEnumerable<(long Id, long Position)> Rows(long tag, params long[] ids) => ids.Select(id => (id, tag));

        [Fact]
        public async Task AClassSTable_IsSnapshottedAgainOnceItsIntervalHasPassed_UnderAHigherNumberAndTag_WithItsNewestRows()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22);
            var publisher = world.Start(intervals: Every("DiagnosticIds2", Hour));

            // The first start's snapshot begins the interval.
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            var first = Runs(world, "DiagnosticIds2").Single();
            Assert.Equal((RunKind.Snapshot, RunReasons.FirstStart, RunState.Done), (first.Kind, first.Reason, first.State));
            var started = Now(world);
            Assert.Equal(started, LastStarted(world, "DiagnosticIds2"));

            // A row arrives. Until the interval has passed nothing is due, and the marker is left alone.
            AddDiagnosticIds(world, 23);
            var marker = await publisher.Markers.ReadAsync(Token);
            world.Clock.Advance(Hour - TimeSpan.FromTicks(1));
            Assert.Equal(0, await RunUntilIdleAsync(publisher));
            Assert.Single(Runs(world, "DiagnosticIds2"));
            Assert.Equal(marker.StoreVersion, (await publisher.Markers.ReadAsync(Token)).StoreVersion);

            world.Clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            var second = Runs(world, "DiagnosticIds2")[1];
            Assert.Equal((RunKind.Snapshot, RunReasons.Interval, RunState.Done, (long)second.RunNumber), (second.Kind, second.Reason, second.State, second.PositionTag));
            Assert.True(second.RunNumber > first.RunNumber);
            Assert.Equal(started + Hour, LastStarted(world, "DiagnosticIds2"));
            Assert.Equal(Rows(first.PositionTag, 21, 22).Concat(Rows(second.PositionTag, 21, 22, 23)).Order(), world.PublishedRows("DiagnosticIds2"));
            Assert.Equal([first.PositionTag, second.PositionTag], world.PublishedLog().Where(logged => logged.Event == "snapshot_completed").Select(logged => logged.PositionFirst.Value));
        }

        [Fact]
        public async Task NoSnapshotIsRegistered_WhileOneIsUnfinished_TheIntervalCountingFromItsFirstRead()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22, 23, 24, 25);
            var started = Now(world);
            // Two rows a cycle: a row a second, over a two-second cadence. The interval is shorter than the snapshot takes.
            var publisher = world.Start(maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(2), intervals: Every("DiagnosticIds2", TimeSpan.FromSeconds(3)));

            var cycles = new List<(int Runs, RunState State, long Written)>();
            for (var cycle = 0; cycle < 4; cycle++)
            {
                Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
                var runs = Runs(world, "DiagnosticIds2");
                cycles.Add((runs.Count, runs[^1].State, runs[^1].RecordsWritten));
                world.Clock.Advance(TimeSpan.FromSeconds(2));
            }

            // The first start's snapshot over three cycles, past its interval in the third; the interval's once it's done.
            Assert.Equal([(1, RunState.Running, 2L), (1, RunState.Running, 4L), (1, RunState.Done, 5L), (2, RunState.Running, 2L)], cycles);
            Assert.Equal(RunReasons.Interval, Runs(world, "DiagnosticIds2")[1].Reason);
            Assert.Equal(started.AddSeconds(6), LastStarted(world, "DiagnosticIds2"));
        }

        [Fact]
        public async Task AReferenceTable_IsSnapshottedOnItsInterval_AtItsStreamsPosition()
        {
            var world = PublishWorld.Create("Local", root);
            var stamp = PublishWorld.Stamp;
            world.AddRow("ZoneTypes2", new Dictionary<string, object> { ["id"] = 41L, ["GeotabId"] = "z41", ["Name"] = "depot", ["EntityStatus"] = 1, ["RecordLastChangedUtc"] = stamp });
            var firstEntry = world.AddStreamEntry("ZoneTypes2", 1, stamp, stamp, null, null);
            var publisher = world.Start(tables: ["ZoneTypes2"], intervals: Every("ZoneTypes2", TimeSpan.FromMinutes(30)));
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal((RunReasons.FirstStart, firstEntry), (Runs(world, "ZoneTypes2").Single().Reason, Runs(world, "ZoneTypes2").Single().PositionTag));

            // A change the stream records, then the interval: the snapshot is tagged at the stream's newest entry.
            world.AddRow("ZoneTypes2", new Dictionary<string, object> { ["id"] = 42L, ["GeotabId"] = "z42", ["Name"] = "yard", ["EntityStatus"] = 1, ["RecordLastChangedUtc"] = stamp.AddMinutes(10) });
            var secondEntry = world.AddStreamEntry("ZoneTypes2", 1, stamp.AddMinutes(10), stamp.AddMinutes(10), null, null);
            world.Clock.Advance(TimeSpan.FromMinutes(30));
            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            var second = Runs(world, "ZoneTypes2")[1];
            Assert.Equal((RunKind.Snapshot, RunReasons.Interval, RunState.Done, secondEntry), (second.Kind, second.Reason, second.State, second.PositionTag));
            Assert.Equal([(firstEntry, 1L), (secondEntry, 2L)], world.PublishedLog().Where(logged => logged.Event == "snapshot_completed").Select(logged => (logged.PositionFirst.Value, logged.RowCount.Value)));
            Assert.Equal(Now(world), LastStarted(world, "ZoneTypes2"));
        }

        [Fact]
        public async Task ACrashAfterTheSwap_BurnsTheNumber_AndAFreshPublisherRegistersTheSnapshotAgain()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22);
            var intervals = Every("DiagnosticIds2", Hour);
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            world.Clock.Advance(Hour);

            var crashed = world.Start(intervals: intervals);
            crashed.Faults.CrashAt = FaultPoint.RunsReserved;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            var reserved = (await crashed.Markers.ReadAsync(Token)).Content.Runs["DiagnosticIds2"].LastRunNumber;
            Assert.Single(Runs(world, "DiagnosticIds2"));

            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            var runs = Runs(world, "DiagnosticIds2");
            Assert.Equal([(RunReasons.FirstStart, RunState.Done), (RunReasons.Interval, RunState.Done)], runs.Select(run => (run.Reason, run.State)));
            Assert.Equal(reserved + 1, runs[1].RunNumber);
            Assert.Equal(Rows(runs[0].PositionTag, 21, 22).Concat(Rows(runs[1].PositionTag, 21, 22)).Order(), world.PublishedRows("DiagnosticIds2"));
        }

        [Fact]
        public async Task ACrashAfterTheInsert_LeavesTheSnapshotForAFreshPublisherToRead_RegisteringNoOther()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22);
            var intervals = Every("DiagnosticIds2", Hour);
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            world.Clock.Advance(Hour);

            var crashed = world.Start(intervals: intervals);
            crashed.Faults.CrashAt = FaultPoint.RunsRegistered;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            var registered = Runs(world, "DiagnosticIds2")[1];
            Assert.Equal((RunReasons.Interval, RunState.Registered), (registered.Reason, registered.State));

            // Later still, it's read; none other is due while it waits, nor once its first read is this recent.
            world.Clock.Advance(Hour);
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            Assert.Equal([RunState.Done, RunState.Done], Runs(world, "DiagnosticIds2").Select(run => run.State));
            Assert.Equal(registered.RunNumber, Runs(world, "DiagnosticIds2")[1].RunNumber);
            Assert.Equal(Now(world), LastStarted(world, "DiagnosticIds2"));
        }

        [Fact]
        public async Task ACrashAfterASnapshotsCycleWasAnnounced_StillRecordsWhenItBegan()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22);
            var intervals = Every("DiagnosticIds2", Hour);
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            world.Clock.Advance(Hour);
            var began = Now(world);

            var crashed = world.Start(intervals: intervals);
            crashed.Faults.CrashAt = FaultPoint.CycleAnnounced;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));

            // A fresh publisher finishes the announced cycle from its record: the snapshot done, begun when the crashed
            // cycle read it.
            world.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(0, await RunUntilIdleAsync(world.Start(intervals: intervals)));
            Assert.Equal([RunState.Done, RunState.Done], Runs(world, "DiagnosticIds2").Select(run => run.State));
            Assert.Equal(began, LastStarted(world, "DiagnosticIds2"));
            Assert.Equal(2, world.PublishedLog().Count(logged => logged.Event == "snapshot_completed"));
        }
    }
}
