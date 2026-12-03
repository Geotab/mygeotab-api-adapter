using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Every class of stream published over a world in memory: BinaryData2's windows and AuditLogs2's key list, a location
    /// table, a partitioned upsert and a reference table with a refresh's bracket, each row once at its group's position;
    /// a reference table's rows also come in its first start's snapshot, tagged at that position, where the first start
    /// overlaps the stream. A location stream stops at its first unsettled intent, an update its count saw half-done, and
    /// takes it up next cycle; a short intent is published with a gap once its count has held; a superseded one is
    /// consumed without rows once the grace period has passed; and an upsert's and a reference table's counts are
    /// informational.
    /// </summary>
    public sealed class PublishOtherStreamsTests : IDisposable
    {
        const string Locations = "StatusDataLocations2";

        static readonly string[] OtherTables = ["BinaryData2", "AuditLogs2", Locations, "ShipmentLogs2", "ZoneTypes2"];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-other-tests", Guid.NewGuid().ToString("N"));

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

        static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:D12}");

        // A published row: a uuid comes back as its text, the type the files give it.
        static (object Id, long Position) Row(object id, long position) => (id is Guid uuid ? uuid.ToString("D") : id, position);

        static Dictionary<string, object> Location(long id, DateTime key, DateTime stamp, bool processed = true) =>
            new() { ["id"] = id, ["DeviceId"] = PublishWorld.DeviceId, ["DateTime"] = key, ["LongLatProcessed"] = processed, ["RecordLastChangedUtc"] = stamp };

        // One entry of each class, with its rows: BinaryData2's window, AuditLogs2's key list, a location intent its update
        // fulfilled beside a row not yet processed, a partitioned upsert, and a reference table's refresh whose soft delete
        // took the database's clock, which runs behind the adapter's here. Returns the entries' ids, in that order.
        static long[] AddOneOfEachClass(PublishWorld world)
        {
            var stamp = PublishWorld.Stamp;
            foreach (var (id, key) in new[] { (Id(1), At(1, 0)), (Id(2), At(1, 5)) })
            {
                world.AddRow("BinaryData2", new Dictionary<string, object> { ["id"] = id, ["GeotabId"] = $"b{id}", ["ControllerId"] = "controller", ["Data"] = new byte[] { 1, 2 }, ["DateTime"] = key, ["DeviceId"] = PublishWorld.DeviceId, ["RecordCreationTimeUtc"] = stamp });
            }
            var binary = world.AddStreamEntry("BinaryData2", 2, stamp, stamp, At(1, 0), At(1, 5));
            // SQL Server keeps a seventh digit the key list drops.
            world.AddRow("AuditLogs2", new Dictionary<string, object> { ["id"] = Id(11), ["GeotabId"] = "a11", ["DateTime"] = At(2, 0).AddTicks(3), ["RecordCreationTimeUtc"] = stamp });
            world.AddRow("AuditLogs2", new Dictionary<string, object> { ["id"] = Id(12), ["GeotabId"] = "a12", ["DateTime"] = At(2, 30), ["RecordCreationTimeUtc"] = stamp });
            var audit = world.AddStreamEntry("AuditLogs2", 2, stamp, stamp, At(2, 0), At(2, 30).AddMicroseconds(1), GcapLocator.ForKeys([new GcapKey(Id(11), At(2, 0)), new GcapKey(Id(12), At(2, 30))]));
            var located = stamp.AddSeconds(30);
            world.AddRow(Locations, Location(21, At(3, 0), located));
            world.AddRow(Locations, Location(22, At(3, 10), located));
            world.AddRow(Locations, Location(23, At(3, 20), stamp, processed: false));
            var intent = world.AddStreamEntry(Locations, 2, located, located, At(3, 0), At(3, 20));
            world.AddRow("ShipmentLogs2", new Dictionary<string, object> { ["id"] = Id(31), ["GeotabId"] = "s31", ["DateTime"] = At(4, 0), ["RecordLastChangedUtc"] = stamp });
            world.AddRow("ShipmentLogs2", new Dictionary<string, object> { ["id"] = Id(32), ["GeotabId"] = "s32", ["DateTime"] = At(5, 0), ["RecordLastChangedUtc"] = stamp.AddSeconds(1) });
            var shipments = world.AddStreamEntry("ShipmentLogs2", 2, stamp, stamp.AddSeconds(1), At(4, 0), At(5, 0));
            world.AddRow("ZoneTypes2", new Dictionary<string, object> { ["id"] = 41L, ["GeotabId"] = "z41", ["Name"] = "depot", ["EntityStatus"] = 1, ["RecordLastChangedUtc"] = stamp });
            world.AddRow("ZoneTypes2", new Dictionary<string, object> { ["id"] = 42L, ["GeotabId"] = "z42", ["Name"] = "retired", ["EntityStatus"] = 0, ["RecordLastChangedUtc"] = stamp.AddSeconds(-55) });
            var zoneTypes = world.AddStreamEntry("ZoneTypes2", 1, stamp, stamp, null, null, bracketMin: stamp.AddSeconds(-60), bracketMax: stamp.AddSeconds(-50));
            return [binary, audit, intent, shipments, zoneTypes];
        }

        // Each row of AddOneOfEachClass's published once at its entry's position, and the reference table's again in its
        // first start's snapshot, tagged there; the cursors and the marker at the entries.
        static async Task AssertOneOfEachClassPublishedAsync(PublishWorld world, Publisher publisher, long[] entries)
        {
            Assert.Equal([Row(Id(1), entries[0]), Row(Id(2), entries[0])], world.PublishedIds("BinaryData2"));
            Assert.Equal([Row(Id(11), entries[1]), Row(Id(12), entries[1])], world.PublishedIds("AuditLogs2"));
            Assert.Equal([Row(21L, entries[2]), Row(22L, entries[2])], world.PublishedIds(Locations));
            Assert.Equal([Row(Id(31), entries[3]), Row(Id(32), entries[3])], world.PublishedIds("ShipmentLogs2"));
            Assert.Equal([Row(41L, entries[4]), Row(41L, entries[4]), Row(42L, entries[4]), Row(42L, entries[4])], world.PublishedIds("ZoneTypes2"));
            var log = world.PublishedLog();
            Assert.Equal(6, log.Count(logged => logged.Event == "file"));
            Assert.Equal(["ZoneTypes2"], log.Where(logged => logged.Event == "snapshot_completed").Select(logged => logged.TableName));
            Assert.DoesNotContain(log, logged => logged.Event == "gap");
            var marker = (await publisher.Markers.ReadAsync(Token)).Content;
            Assert.Equal(entries, OtherTables.Select(table => marker.Streams[table].LastConsumed.Id));
            Assert.Equal(entries[2], world.State.Progress[(Locations, "StatusDataLocationService2")]);
            Assert.Empty(world.State.ManifestEntries);
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task EveryClass_PublishesItsRowsOnce_AtItsGroupsPosition(string kind)
        {
            var world = PublishWorld.Create(kind, root);
            var entries = AddOneOfEachClass(world);
            var publisher = world.Start(tables: OtherTables);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            await AssertOneOfEachClassPublishedAsync(world, publisher, entries);
        }

        [Fact]
        public async Task EveryClassesFiles_LostWithTheirMachineAfterTheCycleWasRecorded_AreBuiltAgainFromTheirBounds()
        {
            var world = PublishWorld.Create("Local", root);
            var entries = AddOneOfEachClass(world);
            var crashed = world.Start(tables: OtherTables);
            crashed.Faults.CrashAt = FaultPoint.CycleRecorded;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token));
            Directory.Delete(world.WorkingDirectory, recursive: true);

            var fresh = world.Start(tables: OtherTables);
            var runs = 0;
            while (await fresh.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++runs < 4, "The fresh publisher kept finding work.");
            }
            await AssertOneOfEachClassPublishedAsync(world, fresh, entries);
        }

        [Fact]
        public async Task ALocationStream_StopsAtAnIntentItsCountSawHalfDone_AndTakesItUpOnceTheUpdateIsSeen()
        {
            var world = PublishWorld.Create("Local", root);
            var first = PublishWorld.Stamp.AddSeconds(10);
            var second = PublishWorld.Stamp.AddSeconds(20);
            var third = PublishWorld.Stamp.AddSeconds(30);
            world.AddRow(Locations, Location(1, At(1, 0), first));
            world.AddRow(Locations, Location(2, At(1, 5), first));
            world.AddRow(Locations, Location(3, At(2, 0), second));
            // The update's second row, which the count doesn't see yet: unprocessed, as it was before the update.
            var halfDone = world.AddRow(Locations, Location(4, At(2, 5), PublishWorld.Stamp, processed: false));
            world.AddRow(Locations, Location(5, At(3, 0), third));
            var intent1 = world.AddStreamEntry(Locations, 2, first, first, At(1, 0), At(1, 5));
            var intent2 = world.AddStreamEntry(Locations, 2, second, second, At(2, 0), At(2, 5));
            var intent3 = world.AddStreamEntry(Locations, 1, third, third, At(3, 0), At(3, 0));
            var publisher = world.Start(tables: [Locations]);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal([Row(1L, intent1), Row(2L, intent1)], world.PublishedIds(Locations));
            Assert.Equal(intent1, (await publisher.Markers.ReadAsync(Token)).Content.Streams[Locations].LastConsumed.Id);

            halfDone["LongLatProcessed"] = true;
            halfDone["RecordLastChangedUtc"] = second;
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal([Row(1L, intent1), Row(2L, intent1), Row(3L, intent3), Row(4L, intent3), Row(5L, intent3)], world.PublishedIds(Locations));
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal(intent3, (await publisher.Markers.ReadAsync(Token)).Content.Streams[Locations].LastConsumed.Id);
            Assert.Equal(intent2, intent3 - 1);
        }

        [Fact]
        public async Task AShortIntent_IsPublishedWithAGap_OnceItsCountHasHeldForTheHoldTime()
        {
            var world = PublishWorld.Create("Local", root);
            var stamp = PublishWorld.Stamp.AddSeconds(10);
            world.AddRow(Locations, Location(1, At(1, 0), stamp));
            world.AddRow(Locations, Location(2, At(1, 5), stamp));
            var intent = world.AddStreamEntry(Locations, 3, stamp, stamp, At(1, 0), At(1, 10));
            var publisher = world.Start(tables: [Locations]);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.PublishedIds(Locations));
            world.Clock.Advance(LocationSettledRule.HoldTime - TimeSpan.FromSeconds(1));
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            world.Clock.Advance(TimeSpan.FromSeconds(1));

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal([Row(1L, intent), Row(2L, intent)], world.PublishedIds(Locations));
            var gap = Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal((Locations, intent, intent, 1L, CycleBuilder.ShortfallReason, "{\"expected\":3,\"read\":2}"), (gap.TableName, gap.PositionFirst, gap.PositionLast, gap.RowCount, gap.Reason, gap.Detail));
        }

        [Fact]
        public async Task ASupersededIntent_IsConsumedWithoutRows_OnceALaterIntentHasBeenFulfilledForTheGracePeriod()
        {
            var world = PublishWorld.Create("Local", root);
            var later = PublishWorld.Stamp.AddSeconds(20);
            // The later intent's update took the earlier one's rows.
            world.AddRow(Locations, Location(1, At(1, 0), later));
            world.AddRow(Locations, Location(2, At(1, 5), later));
            var earlier = world.AddStreamEntry(Locations, 2, PublishWorld.Stamp.AddSeconds(10), PublishWorld.Stamp.AddSeconds(10), At(1, 0), At(1, 5));
            var fulfilled = world.AddStreamEntry(Locations, 2, later, later, At(1, 0), At(1, 5));
            var publisher = world.Start(tables: [Locations]);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.PublishedIds(Locations));
            world.Clock.Advance(LocationSettledRule.HoldTime);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal([Row(1L, fulfilled), Row(2L, fulfilled)], world.PublishedIds(Locations));
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.Event == "gap");
            Assert.Equal(fulfilled, (await publisher.Markers.ReadAsync(Token)).Content.Streams[Locations].LastConsumed.Id);
            Assert.Equal(earlier, fulfilled - 1);
        }

        [Fact]
        public async Task AnUpsertsAndAReferenceTablesCounts_AreInformational_AndRaiseNoGap()
        {
            var world = PublishWorld.Create("Local", root);
            var stamp = PublishWorld.Stamp;
            world.AddRow("ShipmentLogs2", new Dictionary<string, object> { ["id"] = Id(1), ["GeotabId"] = "s1", ["DateTime"] = At(1, 0), ["RecordLastChangedUtc"] = stamp });
            // Updated since by a later batch, which publishes it.
            world.AddRow("ShipmentLogs2", new Dictionary<string, object> { ["id"] = Id(2), ["GeotabId"] = "s2", ["DateTime"] = At(1, 5), ["RecordLastChangedUtc"] = stamp.AddMinutes(5) });
            var shipments = world.AddStreamEntry("ShipmentLogs2", 2, stamp, stamp, At(1, 0), At(1, 5));
            world.AddRow("ZoneTypes2", new Dictionary<string, object> { ["id"] = 1L, ["GeotabId"] = "z1", ["Name"] = "depot", ["EntityStatus"] = 1, ["RecordLastChangedUtc"] = stamp });
            var zoneTypes = world.AddStreamEntry("ZoneTypes2", 3, stamp, stamp, null, null);
            var publisher = world.Start(tables: ["ShipmentLogs2", "ZoneTypes2"]);

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal([Row(Id(1), shipments)], world.PublishedIds("ShipmentLogs2"));
            // The stream's row, and the first start's snapshot's.
            Assert.Equal([Row(1L, zoneTypes), Row(1L, zoneTypes)], world.PublishedIds("ZoneTypes2"));
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.Event == "gap");
        }
    }
}
