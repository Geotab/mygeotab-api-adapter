using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The read plans of the streams other than the device feeds, against rows in memory: AuditLogs2's key list, each
    /// key a microsecond wide and less the windows, in the engine's id order; class U's stamp range within its keys;
    /// class R's stamp range and brackets; class L's hour slices by exact stamps, and its counts.
    /// </summary>
    public sealed class OtherStreamsReadPlanTests
    {
        static readonly TableDeclaration AuditLogs = TableDeclarations.AuditLogs2;
        static readonly TableDeclaration ExceptionEvents = TableDeclarations.ExceptionEvents2;
        static readonly TableDeclaration Devices = TableDeclarations.Devices2;
        static readonly TableDeclaration Locations = TableDeclarations.StatusDataLocations2;

        static ManifestEntry Entry(TableDeclaration table, long id, int count, DateTime stampMin, DateTime stampMax, DateTime? keyMin, DateTime? keyMax, GcapLocator locator = null, DateTime? bracketMin = null, DateTime? bracketMax = null, short kind = GcapManifestEntry.BatchEntryKind)
        {
            locator ??= GcapLocator.None;
            var stream = GcapStreamCatalog.GetByTableName(table.TableName);
            return new ManifestEntry(id, table.TableName, stream.ServiceId, kind, null, count, stampMin, stampMax, bracketMin, bracketMax, keyMin, keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), stampMax);
        }

        static ManifestEntry Intent(long id, int count, DateTime stamp, DateTime keyMin, DateTime keyMax) =>
            Entry(Locations, id, count, stamp, stamp, keyMin, keyMax, kind: GcapManifestEntry.LocationIntentEntryKind);

        static Dictionary<string, object> AuditLog(Guid id, DateTime key, DateTime stamp) => new() { ["id"] = id, ["DateTime"] = key, ["RecordCreationTimeUtc"] = stamp };

        static Dictionary<string, object> Location(long id, DateTime key, DateTime stamp, bool processed = true) => new() { ["id"] = id, ["DateTime"] = key, ["RecordLastChangedUtc"] = stamp, ["LongLatProcessed"] = processed };

        static IEnumerable<ReadStatement> SplitAll(ReadStatement statement, IComparer<Guid> uuidOrder) => StatementSplitter.Split(statement, uuidOrder) is (ReadStatement first, ReadStatement second)
            ? SplitAll(first, uuidOrder).Concat(SplitAll(second, uuidOrder))
            : [statement];

        static Guid[] Guids(int count)
        {
            var random = new Random(7);
            return Enumerable.Range(0, count).Select(_ =>
            {
                var bytes = new byte[16];
                random.NextBytes(bytes);
                return new Guid(bytes);
            }).ToArray();
        }

        static KeyRange Microsecond(DateTime key) => new(new KeyBound(key, true), new KeyBound(key.AddMicroseconds(1), false));

        [Fact]
        public void AKeyList_ReadsEachListedRowOnce_LeavingWhatAWindowReadsToIt()
        {
            var ids = Guids(8);
            var tables = new InMemoryAdapterTables();
            // SQL Server keeps a seventh digit the list drops, so the rows lie a little after their listed keys.
            var rows = new[]
            {
                AuditLog(ids[0], At(1, 0).AddTicks(3), Stamp),
                AuditLog(ids[1], At(1, 20).AddTicks(9), Stamp),
                AuditLog(ids[2], At(2, 5), Stamp),
                AuditLog(ids[3], At(2, 0), Stamp.AddSeconds(1)),
                AuditLog(ids[4], At(2, 10), Stamp.AddSeconds(1)),
                AuditLog(ids[5], At(2, 10).AddTicks(5), Stamp),
                // Another row a microsecond away from a listed key, and a listed row a later batch re-stamped.
                AuditLog(ids[6], At(1, 0).AddTicks(10), Stamp),
                AuditLog(ids[7], At(1, 40), Stamp.AddMinutes(5)),
            };
            foreach (var row in rows)
            {
                tables.Add("AuditLogs2", row);
            }
            var listed = GcapLocator.ForKeys(
            [
                new GcapKey(ids[0], At(1, 0)),
                new GcapKey(ids[1], At(1, 20)),
                new GcapKey(ids[2], At(2, 5)),
                new GcapKey(ids[5], At(2, 10)),
                new GcapKey(ids[7], At(1, 40)),
            ]);
            var entries = new[]
            {
                Entry(AuditLogs, 11, 5, Stamp, Stamp, At(1, 0), At(2, 10).AddMicroseconds(1), listed),
                Entry(AuditLogs, 12, 2, Stamp.AddSeconds(1), Stamp.AddSeconds(1), At(2, 0), At(2, 10), GcapLocator.Window),
                // The same keys again, as a retried batch would list them, are read once.
                Entry(AuditLogs, 13, 1, Stamp, Stamp, At(1, 0), At(1, 0), GcapLocator.ForKeys([new GcapKey(ids[0], At(1, 0))])),
            };

            var plan = ReadPlanner.PlanInsertOnlyFeed(AuditLogs, GcapStreamCatalog.GetByTableName("AuditLogs2"), entries);

            Assert.Equal(8, plan.ExpectedRows);
            Assert.Equal([ReadShape.Window, ReadShape.KeyList], plan.Statements.Select(statement => statement.Shape));
            var keyList = plan.Statements[1];
            Assert.Equal(["id", "DateTime"], keyList.OrderColumns);
            Assert.Equal(new StampRange(Stamp, Stamp.AddSeconds(1)), keyList.Stamps);
            // The key inside the window is left to it; the one at its end keeps only what lies after it.
            Assert.Equal(
                new[]
                {
                    new ListedKey(ids[0], Microsecond(At(1, 0))),
                    new ListedKey(ids[1], Microsecond(At(1, 20))),
                    new ListedKey(ids[5], new KeyRange(new KeyBound(At(2, 10), false), new KeyBound(At(2, 10).AddMicroseconds(1), false))),
                    new ListedKey(ids[7], Microsecond(At(1, 40))),
                }.OrderBy(key => key.Id),
                keyList.ListedKeys);

            var read = plan.Statements.SelectMany(statement => tables.Read(statement)).Select(row => (Guid)row["id"]).ToList();
            Assert.Equal(new[] { ids[0], ids[1], ids[2], ids[3], ids[4], ids[5] }.Order(), read.Order());
        }

        [Fact]
        public void AKeyListTablesFeed_ReadsOnlyTheLocatorsItWrites()
        {
            var deviceRanges = GcapLocator.ForDeviceRanges([new GcapDeviceRange(1, At(1, 0), At(1, 10))]);
            var entry = Entry(AuditLogs, 21, 1, Stamp, Stamp, At(1, 0), At(1, 10), deviceRanges);
            Assert.Contains("locator kind WindowAndDeviceRanges", Assert.Throws<InvalidDataException>(() => ReadPlanner.PlanInsertOnlyFeed(AuditLogs, GcapStreamCatalog.GetByTableName("AuditLogs2"), [entry])).Message);
        }

        [Fact]
        public void UuidOrder_IsEachEnginesOrder()
        {
            var firstByteHigher = new Guid("01000000-0000-0000-0000-000000000000");
            var lastByteHigher = new Guid("00000000-0000-0000-0000-000000000001");
            // PostgreSQL compares the bytes as the text writes them; SQL Server its last six bytes first.
            Assert.True(UuidOrder.PostgreSql.Compare(lastByteHigher, firstByteHigher) < 0);
            Assert.True(UuidOrder.SqlServer.Compare(lastByteHigher, firstByteHigher) > 0);
            Assert.Same(UuidOrder.PostgreSql, UuidOrder.For(DataAccessProviderType.PostgreSQL));
            Assert.Same(UuidOrder.SqlServer, UuidOrder.For(DataAccessProviderType.SQLServer));
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL)]
        [InlineData(DataAccessProviderType.SQLServer)]
        public void AKeyListsHalves_ReadOneAfterTheOther_KeepTheEnginesOrder(DataAccessProviderType engine)
        {
            var ids = Guids(40);
            var uuidOrder = UuidOrder.For(engine);
            var tables = new InMemoryAdapterTables(uuidOrder);
            var keys = new List<ListedKey>();
            for (var index = 0; index < ids.Length; index++)
            {
                var key = At(3, 0).AddMinutes(index % 7);
                tables.Add("AuditLogs2", AuditLog(ids[index], key.AddTicks(index % 10), Stamp));
                keys.Add(new ListedKey(ids[index], Microsecond(key)));
            }
            var statement = ReadStatement.ForKeyList(AuditLogs, keys.OrderBy(key => key.Id).ToList(), null);

            var whole = tables.Read(statement).Select(row => (Guid)row["id"]).ToList();
            Assert.Equal(ids.Order(uuidOrder), whole);
            Assert.Equal(whole, SplitAll(statement, uuidOrder).SelectMany(piece => tables.Read(piece)).Select(row => (Guid)row["id"]));

            // The engines' orders differ, so halves cut in the other's order would come back out of order.
            var otherOrder = engine == DataAccessProviderType.PostgreSQL ? UuidOrder.SqlServer : UuidOrder.PostgreSql;
            Assert.NotEqual(whole, SplitAll(statement, otherOrder).SelectMany(piece => tables.Read(piece)).Select(row => (Guid)row["id"]));

            // A part's bounds in the order hold however the list was split.
            var rows = tables.Read(statement);
            var bounded = statement with { After = InMemoryAdapterTables.OrderKeyOf(statement, rows[0]), Through = InMemoryAdapterTables.OrderKeyOf(statement, rows[^2]) };
            Assert.Equal(whole.Skip(1).SkipLast(1), SplitAll(bounded, uuidOrder).SelectMany(piece => tables.Read(piece)).Select(row => (Guid)row["id"]));
        }

        [Fact]
        public void AKeyListOfOneKey_AndAReferenceStatement_AreNotSplit()
        {
            var one = ReadStatement.ForKeyList(AuditLogs, [new ListedKey(Guid.NewGuid(), Microsecond(At(1, 0)))], null);
            Assert.Null(StatementSplitter.Split(one, UuidOrder.SqlServer));
            var reference = ReadStatement.ForReference(Devices, [new StampRange(Stamp, Stamp.AddDays(30))]);
            Assert.Null(StatementSplitter.Split(reference, UuidOrder.SqlServer));
        }

        [Fact]
        public void AnUpsertGroup_IsReadByItsStampRange_WithinItsKeys()
        {
            var ids = Guids(6);
            var tables = new InMemoryAdapterTables();
            void Add(Guid id, DateTime key, DateTime stamp) => tables.Add("ExceptionEvents2", new Dictionary<string, object> { ["id"] = id, ["ActiveFrom"] = key, ["RecordLastChangedUtc"] = stamp });
            Add(ids[0], At(1, 0), Stamp);
            Add(ids[1], At(3, 0), Stamp.AddSeconds(1));
            Add(ids[2], At(0, 30), Stamp.AddSeconds(3));
            Add(ids[3], At(2, 0).AddTicks(7), Stamp.AddSeconds(2));
            // Updated since by a later batch, which publishes it.
            Add(ids[4], At(2, 0), Stamp.AddSeconds(10));
            // Another group's row, outside the keys.
            Add(ids[5], At(5, 0), Stamp.AddSeconds(2));
            var entries = new[]
            {
                Entry(ExceptionEvents, 31, 3, Stamp, Stamp.AddSeconds(1), At(1, 0), At(3, 0)),
                Entry(ExceptionEvents, 32, 2, Stamp.AddSeconds(2), Stamp.AddSeconds(3), At(0, 30), At(2, 0).AddMicroseconds(1)),
                Entry(ExceptionEvents, 33, 0, Stamp.AddSeconds(3), Stamp.AddSeconds(3), null, null),
            };

            var plan = ReadPlanner.PlanUpsert(ExceptionEvents, entries);

            Assert.Equal(5, plan.ExpectedRows);
            var statement = Assert.Single(plan.Statements);
            Assert.Equal(ReadShape.Upsert, statement.Shape);
            Assert.Equal(KeyRange.Closed(At(0, 30), At(3, 0)), statement.Keys);
            Assert.Equal(new StampRange(Stamp, Stamp.AddSeconds(3)), statement.Stamps);
            Assert.Equal(["ActiveFrom", "id"], statement.OrderColumns);
            var whole = tables.Read(statement).Select(row => (Guid)row["id"]).ToList();
            Assert.Equal([ids[2], ids[0], ids[3], ids[1]], whole);
            Assert.Equal(whole, SplitAll(statement, UuidOrder.SqlServer).SelectMany(piece => tables.Read(piece)).Select(row => (Guid)row["id"]));

            Assert.Empty(ReadPlanner.PlanUpsert(ExceptionEvents, [entries[2]]).Statements);
        }

        [Fact]
        public void AReferenceGroup_IsReadByItsStampRangeAndItsBrackets_Merged()
        {
            var tables = new InMemoryAdapterTables();
            void Add(long id, DateTime stamp) => tables.Add("Devices2", new Dictionary<string, object> { ["id"] = id, ["RecordLastChangedUtc"] = stamp });
            Add(5, Stamp.AddSeconds(1));
            Add(3, Stamp.AddSeconds(6));
            // A refresh's soft deletes, stamped by the database's clock, which runs behind the adapter's here.
            Add(4, Stamp.AddSeconds(-95));
            Add(1, Stamp.AddSeconds(-2));
            // Between the ranges, and after them.
            Add(2, Stamp.AddSeconds(-50));
            Add(6, Stamp.AddSeconds(7));
            var entries = new[]
            {
                Entry(Devices, 41, 2, Stamp, Stamp.AddSeconds(1), null, null, bracketMin: Stamp.AddSeconds(-100), bracketMax: Stamp.AddSeconds(-90)),
                Entry(Devices, 42, 1, Stamp.AddSeconds(5), Stamp.AddSeconds(6), null, null, bracketMin: Stamp.AddSeconds(-3), bracketMax: Stamp.AddSeconds(2)),
                Entry(Devices, 43, 1, Stamp.AddSeconds(6), Stamp.AddSeconds(6), null, null),
            };

            var plan = ReadPlanner.PlanReference(Devices, entries);

            Assert.Equal(4, plan.ExpectedRows);
            var statement = Assert.Single(plan.Statements);
            Assert.Equal(ReadShape.Reference, statement.Shape);
            Assert.Equal(["id"], statement.OrderColumns);
            Assert.Null(statement.Stamps);
            Assert.Equal([new StampRange(Stamp.AddSeconds(-100), Stamp.AddSeconds(-90)), new StampRange(Stamp.AddSeconds(-3), Stamp.AddSeconds(6))], statement.StampRanges);
            Assert.Equal([1L, 3L, 4L, 5L], tables.Read(statement).Select(row => (long)row["id"]));

            var halfBracket = Entry(Devices, 44, 1, Stamp, Stamp, null, null, bracketMin: Stamp);
            Assert.Contains("half a bracket", Assert.Throws<InvalidDataException>(() => ReadPlanner.PlanReference(Devices, [halfBracket])).Message);
        }

        [Fact]
        public void ALocationGroup_IsReadInHourSlicesOfItsWindows_ByItsExactStamps_AndCountedBySlice()
        {
            var first = Stamp.AddSeconds(10);
            var second = Stamp.AddSeconds(20);
            var third = Stamp.AddSeconds(30);
            var intents = new[]
            {
                Intent(51, 2, first, At(1, 0), At(2, 30)),
                Intent(52, 2, second, At(2, 0), At(2, 45)),
                Intent(53, 1, third, At(5, 0), At(5, 10)),
            };
            var tables = new InMemoryAdapterTables();
            foreach (var row in new[]
            {
                Location(1, At(1, 30), first),
                Location(2, At(2, 15), first),
                Location(3, At(2, 0), second),
                Location(4, At(2, 45), second),
                Location(5, At(5, 10), third),
                // Not yet processed; stamped by another intent; and a stamp just off the intent's.
                Location(6, At(1, 45), first, processed: false),
                Location(7, At(1, 50), Stamp.AddSeconds(40)),
                Location(8, At(1, 55), first.AddTicks(10)),
            })
            {
                tables.Add("StatusDataLocations2", row);
            }

            var plan = ReadPlanner.PlanLocation(Locations, intents);

            Assert.Equal(5, plan.ExpectedRows);
            Assert.Equal(
                [
                    new KeyRange(new KeyBound(At(1, 0), true), new KeyBound(At(2, 0), false)),
                    KeyRange.Closed(At(2, 0), At(2, 45)),
                    KeyRange.Closed(At(5, 0), At(5, 10)),
                ],
                plan.Statements.Select(statement => statement.Keys));
            Assert.All(plan.Statements, statement =>
            {
                Assert.Equal(ReadShape.Location, statement.Shape);
                Assert.Equal([first, second, third], statement.StampValues);
                Assert.Equal(["DateTime", "id"], statement.OrderColumns);
            });
            Assert.Equal([1L, 3L, 2L, 4L, 5L], plan.Statements.SelectMany(statement => tables.Read(statement)).Select(row => (long)row["id"]));
            Assert.Equal(
                plan.Statements.SelectMany(statement => tables.Read(statement)).Select(row => (long)row["id"]),
                plan.Statements.SelectMany(statement => SplitAll(statement, UuidOrder.PostgreSql)).SelectMany(piece => tables.Read(piece)).Select(row => (long)row["id"]));

            var counts = ReadPlanner.PlanLocationCounts(Locations, intents);
            Assert.Equal(plan.Statements.Select(statement => statement.Keys), counts.Select(count => count.Keys));
            var totals = counts.SelectMany(count => tables.Count(count)).GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Sum(pair => pair.Value));
            Assert.Equal(new Dictionary<DateTime, long> { [first] = 2, [second] = 2, [third] = 1 }, totals);
        }

        [Fact]
        public void AnEntryThatIsntALocationIntentWithOneStamp_IsRefused()
        {
            var batch = Entry(Locations, 61, 1, Stamp, Stamp, At(1, 0), At(1, 10));
            Assert.Contains("isn't a location intent", Assert.Throws<InvalidDataException>(() => ReadPlanner.PlanLocation(Locations, [batch])).Message);
            var twoStamps = Intent(62, 1, Stamp, At(1, 0), At(1, 10)) with { StampMax = Stamp.AddSeconds(1) };
            Assert.Contains("not one", Assert.Throws<InvalidDataException>(() => ReadPlanner.PlanLocationCounts(Locations, [twoStamps])).Message);
        }

        [Fact]
        public void APageOfMoreThan2100Intents_IsCountedAndReadWithOneListOfStamps()
        {
            var tables = new InMemoryAdapterTables();
            var intents = new List<ManifestEntry>();
            // A backlog: each intent's window overlaps the next's.
            for (var index = 0; index < 2_500; index++)
            {
                var from = At(7, 0).AddSeconds(index);
                var stamp = Stamp.AddMilliseconds(index);
                intents.Add(Intent(1_000 + index, 1, stamp, from, from.AddMinutes(1)));
                tables.Add("StatusDataLocations2", Location(index, from.AddSeconds(30), stamp));
            }

            var count = Assert.Single(ReadPlanner.PlanLocationCounts(Locations, intents));
            Assert.Equal(2_500, count.StampValues.Count);
            Assert.All(tables.Count(count).Values, rows => Assert.Equal(1, rows));
            Assert.Equal(2_500, tables.Count(count).Count);

            var statement = Assert.Single(ReadPlanner.PlanLocation(Locations, intents).Statements);
            Assert.Equal(2_500, statement.StampValues.Count);
            Assert.Equal(2_500, tables.Read(statement).Count);
        }
    }
}
