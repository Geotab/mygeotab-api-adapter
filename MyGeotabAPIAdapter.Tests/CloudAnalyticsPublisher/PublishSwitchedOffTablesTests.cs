using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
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
    /// A switched-off table's stream through whole cycles: each cycle consumes its entries unread to their end, its cursor
    /// at the last and the lowest key among them kept as the table's skipped key, lowered and never raised; nothing of it
    /// is published, the marker holds its last entry, and the purge deletes its entries. A backlog over pages goes in one
    /// cycle, its lowest key kept from whichever page has it; a location table's intents go unsettled; a reference table's
    /// unkeyed batches keep no key; a cap on the switched-on streams doesn't hold it; a crash after the cycle's
    /// announcement leaves it to the finished cycle; its purge summaries are deleted at the next cycle's start, their
    /// lowest key kept and nothing repaired; a write of it found unannounced lowers the key once, and a writer gap is
    /// deleted, lowering it again, with no repair; switched back on under <c>None</c>, it's exported from the lowest key it
    /// skipped and its stream carries on from its cursor, by the first start of a generation that a reset starts at the
    /// same start-up too, with no second run; and a stream both built and consumed unread is refused.
    /// </summary>
    public sealed class PublishSwitchedOffTablesTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-switched-off-tests", Guid.NewGuid().ToString("N"));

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

        static long Cursor(PublishWorld world, string table) => world.State.Progress[(table, GcapStreamCatalog.GetByTableName(table).ServiceId)];

        static async Task<DateTime?> SkippedKeyAsync(PublishWorld world, string table) =>
            (await world.State.ReadPublishedTablesAsync(Token)).Single(row => row.TableName == table).SkippedKeyMin;

        // A StatusData2 batch keyed from keyMin to keyMax, and its row, which the adapter holds and no file may carry.
        static long AddStatusData(PublishWorld world, long id, DateTime keyMin, DateTime keyMax)
        {
            world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = id, ["GeotabId"] = $"s{id}", ["Data"] = 1.5, ["DateTime"] = keyMin, ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            return world.AddStreamEntry("StatusData2", 1, PublishWorld.Stamp, PublishWorld.Stamp, keyMin, keyMax);
        }

        [Fact]
        public async Task ItsEntries_AreConsumedUnread_ItsCursorAtTheLast_ItsLowestKeyKept_AndNothingOfItPublished()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            AddStatusData(world, 11, Utc(2025, 3, 1), Utc(2025, 3, 2));
            AddStatusData(world, 12, Utc(2025, 1, 15), Utc(2025, 1, 16));
            var last = AddStatusData(world, 13, Utc(2025, 2, 1), Utc(2025, 2, 1));
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((last, (DateTime?)Utc(2025, 1, 15)), (Cursor(world, "StatusData2"), await SkippedKeyAsync(world, "StatusData2")));
            Assert.Empty(world.PublishedRows("StatusData2"));
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.TableName == "StatusData2");
            Assert.Equal(last, (await publisher.Markers.ReadAsync(Token)).Content.Streams["StatusData2"].LastConsumed.Id);
            // Consumed, they're purged as the cycle ends.
            Assert.DoesNotContain(world.State.ManifestEntries, entry => entry.TableName == "StatusData2");
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));

            // A later entry keyed below lowers the key; one keyed above, or one with no key, doesn't raise it.
            AddStatusData(world, 14, Utc(2025, 1, 10), Utc(2025, 1, 10));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(Utc(2025, 1, 10), await SkippedKeyAsync(world, "StatusData2"));
            AddStatusData(world, 15, Utc(2025, 4, 1), Utc(2025, 4, 1));
            var unkeyed = world.AddEmptyBatch("StatusData2");
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal((unkeyed, (DateTime?)Utc(2025, 1, 10)), (Cursor(world, "StatusData2"), await SkippedKeyAsync(world, "StatusData2")));
            Assert.Empty(world.PublishedRows("StatusData2"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABacklogOfMoreThanAPage_IsConsumedInOneCycle_ItsLowestKeyKeptFromEitherPage(bool lowestOnTheLastPage)
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            long last = 0;
            for (var entry = 0; entry <= StreamGrouper.PageSize; entry++)
            {
                var key = Utc(2025, 1, 1).AddMinutes(lowestOnTheLastPage ? StreamGrouper.PageSize - entry : entry);
                last = world.AddStreamEntry("StatusData2", 1, PublishWorld.Stamp, PublishWorld.Stamp, key, key);
            }

            Assert.Equal(CycleOutcome.Published, await world.Start().Cycle.RunAsync(Token));
            Assert.Equal((last, (DateTime?)Utc(2025, 1, 1)), (Cursor(world, "StatusData2"), await SkippedKeyAsync(world, "StatusData2")));
        }

        [Fact]
        public async Task ALocationTablesIntents_AreConsumedUnsettled_AndAReferenceTablesBatches_KeepNoKey()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            var intent = world.AddStreamEntry("StatusDataLocations2", 5, PublishWorld.Stamp, PublishWorld.Stamp, Utc(2025, 1, 5), Utc(2025, 1, 6));
            var devices = world.AddStreamEntry("Devices2", 2, PublishWorld.Stamp, PublishWorld.Stamp, null, null);

            Assert.Equal(CycleOutcome.Published, await world.Start().Cycle.RunAsync(Token));
            Assert.Equal((intent, devices), (Cursor(world, "StatusDataLocations2"), Cursor(world, "Devices2")));
            Assert.Equal(((DateTime?)Utc(2025, 1, 5), (DateTime?)null), (await SkippedKeyAsync(world, "StatusDataLocations2"), await SkippedKeyAsync(world, "Devices2")));
        }

        [Fact]
        public async Task ACapOnTheSwitchedOnStreams_DoesntHoldIt()
        {
            var world = PublishWorld.Create("Local", root);
            var first = world.AddBatch(3, ReadPlanScenario.At(1, 0), recordCount: 30_000);
            world.AddBatch(3, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1), recordCount: 30_000);
            var skipped = AddStatusData(world, 11, Utc(2025, 1, 15), Utc(2025, 1, 16));

            // A file a cycle, of one batch's group.
            Assert.Equal(CycleOutcome.StoppedAtCap, await world.Start(CycleCaps.Default with { MaxFiles = 1 }, targetBytes: 6L * 1024 * 1024).Cycle.RunAsync(Token));
            Assert.Equal((first, skipped), (Cursor(world, "LogRecords2"), Cursor(world, "StatusData2")));
            Assert.Equal(Utc(2025, 1, 15), await SkippedKeyAsync(world, "StatusData2"));
        }

        [Fact]
        public async Task ACrashAfterTheCyclesAnnouncement_LeavesItToTheFinishedCyclesRecord()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            var last = AddStatusData(world, 11, Utc(2025, 1, 15), Utc(2025, 1, 16));
            var crashed = world.Start();
            crashed.Faults.CrashAt = FaultPoint.CycleAnnounced;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Assert.Equal((0L, (DateTime?)null), (Cursor(world, "StatusData2"), await SkippedKeyAsync(world, "StatusData2")));

            // A fresh publisher finishes the cycle from its record, and finds nothing more.
            Assert.Equal(CycleOutcome.NothingToDo, await world.Start().Cycle.RunAsync(Token));
            Assert.Equal((last, (DateTime?)Utc(2025, 1, 15)), (Cursor(world, "StatusData2"), await SkippedKeyAsync(world, "StatusData2")));
            Assert.Empty(world.PublishedRows("StatusData2"));
        }

        [Fact]
        public async Task ItsPurgeSummaries_AreDeletedAtTheNextCyclesStart_TheirLowestKeyKept_AndNothingRepaired()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            AddStatusData(world, 11, Utc(2025, 3, 1), Utc(2025, 3, 2));
            var publisher = world.Start();
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(Utc(2025, 3, 1), await SkippedKeyAsync(world, "StatusData2"));

            // The safety net purged batches of it before the skip consumed them.
            world.State.AddPurgeSummary(new PurgeSummaryRow(0, "StatusData2", "StatusDataProcessor2", 50, 52, 3, 30, PublishWorld.Stamp, PublishWorld.Stamp, Utc(2025, 2, 10), Utc(2025, 2, 20), null));
            world.State.AddPurgeSummary(new PurgeSummaryRow(0, "StatusData2", "StatusDataProcessor2", 53, 54, 2, 20, PublishWorld.Stamp, PublishWorld.Stamp, Utc(2025, 2, 15), Utc(2025, 2, 16), null));

            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.State.PurgeSummaries);
            Assert.Equal(Utc(2025, 2, 10), await SkippedKeyAsync(world, "StatusData2"));
            Assert.Empty(world.State.ExportRuns);
            Assert.Empty(world.PublishedRows("StatusData2"));
        }

        [Fact]
        public async Task AWriteFoundUnannounced_AndAWriterGap_LowerItsKey_AndGetNoRepair()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddEmptyBatch("LogRecords2");
            var publisher = world.Start();
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var stamp = PublishWorld.Stamp;
            var lookback = TimeSpan.FromDays(world.RepairLookbackDays);
            int Registrations() => world.State.Calls.Count(call => call == nameof(IPublisherStateStore.RegisterRunsAsync));

            // A copy writes StatusData2 with the switch off: found at the second cycle that sees it, it lowers the key to
            // where the repair's would have started, once.
            var index = world.Source.TrackingRows.FindIndex(row => row.ServiceId == "StatusDataProcessor2");
            world.Source.TrackingRows[index] = new TrackingRow("StatusDataProcessor2", "ADAPTER-2", stamp.AddMinutes(5));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Null(await SkippedKeyAsync(world, "StatusData2"));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(stamp - WriterGaps.StampMargin - lookback, await SkippedKeyAsync(world, "StatusData2"));
            var registrations = Registrations();
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(registrations, Registrations());

            // A copy restarting with the switch on records an earlier gap: deleted, it lowers the key again.
            world.State.AddWriterGap(new WriterGapRow(0, "StatusDataProcessor2", "StatusData2", "ADAPTER-3", stamp.AddDays(-3), stamp.AddDays(-2)));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.State.WriterGapRows);
            Assert.Equal(stamp.AddDays(-3) - WriterGaps.StampMargin - lookback, await SkippedKeyAsync(world, "StatusData2"));
            Assert.Empty(world.State.ExportRuns);
        }

        [Fact]
        public async Task SwitchedBackOnUnderNone_ItsExportReadsFromTheLowestKeyItSkipped_AndItsStreamCarriesOnFromItsCursor()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.PartitionBoundaries["StatusData2"] = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
            world.AddEmptyBatch("LogRecords2");
            // A row its stream published before it was switched off, which no entry carries now; then, while it's off,
            // two batches consumed unread, their lowest key kept.
            world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = 10L, ["GeotabId"] = "s10", ["Data"] = 1.5, ["DateTime"] = Utc(2024, 12, 20), ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            AddStatusData(world, 11, Utc(2025, 2, 10), Utc(2025, 2, 10));
            AddStatusData(world, 12, Utc(2025, 1, 15), Utc(2025, 1, 15));
            Assert.Equal(CycleOutcome.Published, await world.Start().Cycle.RunAsync(Token));
            Assert.Equal(Utc(2025, 1, 15), await SkippedKeyAsync(world, "StatusData2"));
            // A batch written while the publisher is stopped.
            var waiting = AddStatusData(world, 13, Utc(2025, 3, 5), Utc(2025, 3, 5));

            // Switched back on under None, it's exported from that key at the tag of its last entry, and the stream
            // publishes that entry's batch: the rows it skipped and the waiting one, and not the one published before.
            var publisher = world.Start(tables: ["LogRecords2", "StatusData2"]);
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 10, "The publisher kept finding work.");
            }

            Assert.Equal([(11L, waiting), (12L, waiting), (13L, waiting), (13L, waiting)], world.PublishedRows("StatusData2"));
            var run = world.State.ExportRuns.Single();
            Assert.Equal(("StatusData2", RunKind.Export, RunReasons.SwitchedOn, (DateTime?)Utc(2025, 1, 15), waiting, RunState.Done), (run.TableName, run.Kind, run.Reason, run.CutoffFrom, run.PositionTag, run.State));
            Assert.Equal((true, (DateTime?)null), (world.State.PublishedTable("StatusData2").Enabled, await SkippedKeyAsync(world, "StatusData2")));
            Assert.Equal(waiting, Cursor(world, "StatusData2"));
        }

        // As above, but a reset starts a generation at the same start-up: the generation's first start exports the table
        // from the key it skipped, and its record switches the row on, so the start-up's switches register no second run.
        // A crash after the reservation leaves the start to be finished from the same rows; one after the record, to carry
        // on from it.
        [Theory]
        [InlineData(null)]
        [InlineData(FaultPoint.GenerationReserved)]
        [InlineData(FaultPoint.GenerationStartCompleted)]
        public async Task SwitchedBackOnAsAResetStartsAGeneration_ItsFirstStartExportsFromTheLowestKeyItSkipped_AndNoSwitchAddsAnother(FaultPoint? crashAt)
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.PartitionBoundaries["StatusData2"] = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
            world.AddEmptyBatch("LogRecords2");
            world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = 10L, ["GeotabId"] = "s10", ["Data"] = 1.5, ["DateTime"] = Utc(2024, 12, 20), ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            AddStatusData(world, 11, Utc(2025, 2, 10), Utc(2025, 2, 10));
            AddStatusData(world, 12, Utc(2025, 1, 15), Utc(2025, 1, 15));
            Assert.Equal(CycleOutcome.Published, await world.Start().Cycle.RunAsync(Token));
            Assert.Equal(Utc(2025, 1, 15), await SkippedKeyAsync(world, "StatusData2"));
            var waiting = AddStatusData(world, 13, Utc(2025, 3, 5), Utc(2025, 3, 5));
            var first = (await world.State.ReadInstanceAsync(Token)).DestinationId;
            world.State.Instance = world.State.Instance with { ResetPending = true };

            if (crashAt is FaultPoint point)
            {
                var crashed = world.Start(tables: ["LogRecords2", "StatusData2"]);
                crashed.Faults.CrashAt = point;
                await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            }
            var publisher = world.Start(tables: ["LogRecords2", "StatusData2"]);
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 10, "The publisher kept finding work.");
            }

            var marker = (await publisher.Markers.ReadAsync(Token)).Content;
            Assert.Equal(("reset", first), (marker.GenerationReason, (Guid?)marker.DestinationId));
            Assert.Equal([(11L, waiting), (12L, waiting), (13L, waiting), (13L, waiting)], world.PublishedRows("StatusData2"));
            var run = world.State.ExportRuns.Single();
            Assert.Equal(("StatusData2", RunKind.Export, RunReasons.FirstStart, (DateTime?)Utc(2025, 1, 15), waiting, RunState.Done, marker.Generation), (run.TableName, run.Kind, run.Reason, run.CutoffFrom, run.PositionTag, run.State, run.Generation));
            Assert.Equal((true, (DateTime?)null), (world.State.PublishedTable("StatusData2").Enabled, await SkippedKeyAsync(world, "StatusData2")));
            Assert.Equal(waiting, Cursor(world, "StatusData2"));
        }

        [Fact]
        public void AStreamBothBuiltAndConsumedUnread_IsRefused()
        {
            var world = PublishWorld.Create("Local", root);
            var refused = Assert.Throws<ArgumentException>(() => world.Start(skippedTables: ["StatusData2", "LogRecords2"]));
            Assert.Equal(("skippedStreams", "LogRecords2's stream is both built and consumed unread. (Parameter 'skippedStreams')"), (refused.ParamName, refused.Message));
        }
    }
}
