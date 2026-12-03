using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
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
    /// A generation's first start over a world in memory, its runs registered by the start itself. Under <c>All</c>, each
    /// switched-on table's history is published once at its run's tag, beside the stream, which publishes the batch it
    /// hadn't consumed from its oldest unconsumed entry; the snapshot first; each run's events once; every purge summary of
    /// the stream dropped. Under <c>None</c>, the snapshot alone, the partitioned table's number reserved and unused. From
    /// a date, the export reads from its cutoff in the partition holding it, and only the summaries from the cutoff are
    /// dropped. The summaries a start leaves become repairs at the first cycle's start. A start crashed after its
    /// reservation is finished by a fresh publisher under the numbers it reserved.
    /// </summary>
    public sealed class PublishFirstStartTests : IDisposable
    {
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
        static readonly string[] RunTables = ["DiagnosticIds2"];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-first-start-tests", Guid.NewGuid().ToString("N"));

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

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        // A world before its first publish: LogRecords2's history, below the first boundary and in each period, from
        // before the stream; three batches the adapter's safety net purged unread, keyed before and after 2025-01-06 and
        // with no keys; a batch the stream hasn't consumed, of rows 1000001 and 1000002, above them; and DiagnosticIds2's
        // rows.
        static (PublishWorld World, long Batch) Seeded(string kind, string root)
        {
            var world = PublishWorld.Create(kind, root);
            world.Source.PartitionBoundaries["LogRecords2"] = Boundaries;
            foreach (var (id, key) in new[] { (1L, Utc(2024, 12, 15, 10)), (2L, Utc(2025, 1, 5)), (3L, Utc(2025, 1, 6)), (4L, Utc(2025, 2, 10)), (5L, Utc(2025, 3, 20)) })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, PublishWorld.Stamp));
            }
            world.State.AddPurgeSummary("LogRecords2", "LogRecordProcessor2", 11, 20, Utc(2024, 12, 1));
            world.State.AddPurgeSummary("LogRecords2", "LogRecordProcessor2", 21, 30, Utc(2025, 1, 10));
            world.State.AddPurgeSummary("LogRecords2", "LogRecordProcessor2", 31, 40);
            world.State.SetIssuedIdentity(100);
            var batch = world.AddBatch(2, Utc(2025, 3, 25));
            foreach (var id in new[] { 21L, 22L })
            {
                world.AddRow("DiagnosticIds2", new Dictionary<string, object> { ["id"] = id, ["GeotabGUIDString"] = $"g{id}", ["GeotabId"] = $"d{id}", ["HasShimId"] = false, ["RecordLastChangedUtc"] = PublishWorld.Stamp });
            }
            return (world, batch);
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

        static IEnumerable<(long Id, long Position)> Rows(long tag, params long[] ids) => ids.Select(id => (id, tag));

        // An export chunk's period date and number, by its file's name.
        static string Chunk(string filePath)
        {
            var parts = Path.GetFileNameWithoutExtension(filePath).Split('_');
            return $"{parts[5]} {int.Parse(parts[6], System.Globalization.CultureInfo.InvariantCulture)}";
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task UnderAll_EachTablesHistoryIsPublishedOnceAtItsTag_BesideTheStream_TheSnapshotFirst(string kind)
        {
            var (world, batch) = Seeded(kind, root);
            var publisher = world.Start(runTables: RunTables, initialExport: ExportStart.All);
            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            // The runs under the marker's numbers: the export tagged at the stream's position, the batch it hadn't
            // consumed; the snapshot at its number.
            var content = (await publisher.Markers.ReadAsync(Token)).Content;
            var runs = world.State.ExportRuns;
            Assert.Equal(
                [("LogRecords2", RunKind.Export, content.Runs["LogRecords2"].LastRunNumber, batch), ("DiagnosticIds2", RunKind.Snapshot, content.Runs["DiagnosticIds2"].LastRunNumber, (long)content.Runs["DiagnosticIds2"].LastRunNumber)],
                runs.Select(run => (run.TableName, run.Kind, run.RunNumber, run.PositionTag)));
            Assert.All(runs, run => Assert.Equal((RunState.Done, RunReasons.FirstStart, content.Generation, (DateTime?)null), (run.State, run.Reason, run.Generation, run.CutoffFrom)));
            var snapshotTag = runs[1].PositionTag;

            // The history once at the tag; the batch's rows twice there, the stream's and the export's.
            Assert.Equal(Rows(batch, 1, 2, 3, 4, 5, 1_000_001, 1_000_001, 1_000_002, 1_000_002), world.PublishedRows("LogRecords2"));
            Assert.Equal(Rows(snapshotTag, 21, 22), world.PublishedRows("DiagnosticIds2"));
            var log = world.PublishedLog();
            Assert.Equal(["20241215 1", "20250101 2", "20250201 3", "20250301 4"], log.Where(logged => logged.Event == "file" && logged.FilePath.Contains("_export_", StringComparison.Ordinal)).Select(logged => Chunk(logged.FilePath)));
            Assert.Single(log, logged => logged.Event == "generation_started");
            Assert.Equal(
                ["snapshot_completed DiagnosticIds2", "export_started LogRecords2", "export_completed LogRecords2"],
                log.Where(logged => logged.Event is "export_started" or "export_completed" or "snapshot_completed").Select(logged => $"{logged.Event} {logged.TableName}"));

            // The export holds what the purged batches had.
            Assert.Empty(world.State.PurgeSummaries);
        }

        [Fact]
        public async Task UnderNone_TheSnapshotAlone_TheStreamItsOwnBatch_AndThePartitionedTablesNumberReservedUnused()
        {
            var (world, batch) = Seeded("Local", root);
            var publisher = world.Start(runTables: RunTables);
            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            var content = (await publisher.Markers.ReadAsync(Token)).Content;
            var runs = world.State.ExportRuns;
            Assert.Equal(("DiagnosticIds2", RunKind.Snapshot, RunState.Done), (runs[0].TableName, runs[0].Kind, runs[0].State));
            Assert.Equal(Rows(batch, 1_000_001, 1_000_002), world.PublishedRows("LogRecords2"));
            Assert.Equal(Rows(runs[0].PositionTag, 21, 22), world.PublishedRows("DiagnosticIds2"));
            Assert.Null(content.Runs["LogRecords2"].MaxTag);
            // The start left the summaries, and the first cycle's start made them repairs, numbered after the one the
            // start reserved: one over each keyed summary's keys, at the stream's position; the one with no keys
            // needed none.
            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal(
            [
                ("LogRecords2", 2, RunKind.Repair, RunReasons.PurgeSummary, (DateTime?)Utc(2024, 12, 1), (DateTime?)Utc(2024, 12, 2), batch),
                ("LogRecords2", 3, RunKind.Repair, RunReasons.PurgeSummary, Utc(2025, 1, 10), Utc(2025, 1, 11), batch),
            ],
                runs.Skip(1).Select(run => (run.TableName, run.RunNumber, run.Kind, run.Reason, run.KeyMin, run.KeyMax, run.PositionTag)));
            Assert.Equal(3, content.Runs["LogRecords2"].LastRunNumber);
        }

        [Fact]
        public async Task FromADate_TheExportReadsFromItsCutoff_InThePartitionHoldingIt_AndDropsOnlyTheSummariesFromIt()
        {
            var (world, batch) = Seeded("Local", root);
            var publisher = world.Start(runTables: RunTables, initialExport: new ExportStart(ExportStartKind.Date, new DateOnly(2025, 1, 6)));
            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            var export = world.State.ExportRuns.Single(run => run.TableName == "LogRecords2" && run.Kind == RunKind.Export);
            Assert.Equal((Utc(2025, 1, 6), RunState.Done, 5L), (export.CutoffFrom.Value, export.State, export.RecordsWritten));
            // From the cutoff, inclusive: 3 at it, then 4, 5 and the batch's; the stream's copies of the batch beside.
            Assert.Equal(Rows(batch, 3, 4, 5, 1_000_001, 1_000_001, 1_000_002, 1_000_002), world.PublishedRows("LogRecords2"));
            Assert.Equal(["20250101 1", "20250201 2", "20250301 3"], world.PublishedLog().Where(logged => logged.Event == "file" && logged.FilePath.Contains("_export_", StringComparison.Ordinal)).Select(logged => Chunk(logged.FilePath)));
            // The summary of keys before the cutoff stayed past the start; the first cycle's start made it a repair.
            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal(
                [(RunReasons.PurgeSummary, (DateTime?)Utc(2024, 12, 1), (DateTime?)Utc(2024, 12, 2))],
                world.State.ExportRuns.Where(run => run.Kind == RunKind.Repair).Select(run => (run.Reason, run.KeyMin, run.KeyMax)));
        }

        [Fact]
        public async Task AFirstStartCrashedAfterItsReservation_IsFinishedByAFreshPublisher_UnderTheNumbersItReserved()
        {
            var (world, batch) = Seeded("Local", root);
            var crashed = world.Start(runTables: RunTables, initialExport: ExportStart.All);
            crashed.Faults.CrashAt = FaultPoint.GenerationReserved;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.Empty(world.State.ExportRuns);
            var reserved = (await crashed.Markers.ReadAsync(Token)).Content;

            var fresh = world.Start(runTables: RunTables, initialExport: ExportStart.All);
            Assert.Equal(1, await RunUntilIdleAsync(fresh));

            Assert.Equal(
                [("LogRecords2", reserved.Runs["LogRecords2"].LastRunNumber, RunState.Done), ("DiagnosticIds2", reserved.Runs["DiagnosticIds2"].LastRunNumber, RunState.Done)],
                world.State.ExportRuns.Select(run => (run.TableName, run.RunNumber, run.State)));
            Assert.All(world.State.ExportRuns, run => Assert.Equal(reserved.Generation, run.Generation));
            Assert.Equal(Rows(batch, 1, 2, 3, 4, 5, 1_000_001, 1_000_001, 1_000_002, 1_000_002), world.PublishedRows("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "generation_started");
        }
    }
}
