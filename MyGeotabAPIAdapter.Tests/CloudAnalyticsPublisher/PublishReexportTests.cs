using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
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
    /// A re-export request through whole start-ups over a world in memory: after a first start under <c>All</c>, a new
    /// request, with no batch since, exports its tables again, every row once more under names no earlier file has, its
    /// runs answering it; the same id at the next start does nothing, and after a reset too, while the reset's generation
    /// exports as a first start does.
    /// </summary>
    public sealed class PublishReexportTests : IDisposable
    {
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
        static readonly string[] RunTables = ["DiagnosticIds2"];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-reexport-tests", Guid.NewGuid().ToString("N"));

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

        static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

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

        // The runs' files, by path, as the publication log lists them.
        static List<string> RunFiles(PublishWorld world) => world.PublishedLog()
            .Where(logged => logged.Event == "file" && (logged.FilePath.Contains("_export_", StringComparison.Ordinal) || logged.FilePath.Contains("_snapshot_", StringComparison.Ordinal)))
            .Select(logged => logged.FilePath)
            .ToList();

        [Fact]
        public async Task ANewRequest_ExportsItsTablesAgainUnderNewNames_WithNoBatchSince_AndTheSameIdDoesNothing_AfterAResetToo()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.PartitionBoundaries["LogRecords2"] = Boundaries;
            foreach (var (id, key) in new[] { (1L, Utc(2025, 1, 5)), (2L, Utc(2025, 2, 10)), (3L, Utc(2025, 3, 20)) })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, PublishWorld.Stamp));
            }
            foreach (var id in new[] { 21L, 22L })
            {
                world.AddRow("DiagnosticIds2", new Dictionary<string, object> { ["id"] = id, ["GeotabGUIDString"] = $"g{id}", ["GeotabId"] = $"d{id}", ["HasShimId"] = false, ["RecordLastChangedUtc"] = PublishWorld.Stamp });
            }
            var batch = world.AddEmptyBatch("LogRecords2");
            Assert.NotEqual(0, await RunUntilIdleAsync(world.Start(runTables: RunTables, initialExport: ExportStart.All)));
            var firstFiles = RunFiles(world);
            var firstSnapshot = world.State.ExportRuns.Single(run => run.TableName == "DiagnosticIds2").PositionTag;

            var request = new ReexportSettings("r-1", ["DiagnosticIds2", "LogRecords2"], ExportStart.All);
            Assert.NotEqual(0, await RunUntilIdleAsync(world.Start(runTables: RunTables, initialExport: ExportStart.All, reexport: request)));

            var reexports = world.State.ExportRuns.Where(run => run.Reason == RunReasons.Reexport).ToList();
            Assert.Equal([("LogRecords2", RunKind.Export), ("DiagnosticIds2", RunKind.Snapshot)], reexports.Select(run => (run.TableName, run.Kind)));
            Assert.All(reexports, run => Assert.Equal(("r-1", RunState.Done), (run.RequestId, run.State)));
            // Every row once more: the export's at the stream's position, as the first start's was; the snapshot's at its
            // own number.
            Assert.Equal([(1L, batch), (1L, batch), (2L, batch), (2L, batch), (3L, batch), (3L, batch)], world.PublishedRows("LogRecords2"));
            var snapshot = reexports[1].PositionTag;
            Assert.Equal([(21L, firstSnapshot), (21L, snapshot), (22L, firstSnapshot), (22L, snapshot)], world.PublishedRows("DiagnosticIds2"));
            var files = RunFiles(world);
            Assert.Equal(2 * firstFiles.Count, files.Count);
            Assert.Equal(files.Count, files.Distinct(StringComparer.Ordinal).Count());

            // The same id at the next start does nothing, and after a reset too, while the new generation's first start
            // registers its own runs.
            Assert.Equal(0, await RunUntilIdleAsync(world.Start(runTables: RunTables, initialExport: ExportStart.All, reexport: request)));
            world.State.Instance = world.State.Instance with { ResetPending = true };
            Assert.NotEqual(0, await RunUntilIdleAsync(world.Start(runTables: RunTables, initialExport: ExportStart.All, reexport: request)));
            Assert.Equal(2, world.State.ExportRuns.Count(run => run.Reason == RunReasons.Reexport));
            Assert.Equal(4, world.State.ExportRuns.Count(run => run.Reason == RunReasons.FirstStart));
            Assert.Equal("r-1", world.State.Instance.LastReexportRequestId);
        }
    }
}
