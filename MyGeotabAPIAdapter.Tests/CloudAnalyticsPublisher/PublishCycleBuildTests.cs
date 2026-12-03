using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// What a cycle takes: groups until a cap would be passed, the first whatever it costs; streams in turn, starting
    /// after the one that last stopped a cycle at a cap; a manifest longer than a page, in one cycle; a group that comes
    /// up short, as a gap; and its folder, made afresh among the working directory's other files.
    /// </summary>
    public sealed class PublishCycleBuildTests : IDisposable
    {
        // Big enough that a batch is a group of its own: two can't share one.
        const int BigBatch = 30_000;

        // A target that holds one big batch's estimate, and not two: each group opens a file.
        const long FileOfOneGroup = 6L * 1024 * 1024;

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-builder-tests", Guid.NewGuid().ToString("N"));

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

        static long Cursor(PublishWorld world, string table) => world.State.Progress[(table, table == "LogRecords2" ? "LogRecordProcessor2" : "StatusDataProcessor2")];

        public static TheoryData<string> Caps => new() { "files", "bytes", "bounds", "all at zero" };

        static CycleCaps CapOf(string cap) => cap switch
        {
            "files" => CycleCaps.Default with { MaxFiles = 1 },
            "bytes" => CycleCaps.Default with { MaxBytes = 1 },
            "bounds" => CycleCaps.Default with { MaxReadBoundsBytes = 1 },
            _ => new CycleCaps(0, 0, 0),
        };

        [Theory]
        [MemberData(nameof(Caps))]
        public async Task AtACap_TheCycleStopsBetweenGroups_TakingItsFirstWhole_AndTheNextCycleGoesOn(string cap)
        {
            var world = PublishWorld.Create("Local", root);
            var first = world.AddBatch(3, ReadPlanScenario.At(1, 0), recordCount: BigBatch);
            var second = world.AddBatch(3, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1), recordCount: BigBatch);
            var publisher = world.Start(CapOf(cap), targetBytes: FileOfOneGroup);

            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(first, Cursor(world, "LogRecords2"));
            Assert.Equal(world.SourceRowIds().Take(3).Select(id => (id, first)), world.PublishedRows("LogRecords2"));

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(second, Cursor(world, "LogRecords2"));
            Assert.Equal(world.SourceRowIds().Select((id, index) => (id, index < 3 ? first : second)), world.PublishedRows("LogRecords2"));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
        }

        [Fact]
        public async Task AFileCap_CountsThePartsAGroupWillBeCutInto()
        {
            var world = PublishWorld.Create("Local", root);
            var first = world.AddBatch(3, ReadPlanScenario.At(1, 0), recordCount: BigBatch);
            world.AddBatch(3, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1), recordCount: BigBatch);

            // Each batch's estimate is over its target, so it would be cut into parts: the second's parts pass three files.
            var publisher = world.Start(CycleCaps.Default with { MaxFiles = 3 }, targetBytes: 1024 * 1024);
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(first, Cursor(world, "LogRecords2"));
        }

        [Fact]
        public async Task StreamsTakeTurns_StartingAfterTheOneThatLastStoppedACycleAtACap()
        {
            var world = PublishWorld.Create("Local", root);
            var logRecords = new[] { world.AddEntry("LogRecords2", BigBatch), world.AddEntry("LogRecords2", BigBatch) };
            var statusData = new[] { world.AddEntry("StatusData2", BigBatch), world.AddEntry("StatusData2", BigBatch) };
            var publisher = world.Start(CycleCaps.Default with { MaxFiles = 1 }, targetBytes: FileOfOneGroup, tables: ["LogRecords2", "StatusData2"]);

            // The first cycle stops in LogRecords2, so the second starts with StatusData2 and stops there.
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((logRecords[0], 0L), (Cursor(world, "LogRecords2"), Cursor(world, "StatusData2")));
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((logRecords[0], statusData[0]), (Cursor(world, "LogRecords2"), Cursor(world, "StatusData2")));

            // The third starts with LogRecords2 again, and both drain: their groups made no file.
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((logRecords[1], statusData[1]), (Cursor(world, "LogRecords2"), Cursor(world, "StatusData2")));
            Assert.Empty(world.PublishedRows("LogRecords2"));
            Assert.Equal(4, world.PublishedLog().Count(logged => logged.Event == "gap"));
        }

        [Fact]
        public async Task AManifestLongerThanAPage_IsReadPageByPage_AndConsumedInOneCycle()
        {
            var world = PublishWorld.Create("Local", root);
            long last = 0;
            for (var entry = 0; entry <= StreamGrouper.PageSize; entry++)
            {
                last = world.AddEmptyBatch();
            }
            var rows = world.AddBatch(4, ReadPlanScenario.At(1, 0));
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(rows, Cursor(world, "LogRecords2"));
            Assert.Empty(world.State.ManifestEntries);
            Assert.Equal(world.SourceRowIds().Select(id => (id, rows)), world.PublishedRows("LogRecords2"));

            // The second page is a group of its own: the page's last empty batch and the one with rows.
            var file = Assert.Single(world.PublishedLog(), logged => logged.Event == "file");
            Assert.Equal((last, rows), (file.PositionFirst, file.PositionLast));
        }

        [Fact]
        public async Task AGroupThatComesUpShort_IsLoggedAsAGap_WithItsEntriesAndBothCounts()
        {
            var world = PublishWorld.Create("Local", root);
            var batch = world.AddBatch(10, ReadPlanScenario.At(1, 0), recordCount: 12);
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var gap = Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal(("LogRecords2", batch, batch, 2L, CycleBuilder.ShortfallReason, "{\"expected\":12,\"read\":10}"), (gap.TableName, gap.PositionFirst, gap.PositionLast, gap.RowCount, gap.Reason, gap.Detail));
            Assert.Equal(10, world.PublishedRows("LogRecords2").Count);
        }

        [Fact]
        public async Task ACycleBuildsInAFreshFolder_DeletingTheOtherCycleFolders_AndNothingElse()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(2, ReadPlanScenario.At(1, 0));
            var stale = Path.Combine(world.WorkingDirectory, "cycle-7");
            Directory.CreateDirectory(stale);
            await File.WriteAllTextAsync(Path.Combine(stale, "LogRecords2-stale.parquet"), "left by a crash", Token);
            var notACycle = Path.Combine(world.WorkingDirectory, "cycle-notes");
            Directory.CreateDirectory(notACycle);
            var notes = Path.Combine(world.WorkingDirectory, "notes.txt");
            await File.WriteAllTextAsync(notes, "the operator's", Token);

            var publisher = world.Start();
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(notACycle));
            Assert.True(File.Exists(notes));
            Assert.Empty(Directory.EnumerateDirectories(world.WorkingDirectory, "cycle-?"));
        }
    }
}
