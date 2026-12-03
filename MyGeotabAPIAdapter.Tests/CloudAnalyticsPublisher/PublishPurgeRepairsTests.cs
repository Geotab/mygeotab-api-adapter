using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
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
    /// A purge summary the adapter's safety net writes after a generation's first start, over a world in memory. At the
    /// next cycle's start, a summary of batches above the stream's cursor becomes one repair per window of its key ranges,
    /// tagged above every id it covers, in the same swap as a snapshot due on its interval, and the summary is deleted with
    /// the repairs' insert. A crash after the swap leaves the summary, and a fresh publisher registers its repairs under new
    /// numbers; one after the insert leaves the repairs and no summary, so nothing is registered twice. The same cycle
    /// reads the repairs: the purged batches' rows, each in its window and within the summary's stamps, published as
    /// repairs at the repairs' tag, and the summary's gap logged once, even when the cycle is finished after a crash or the
    /// repair is read over several cycles. A summary of batches a cycle's build passed over, purged just after its start,
    /// is repaired though at or below the cursor by the next start.
    /// </summary>
    public sealed class PublishPurgeRepairsTests : IDisposable
    {
        static readonly TimeSpan Hour = TimeSpan.FromHours(1);
        static readonly Dictionary<string, TimeSpan> Intervals = new(StringComparer.Ordinal) { ["DiagnosticIds2"] = Hour };

        // The purged batches' rows the adapter still holds, as the summary counts them.
        static readonly long[] Purged = [2_000_001, 2_000_002, 2_000_003, 2_000_004, 2_000_005, 2_000_006, 2_000_007];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-purge-repairs-tests", Guid.NewGuid().ToString("N"));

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

        static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

        static long EpochMicros(DateTime time) => (time - DateTime.UnixEpoch).Ticks / 10;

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

        // A world past its first start, which published a LogRecords2 batch and snapshotted DiagnosticIds2. Then the
        // adapter's safety net purged the next two batches unread, keyed on two days a week apart, and wrote their summary;
        // and DiagnosticIds2's interval passed. The adapter still holds the purged batches' rows, four on the first day and
        // three on the second, at both ends of the summary's stamps and of the second window; and three rows of other
        // writes that no repair reads: one stamped after the summary's stamps, one before them, and one keyed between the
        // windows.
        async Task<(PublishWorld World, long Batch, long Summary)> PurgedAsync()
        {
            var world = PublishWorld.Create("Local", root);
            AddDiagnosticIds(world, 21, 22);
            var batch = world.AddBatch(2, Utc(2025, 3, 25));
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: Intervals)));
            var stamp = PublishWorld.Stamp;
            foreach (var (id, key, stamped) in new (long, DateTime, DateTime)[]
            {
                (2_000_001, Utc(2025, 3, 26), stamp),
                (2_000_002, Utc(2025, 3, 26, 0, 1), stamp.AddMinutes(1)),
                (2_000_003, Utc(2025, 3, 26, 0, 2), stamp.AddMinutes(2)),
                (2_000_004, Utc(2025, 3, 26, 0, 3), stamp.AddMinutes(5)),
                (2_000_005, Utc(2025, 4, 2), stamp),
                (2_000_006, Utc(2025, 4, 2, 0, 1), stamp),
                (2_000_007, Utc(2025, 4, 2, 1), stamp),
                (2_000_008, Utc(2025, 3, 26, 0, 30), stamp.AddMinutes(5).AddTicks(1)),
                (2_000_009, Utc(2025, 3, 26, 0, 31), stamp.AddTicks(-1)),
                (2_000_010, Utc(2025, 3, 28), stamp),
            })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, stamped));
            }
            var keyRanges = GcapManifestPurger.FormatKeyRanges([(Utc(2025, 3, 26), Utc(2025, 3, 26, 1)), (Utc(2025, 4, 2), Utc(2025, 4, 2, 1))]);
            var summary = world.State.AddPurgeSummary(new PurgeSummaryRow(0, "LogRecords2", "LogRecordProcessor2", batch + 1, batch + 2, 2, 7, stamp, stamp.AddMinutes(5), Utc(2025, 3, 26), Utc(2025, 4, 2, 1), keyRanges));
            world.State.SetIssuedIdentity(batch + 2);
            world.Clock.Advance(Hour);
            return (world, batch, summary);
        }

        // What LogRecords2's files hold once the repairs are done: the first batch at its entry, and the purged batches'
        // rows at the repairs' tag, as repairs.
        static List<(long Id, long Position, string Kind)> Repaired(long batch) =>
            [(1_000_001, batch, "stream"), (1_000_002, batch, "stream"), .. Purged.Select(id => (id, batch + 2, "repair"))];

        [Fact]
        public async Task ASummaryAboveTheCursor_BecomesARepairPerWindow_InTheSameSwapAsADueSnapshot()
        {
            var (world, batch, summary) = await PurgedAsync();
            var publisher = world.Start(intervals: Intervals);

            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            Assert.Single(publisher.Faults.Points, point => point == FaultPoint.RunsReserved);
            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal([(RunReasons.FirstStart, RunState.Done), (RunReasons.Interval, RunState.Done)], Runs(world, "DiagnosticIds2").Select(run => (run.Reason, run.State)));
            // Each window over the summary's stamps, tagged at its highest id, above the stream's cursor; read in the cycle
            // that registered it.
            var repairs = Runs(world, "LogRecords2");
            Assert.Equal(
            [
                (RunKind.Repair, RunReasons.PurgeSummary, RunState.Done, (DateTime?)Utc(2025, 3, 26), (DateTime?)Utc(2025, 3, 26, 1), batch + 2),
                (RunKind.Repair, RunReasons.PurgeSummary, RunState.Done, Utc(2025, 4, 2), Utc(2025, 4, 2, 1), batch + 2),
            ],
                repairs.Select(run => (run.Kind, run.Reason, run.State, run.KeyMin, run.KeyMax, run.PositionTag)));
            Assert.All(repairs, run => Assert.Equal(((DateTime?)PublishWorld.Stamp, (DateTime?)PublishWorld.Stamp.AddMinutes(5)), (run.StampMin, run.StampMax)));
            using var gap = JsonDocument.Parse(repairs[0].GapDetail);
            Assert.Equal((summary, batch + 1, batch + 2, 2), (gap.RootElement.GetProperty("summary").GetInt64(), gap.RootElement.GetProperty("first_manifest_id").GetInt64(), gap.RootElement.GetProperty("last_manifest_id").GetInt64(), gap.RootElement.GetProperty("windows").GetInt32()));
            Assert.Null(repairs[1].GapDetail);
            Assert.Equal(repairs[1].RunNumber, (await publisher.Markers.ReadAsync(Token)).Content.Runs["LogRecords2"].LastRunNumber);
        }

        [Fact]
        public async Task TheRepairs_PublishTheirWindowsRowsWithinTheirStamps_AtTheirTag_AndLogTheGapOnce()
        {
            var (world, batch, _) = await PurgedAsync();

            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: Intervals)));

            var repairs = Runs(world, "LogRecords2");
            Assert.Equal([(RunState.Done, 4L), (RunState.Done, 3L)], repairs.Select(run => (run.State, run.RecordsWritten)));
            Assert.Equal(Repaired(batch), world.PublishedKinds("LogRecords2"));
            // Each repair's chunks: the first window's first slice, whose last slice reads nothing, and the second window's
            // first and last, through its highest key.
            var files = world.PublishedLog().Where(logged => logged.Event == "file" && logged.TableName == "LogRecords2" && logged.FilePath.Contains("_repair_", StringComparison.Ordinal)).ToList();
            Assert.Equal([(repairs[0].RunNumber, 1, 4L), (repairs[1].RunNumber, 1, 2L), (repairs[1].RunNumber, 2, 1L)], files.Select(file => (RunOf(file.FilePath), ChunkOf(file.FilePath), file.RowCount.Value)));
            Assert.All(files, file => Assert.Equal((batch + 2, batch + 2), (file.PositionFirst, file.PositionLast)));

            // The summary's gap, once: its batches, their rows and their keys, and its details as the first repair kept
            // them; and no completion event for a repair.
            var logged = Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal(("LogRecords2", (long?)(batch + 1), (long?)(batch + 2), (long?)7, RunEvents.PurgeGapReason, repairs[0].GapDetail), (logged.TableName, logged.PositionFirst, logged.PositionLast, logged.RowCount, logged.Reason, logged.Detail));
            Assert.Equal([("LogRecords2", (string)null, (long?)EpochMicros(Utc(2025, 3, 26)), (long?)EpochMicros(Utc(2025, 4, 2, 1)))], world.PublishedGapKeys());
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.TableName == "LogRecords2" && logged.Event is not ("file" or "gap"));

            // Nothing more to read, and the gap isn't logged again.
            world.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(0, await RunUntilIdleAsync(world.Start(intervals: Intervals)));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        [Fact]
        public async Task ASummaryOfBatchesACyclesBuildPassedOver_IsRepaired_ThoughAtOrBelowTheCursor()
        {
            // A first start publishes a batch. The safety net then purges the next two unread just after a cycle's start,
            // so its build reads the batch after them and its cursor passes their ids; their summary is there at the next
            // cycle's start, at or below the cursor.
            var world = PublishWorld.Create("Local", root);
            var batch = world.AddBatch(2, Utc(2025, 3, 25));
            var publisher = world.Start();
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            var stamp = PublishWorld.Stamp;
            foreach (var (id, key) in Purged.Zip(new[] { Utc(2025, 3, 26), Utc(2025, 3, 26, 0, 1), Utc(2025, 3, 26, 0, 2), Utc(2025, 3, 26, 0, 3), Utc(2025, 4, 2), Utc(2025, 4, 2, 0, 1), Utc(2025, 4, 2, 1) }))
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, stamp));
            }
            world.State.SetIssuedIdentity(batch + 2);
            var next = world.AddBatch(1, Utc(2025, 4, 5));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(batch + 3, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            var keyRanges = GcapManifestPurger.FormatKeyRanges([(Utc(2025, 3, 26), Utc(2025, 3, 26, 1)), (Utc(2025, 4, 2), Utc(2025, 4, 2, 1))]);
            world.State.AddPurgeSummary(new PurgeSummaryRow(0, "LogRecords2", "LogRecordProcessor2", batch + 1, batch + 2, 2, 7, stamp, stamp, Utc(2025, 3, 26), Utc(2025, 4, 2, 1), keyRanges));

            // Judged by the cursor the last cycle's start read, the summary gets its repairs, and its rows are published.
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal([(RunState.Done, next), (RunState.Done, next)], Runs(world, "LogRecords2").Select(run => (run.State, run.PositionTag)));
            Assert.Equal([(1_000_001, batch, "stream"), (1_000_002, batch, "stream"), (1_000_003, next, "stream"), .. Purged.Select(id => (id, next, "repair"))], world.PublishedKinds("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        [Fact]
        public async Task ARepairReadOverCycles_LogsTheGapOnly_InTheCycleThatStartsIt()
        {
            var (world, batch, _) = await PurgedAsync();
            // Three rows a cycle: the first repair reads over two cycles, and the second over the next two.
            var publisher = world.Start(intervals: Intervals, maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(3));
            var states = new List<RunState[]>();
            for (var cycle = 0; states.Count == 0 || states[^1].Any(state => state != RunState.Done); cycle++)
            {
                Assert.True(cycle < 10, "The repairs haven't ended after ten cycles.");
                await publisher.Cycle.RunAsync(Token);
                states.Add(Runs(world, "LogRecords2").Select(run => run.State).ToArray());
                world.Clock.Advance(TimeSpan.FromSeconds(3));
            }

            Assert.Equal([RunState.Running, RunState.Registered], states[0]);
            Assert.Equal([RunState.Done, RunState.Running], states[1]);
            Assert.Equal(Repaired(batch), world.PublishedKinds("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        static int RunOf(string path) => int.Parse(Path.GetFileNameWithoutExtension(path).Split('_')[^2], System.Globalization.CultureInfo.InvariantCulture);

        static int ChunkOf(string path) => int.Parse(Path.GetFileNameWithoutExtension(path).Split('_')[^1], System.Globalization.CultureInfo.InvariantCulture);

        [Fact]
        public async Task ACrashAfterTheCyclesAnnouncement_LeavesTheRepairsRegistered_AndTheFinishedCycleLogsTheGapOnce()
        {
            var (world, batch, _) = await PurgedAsync();
            var crashed = world.Start(intervals: Intervals);
            crashed.Faults.CrashAt = FaultPoint.CycleAnnounced;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.All(Runs(world, "LogRecords2"), run => Assert.Equal(RunState.Registered, run.State));

            // A fresh publisher finishes the announced cycle from its record, events and all, and finds nothing more.
            world.Clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(0, await RunUntilIdleAsync(world.Start(intervals: Intervals)));

            Assert.All(Runs(world, "LogRecords2"), run => Assert.Equal(RunState.Done, run.State));
            Assert.Equal(Repaired(batch), world.PublishedKinds("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        [Fact]
        public async Task ACrashAfterTheSwap_LeavesTheSummary_AndAFreshPublisherRegistersItsRepairsUnderNewNumbers()
        {
            var (world, _, summary) = await PurgedAsync();
            var crashed = world.Start(intervals: Intervals);
            crashed.Faults.CrashAt = FaultPoint.RunsReserved;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            var reserved = (await crashed.Markers.ReadAsync(Token)).Content.Runs["LogRecords2"].LastRunNumber;
            Assert.Equal([summary], world.State.PurgeSummaryRows.Select(row => row.Id));
            Assert.Empty(Runs(world, "LogRecords2"));

            Assert.Equal(1, await RunUntilIdleAsync(world.Start(intervals: Intervals)));

            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal([reserved + 1, reserved + 2], Runs(world, "LogRecords2").Select(run => run.RunNumber));
            Assert.Equal([RunReasons.FirstStart, RunReasons.Interval], Runs(world, "DiagnosticIds2").Select(run => run.Reason));
        }

        [Fact]
        public async Task ACrashAfterTheInsert_LeavesTheRepairsAndNoSummary_SoNothingIsRegisteredTwice()
        {
            var (world, batch, _) = await PurgedAsync();
            var crashed = world.Start(intervals: Intervals);
            crashed.Faults.CrashAt = FaultPoint.RunsRegistered;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            var registered = Runs(world, "LogRecords2").Select(run => run.RunNumber).ToList();
            Assert.Equal(2, registered.Count);
            Assert.Empty(world.State.PurgeSummaries);

            // The fresh publisher reads the snapshot and the repairs the crashed one registered, and registers nothing.
            var fresh = world.Start(intervals: Intervals);
            Assert.Equal(1, await RunUntilIdleAsync(fresh));

            Assert.DoesNotContain(FaultPoint.RunsReserved, fresh.Faults.Points);
            Assert.Equal(registered, Runs(world, "LogRecords2").Select(run => run.RunNumber));
            Assert.Equal([(RunReasons.FirstStart, RunState.Done), (RunReasons.Interval, RunState.Done)], Runs(world, "DiagnosticIds2").Select(run => (run.Reason, run.State)));
            Assert.Equal(Repaired(batch), world.PublishedKinds("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }
    }
}
