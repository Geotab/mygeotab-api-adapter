using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Class A's read plan against rows in memory: the windows merged and read in hour slices, the device ranges less the
    /// windows, every batch row read once and no other batch's; a statement's resume and its splits returning its own rows
    /// in its own order; and the grouping of a stream's entries.
    /// </summary>
    public sealed class StreamReadPlanTests
    {
        static readonly GcapStream Stream = GcapStreamCatalog.GetByTableName("LogRecords2");
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;

        static (InMemoryAdapterTables Tables, ManifestEntry[] Entries, long[] BatchRowIds) Scenario()
        {
            var (rows, entries, batchRows) = ReadPlanScenario.Build(device => device, 1000);
            var tables = new InMemoryAdapterTables();
            foreach (var row in rows)
            {
                tables.Add("LogRecords2", row);
            }
            return (tables, entries, batchRows);
        }

        [Fact]
        public void APlan_ReadsEveryBatchRowOnce_AndNoOtherBatchs()
        {
            var (tables, entries, batchRows) = Scenario();
            var plan = ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries);
            Assert.Equal(32, plan.ExpectedRows);

            var read = plan.Statements.SelectMany(statement => tables.Read(statement)).Select(row => (long)row["id"]).ToList();
            Assert.Equal(batchRows.Order(), read.Order());
            Assert.Equal(read.Count, read.Distinct().Count());
        }

        [Fact]
        public void APlan_ReadsTheMergedWindowsInHourSlices_ThenTheDeviceRangesLessTheWindows()
        {
            var (_, entries, _) = Scenario();
            var plan = ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries);

            var windows = plan.Statements.Where(statement => statement.Shape == ReadShape.Window).Select(statement => statement.Keys).ToList();
            Assert.Equal(
                [
                    KeyRange.Closed(At(6, 0), At(6, 10)),
                    KeyRange.Closed(At(10, 0), At(10, 30)),
                    KeyRange.Closed(GcapLocator.GetWindowStart(At(11, 0), GcapKeyPrecision.OneMicrosecond), At(11, 0)),
                    new KeyRange(new KeyBound(At(14, 0), true), new KeyBound(At(15, 0), false)),
                    new KeyRange(new KeyBound(At(15, 0), true), new KeyBound(At(16, 0), false)),
                    KeyRange.Closed(At(16, 0), At(16, 30)),
                ],
                windows);
            Assert.All(plan.Statements, statement => Assert.Equal(new StampRange(Stamp, Stamp.AddSeconds(4)), statement.Stamps));

            var devices = Assert.Single(plan.Statements, statement => statement.Shape == ReadShape.DeviceRanges);
            Assert.Same(devices, plan.Statements[^1]);
            Assert.Equal(["DeviceId", "DateTime", "id"], devices.OrderColumns);
            Assert.Equal(
                [
                    new DeviceKeyRange(3, KeyRange.Closed(Day.AddHours(-1), Day.AddMinutes(-30))),
                    new DeviceKeyRange(4, new KeyRange(new KeyBound(At(8, 0), true), new KeyBound(At(10, 0), false))),
                    new DeviceKeyRange(4, new KeyRange(new KeyBound(At(10, 30), false), new KeyBound(At(10, 40), true))),
                ],
                devices.DeviceRanges);
        }

        [Fact]
        public void Windows_AreMergedWhereTheyOverlapOrTouch()
        {
            Assert.Equal(
                [(At(1, 0), At(3, 0)), (At(4, 0), At(5, 0))],
                ReadPlanner.MergeWindows([(At(2, 0), At(3, 0)), (At(4, 0), At(5, 0)), (At(1, 0), At(2, 0)), (At(2, 30), At(2, 45))]));
            Assert.Throws<InvalidDataException>(() => ReadPlanner.MergeWindows([(At(2, 0), At(1, 0))]));
        }

        [Fact]
        public void Slices_CoverAnHourEach_TheLastThroughTheEnd()
        {
            Assert.Equal([KeyRange.Closed(At(1, 0), At(2, 0))], ReadPlanner.Slices(At(1, 0), At(2, 0)));
            var slices = ReadPlanner.Slices(At(1, 0), At(2, 0).AddTicks(10));
            Assert.Equal([new KeyRange(new KeyBound(At(1, 0), true), new KeyBound(At(2, 0), false)), KeyRange.Closed(At(2, 0), At(2, 0).AddTicks(10))], slices);
            Assert.Equal([KeyRange.Closed(At(1, 0), At(1, 0))], ReadPlanner.Slices(At(1, 0), At(1, 0)));
        }

        [Fact]
        public void DeviceRanges_AreMergedPerDevice_AndWhatAWindowCoversIsLeftToIt()
        {
            var windows = ReadPlanner.MergeWindows([(At(10, 0), At(11, 0))]);
            var outside = ReadPlanner.DeviceRangesOutside(
                [
                    new GcapDeviceRange(2, At(9, 0), At(9, 30)),
                    new GcapDeviceRange(2, At(9, 30), At(10, 30)),
                    new GcapDeviceRange(1, At(10, 15), At(10, 45)),
                    new GcapDeviceRange(3, At(11, 0), At(12, 0)),
                ],
                windows);
            Assert.Equal(
                [
                    new DeviceKeyRange(2, new KeyRange(new KeyBound(At(9, 0), true), new KeyBound(At(10, 0), false))),
                    new DeviceKeyRange(3, new KeyRange(new KeyBound(At(11, 0), false), new KeyBound(At(12, 0), true))),
                ],
                outside);
        }

        [Fact]
        public void AZeroWidthDeviceRange_ADevicesSingleLateRow_IsReadOutsideTheWindows_AndLeftToAWindowThatCoversIt()
        {
            // A device with one row older than the batch's window, or all its older rows at one time, has a range from that
            // key to itself: read as the closed range [x, x], or the row is never read.
            var windows = ReadPlanner.MergeWindows([(At(10, 0), At(11, 0))]);

            Assert.Equal([new DeviceKeyRange(4, KeyRange.Closed(At(9, 15), At(9, 15)))], ReadPlanner.DeviceRangesOutside([new GcapDeviceRange(4, At(9, 15), At(9, 15))], windows));
            Assert.Equal([new DeviceKeyRange(4, KeyRange.Closed(At(9, 15), At(9, 15)))], ReadPlanner.DeviceRangesOutside([new GcapDeviceRange(4, At(9, 15), At(9, 15))], []));
            Assert.Empty(ReadPlanner.DeviceRangesOutside([new GcapDeviceRange(4, At(10, 15), At(10, 15))], windows));
            Assert.Empty(ReadPlanner.DeviceRangesOutside([new GcapDeviceRange(4, At(11, 0), At(11, 0))], windows));
        }

        [Fact]
        public void AnEntryWithNoKeys_IsSkipped_AndAnUnknownLocatorRefused()
        {
            var empty = Entry(101, 0, Stamp, At(1, 0), At(1, 0), GcapLocator.Window) with { KeyMin = null, KeyMax = null };
            Assert.Empty(ReadPlanner.PlanInsertOnlyFeed(Table, Stream, [empty]).Statements);

            var keys = Entry(102, 1, Stamp, At(1, 0), At(1, 0), GcapLocator.ForKeys([new GcapKey(Guid.NewGuid(), At(1, 0))]));
            Assert.Contains("locator kind KeyList", Assert.Throws<InvalidDataException>(() => ReadPlanner.PlanInsertOnlyFeed(Table, Stream, [keys])).Message);
        }

        [Fact]
        public void AResumedStatement_ReturnsTheRowsAfterTheLastOneRead()
        {
            var (tables, entries, _) = Scenario();
            foreach (var statement in ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries).Statements)
            {
                var whole = tables.Read(statement);
                for (var read = 0; read < whole.Count; read++)
                {
                    var resumed = tables.Read(StatementSplitter.ResumeAfter(statement, InMemoryAdapterTables.OrderKeyOf(statement, whole[read])));
                    Assert.Equal(whole.Skip(read + 1).Select(row => row["id"]), resumed.Select(row => row["id"]));
                }
            }
        }

        [Fact]
        public void ASplitStatementsHalves_ReadOneAfterTheOther_ReturnItsRowsInItsOrder()
        {
            var (tables, entries, _) = Scenario();
            foreach (var statement in ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries).Statements)
            {
                var whole = tables.Read(statement).Select(row => row["id"]).ToList();
                Assert.Equal(whole, SplitAll(statement).SelectMany(piece => tables.Read(piece)).Select(row => row["id"]));
            }

            // A part's bounds in the order hold however the statement was split.
            var devices = ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries).Statements[^1];
            var rows = tables.Read(devices);
            var bounded = devices with { After = InMemoryAdapterTables.OrderKeyOf(devices, rows[0]), Through = InMemoryAdapterTables.OrderKeyOf(devices, rows[^2]) };
            Assert.Equal(rows.Skip(1).SkipLast(1).Select(row => row["id"]), SplitAll(bounded).SelectMany(piece => tables.Read(piece)).Select(row => row["id"]));

            static IEnumerable<ReadStatement> SplitAll(ReadStatement statement) => StatementSplitter.Split(statement, UuidOrder.PostgreSql) is (ReadStatement first, ReadStatement second)
                ? SplitAll(first).Concat(SplitAll(second))
                : [statement];
        }

        [Fact]
        public void Splits_HalveADeviceListFirst_ThenKeys_DownToAMinute()
        {
            var ranges = Enumerable.Range(1, 3).Select(device => new DeviceKeyRange(device, KeyRange.Closed(At(1, 0), At(1, 10)))).ToList();
            var (first, second) = StatementSplitter.Split(ReadStatement.ForDeviceRanges(Table, ranges, null), UuidOrder.PostgreSql).Value;
            Assert.Equal([1L], first.DeviceRanges.Select(range => range.DeviceId));
            Assert.Equal([2L, 3L], second.DeviceRanges.Select(range => range.DeviceId));

            var (low, high) = StatementSplitter.Split(first, UuidOrder.PostgreSql).Value;
            Assert.Equal(new KeyRange(new KeyBound(At(1, 0), true), new KeyBound(At(1, 5), false)), low.DeviceRanges[0].Keys);
            Assert.Equal(KeyRange.Closed(At(1, 5), At(1, 10)), high.DeviceRanges[0].Keys);

            Assert.Null(StatementSplitter.Split(ReadStatement.ForWindow(Table, KeyRange.Closed(At(1, 0), At(1, 1)), null), UuidOrder.PostgreSql));
            var (early, late) = StatementSplitter.Split(ReadStatement.ForWindow(Table, KeyRange.Closed(At(1, 0), At(1, 1).AddTicks(30)), null), UuidOrder.PostgreSql).Value;
            Assert.Equal(At(1, 0).AddTicks(300_000_010), early.Keys.To.Value.Value);
            Assert.False(early.Keys.To.Value.Inclusive);
            Assert.Equal(late.Keys.From.Value.Value, early.Keys.To.Value.Value);
        }

        [Fact]
        public void Groups_TakeConsecutiveEntriesUpToFiftyThousandRows_TheFirstWhole()
        {
            ManifestEntry Batch(long id, int count) => Entry(id, count, Stamp, At(1, 0), At(1, 0), GcapLocator.Window);
            var groups = StreamGrouper.Group([Batch(1, 30_000), Batch(2, 20_000), Batch(3, 1), Batch(4, 60_000), Batch(5, 10)]);
            Assert.Equal(new[] { new[] { 1L, 2L }, new[] { 3L }, new[] { 4L }, new[] { 5L } }, groups.Select(group => group.Entries.Select(entry => entry.Id).ToArray()));
            Assert.Equal((1L, 2L, 2L, 50_000L), (groups[0].FirstEntryId, groups[0].LastEntryId, groups[0].Position, groups[0].RecordCount));
            Assert.Empty(StreamGrouper.Group([]));
            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([Batch(2, 1), Batch(2, 1)]));
            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([Batch(3, 30_000), Batch(4, 30_000), Batch(1, 1)]));
        }

        [Fact]
        public void Groups_NeverMixStreams_AnEntryOfAnotherTableOrServiceIsRefused()
        {
            ManifestEntry Batch(long id) => Entry(id, 1, Stamp, At(1, 0), At(1, 0), GcapLocator.Window);
            var otherTable = Batch(2) with { TableName = "StatusData2", ServiceId = "StatusDataProcessor2" };
            var otherService = Batch(3) with { ServiceId = "StatusDataProcessor2" };
            // One service writes several tables (the DVIR processor writes three), so the table is checked on its own.
            var otherTableOfTheService = Batch(5) with { TableName = "BinaryData2" };

            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([Batch(1), otherTable]));
            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([Batch(1), otherService]));
            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([Batch(1), otherTableOfTheService]));
            Assert.Throws<ArgumentException>(() => StreamGrouper.Group([otherTable, Batch(4)]));
            Assert.Single(StreamGrouper.Group([Batch(1), Batch(2), Batch(3)]));
        }
    }
}
