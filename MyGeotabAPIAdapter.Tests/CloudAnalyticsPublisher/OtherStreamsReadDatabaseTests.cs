using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;
using static MyGeotabAPIAdapter.Tests.OtherTablesDatabaseSupport;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The other streams' reads against each engine: AuditLogs2's key list beside a window, BinaryData2's windows with
    /// uuid ids, a partitioned upsert with uuid ids and one with bigints, a reference table's stamp ranges and brackets,
    /// and a location table's reads and counts, with a page of more than 2,100 stamps. Every statement, with every resume
    /// point, every split in the engine's order and a slice bounded in the read order, returns the fake's rows in the
    /// fake's order; every count, the fake's counts. Rows a tick or a microsecond either side of the bounds catch any
    /// bound that isn't exact. On SQL Server, a location slice and its count seek the slice, and a location export page
    /// is read in the index's order, from the plans the server ran. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class OtherStreamsReadDatabaseTests
    {
        static CancellationToken Token => TestContext.Current.CancellationToken;

        static readonly DateTime First = Stamp.AddSeconds(10);
        static readonly DateTime Second = Stamp.AddSeconds(20);
        static readonly DateTime Third = Stamp.AddSeconds(30);

        static ManifestEntry Entry(string table, long id, int count, DateTime stampMin, DateTime stampMax, DateTime? keyMin, DateTime? keyMax, GcapLocator locator = null, DateTime? bracketMin = null, DateTime? bracketMax = null, short kind = GcapManifestEntry.BatchEntryKind)
        {
            locator ??= GcapLocator.None;
            return new ManifestEntry(id, table, GcapStreamCatalog.GetByTableName(table).ServiceId, kind, null, count, stampMin, stampMax, bracketMin, bracketMax, keyMin, keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), stampMax);
        }

        static ManifestEntry Intent(long id, int count, DateTime stamp, DateTime keyMin, DateTime keyMax) =>
            Entry("StatusDataLocations2", id, count, stamp, stamp, keyMin, keyMax, kind: GcapManifestEntry.LocationIntentEntryKind);

        static Guid[] Guids(int count, int seed)
        {
            var random = new Random(seed);
            return Enumerable.Range(0, count).Select(_ =>
            {
                var bytes = new byte[16];
                random.NextBytes(bytes);
                return new Guid(bytes);
            }).ToArray();
        }

        static string GeotabId(string table, int number) => $"{GeotabIdPrefix}-{table}-{number}";

        // AuditLogs2: rows a key list names, one a window covers, one at the window's end, one a microsecond from a
        // listed key under another id, and one a later batch re-stamped. Returns the plan and the ids it must read.
        static async Task<(IReadOnlyList<ReadStatement> Statements, Guid[] MustRead)> SeedAuditLogsAsync(DbConnection admin, string provider)
        {
            var ids = Guids(8, 11);
            (Guid Id, DateTime Key, DateTime Stamp)[] rows =
            [
                (ids[0], At(1, 0).AddTicks(7), Stamp),
                (ids[1], At(1, 30), Stamp),
                (ids[2], At(2, 5), Stamp.AddSeconds(1)),
                (ids[3], At(2, 10).AddTicks(3), Stamp),
                (ids[4], At(2, 10), Stamp.AddSeconds(1)),
                (ids[5], At(1, 0).AddMicroseconds(1), Stamp),
                (ids[6], At(1, 45), Stamp.AddMinutes(10)),
                (ids[7], At(2, 0).AddTicks(-1), Stamp.AddSeconds(1)),
            ];
            for (var index = 0; index < rows.Length; index++)
            {
                await InsertAsync(admin, provider, "AuditLogs2", new Dictionary<string, object> { ["id"] = rows[index].Id, ["GeotabId"] = GeotabId("a", index), ["DateTime"] = rows[index].Key, ["RecordCreationTimeUtc"] = rows[index].Stamp });
            }
            // The adapter lists each row's key floored to a microsecond, from the value it wrote.
            var listed = new[] { 0, 1, 2, 3, 6 }.Select(index => new GcapKey(rows[index].Id, GcapTimeWidening.FloorToMicrosecond(rows[index].Key))).ToList();
            var entries = new[]
            {
                Entry("AuditLogs2", 101, 5, Stamp, Stamp.AddSeconds(1), At(1, 0), At(2, 10).AddMicroseconds(1), GcapLocator.ForKeys(listed)),
                Entry("AuditLogs2", 102, 2, Stamp.AddSeconds(1), Stamp.AddSeconds(1), At(2, 0), At(2, 10), GcapLocator.Window),
            };
            var plan = ReadPlanner.PlanInsertOnlyFeed(TableDeclarations.AuditLogs2, GcapStreamCatalog.GetByTableName("AuditLogs2"), entries);
            return (plan.Statements, [ids[0], ids[1], ids[2], ids[3], ids[4]]);
        }

        // BinaryData2: a window read in two hour slices and merged windows, with rows at the slices' edges and two rows at
        // one key, ordered by their uuids.
        static async Task<IReadOnlyList<ReadStatement>> SeedBinaryDataAsync(DbConnection admin, string provider)
        {
            var ids = Guids(11, 12);
            (DateTime Key, DateTime Stamp)[] rows =
            [
                (At(3, 0), Stamp),
                (At(4, 0).AddTicks(-1), Stamp),
                (At(4, 0), Stamp),
                (At(4, 30), Stamp),
                (At(4, 30).AddTicks(1), Stamp),
                (At(5, 5), Stamp.AddSeconds(1)),
                (At(6, 5), Stamp.AddSeconds(1)),
                (At(5, 30), Stamp.AddSeconds(1)),
                (At(3, 30), Stamp.AddMinutes(5)),
                (At(3, 15), Stamp),
                (At(3, 15), Stamp),
            ];
            for (var index = 0; index < rows.Length; index++)
            {
                await InsertAsync(admin, provider, "BinaryData2", new Dictionary<string, object>
                {
                    ["id"] = ids[index],
                    ["GeotabId"] = GeotabId("b", index),
                    ["ControllerId"] = "gcap",
                    ["Data"] = new byte[] { 1, 2, (byte)index },
                    ["DateTime"] = rows[index].Key,
                    ["DeviceId"] = Device(1 + index % DeviceCount),
                    ["RecordCreationTimeUtc"] = rows[index].Stamp,
                });
            }
            var entries = new[]
            {
                Entry("BinaryData2", 201, 6, Stamp, Stamp, At(3, 0), At(4, 30), GcapLocator.Window),
                Entry("BinaryData2", 202, 2, Stamp.AddSeconds(1), Stamp.AddSeconds(1), At(5, 0), At(6, 5), GcapLocator.ForWindows([new GcapKeyWindow(At(5, 0), At(5, 10)), new GcapKeyWindow(At(6, 0), At(6, 5))])),
            };
            return ReadPlanner.PlanInsertOnlyFeed(TableDeclarations.BinaryData2, GcapStreamCatalog.GetByTableName("BinaryData2"), entries).Statements;
        }

        // ShipmentLogs2, uuid ids, and Trips2, bigint ids: rows inside and a tick outside the keys and the stamps.
        static async Task<IReadOnlyList<ReadStatement>> SeedUpsertsAsync(DbConnection admin, string provider)
        {
            var ids = Guids(8, 13);
            (DateTime Key, DateTime Stamp)[] shipments =
            [
                (At(7, 0), Stamp),
                (At(9, 0), Stamp.AddSeconds(1)),
                (At(6, 30), Stamp.AddSeconds(3)),
                (At(8, 0).AddTicks(3), Stamp.AddSeconds(2)),
                (At(8, 0), Stamp.AddSeconds(3).AddTicks(1)),
                (At(9, 0).AddTicks(1), Stamp),
                (At(7, 15), Stamp.AddSeconds(1)),
                (At(7, 15), Stamp.AddSeconds(1)),
            ];
            for (var index = 0; index < shipments.Length; index++)
            {
                await InsertAsync(admin, provider, "ShipmentLogs2", new Dictionary<string, object> { ["id"] = ids[index], ["GeotabId"] = GeotabId("s", index), ["DateTime"] = shipments[index].Key, ["RecordLastChangedUtc"] = shipments[index].Stamp });
            }
            (DateTime Start, DateTime Stamp)[] trips =
            [
                (At(10, 0), Stamp),
                (At(11, 0), Stamp),
                (At(10, 30), Stamp.AddTicks(1)),
                (At(10, 30), Stamp.AddTicks(-1)),
                (At(11, 0).AddTicks(1), Stamp),
                (At(10, 45), Stamp),
            ];
            for (var index = 0; index < trips.Length; index++)
            {
                await InsertAsync(admin, provider, "Trips2", new Dictionary<string, object>
                {
                    ["id"] = FirstTripId + index,
                    ["GeotabId"] = GeotabId("t", index),
                    ["DeviceId"] = Device(1 + index % DeviceCount),
                    ["Distance"] = 1.5f,
                    ["DrivingDurationTicks"] = 600_000_000L,
                    ["NextTripStart"] = trips[index].Start.AddHours(1),
                    ["Start"] = trips[index].Start,
                    ["Stop"] = trips[index].Start.AddMinutes(10),
                    ["StopDurationTicks"] = 600_000_000L,
                    ["EntityStatus"] = 1,
                    ["RecordLastChangedUtc"] = trips[index].Stamp,
                });
            }
            var shipmentPlan = ReadPlanner.PlanUpsert(TableDeclarations.ShipmentLogs2,
            [
                Entry("ShipmentLogs2", 301, 3, Stamp, Stamp.AddSeconds(1), At(7, 0), At(9, 0)),
                Entry("ShipmentLogs2", 302, 2, Stamp.AddSeconds(2), Stamp.AddSeconds(3), At(6, 30), At(8, 0).AddMicroseconds(1)),
            ]);
            var tripPlan = ReadPlanner.PlanUpsert(TableDeclarations.Trips2, [Entry("Trips2", 401, 3, Stamp, Stamp, At(10, 0), At(11, 0))]);
            return [.. shipmentPlan.Statements, .. tripPlan.Statements];
        }

        // Devices2: devices in each range, at its ends and a tick past one, and one between the ranges.
        static async Task<IReadOnlyList<ReadStatement>> SeedReferenceAsync(DbConnection admin, string provider)
        {
            DateTime[] stamps = [Stamp.AddSeconds(-95), Stamp.AddSeconds(-2), Stamp.AddSeconds(6), Stamp.AddSeconds(6).AddTicks(1), Stamp.AddSeconds(-50), Stamp.AddSeconds(-100)];
            for (var index = 0; index < stamps.Length; index++)
            {
                await InsertAsync(admin, provider, "Devices2", new Dictionary<string, object>
                {
                    ["id"] = FirstReferenceDeviceId + index,
                    ["GeotabId"] = GeotabId("d", index),
                    ["DeviceType"] = "GO9",
                    ["Name"] = $"gcap other read test {index}",
                    ["EntityStatus"] = 1,
                    ["RecordLastChangedUtc"] = stamps[index],
                });
            }
            var plan = ReadPlanner.PlanReference(TableDeclarations.Devices2,
            [
                Entry("Devices2", 501, 2, Stamp, Stamp.AddSeconds(1), null, null, bracketMin: Stamp.AddSeconds(-100), bracketMax: Stamp.AddSeconds(-90)),
                Entry("Devices2", 502, 1, Stamp.AddSeconds(5), Stamp.AddSeconds(6), null, null, bracketMin: Stamp.AddSeconds(-3), bracketMax: Stamp.AddSeconds(2)),
            ]);
            return plan.Statements;
        }

        // StatusDataLocations2: three intents' rows, at the slices' edges, unprocessed, of another stamp, a tick off a
        // stamp, and two at one key.
        static async Task<IReadOnlyList<ManifestEntry>> SeedLocationsAsync(DbConnection admin, string provider)
        {
            (DateTime Key, DateTime Stamp, bool Processed)[] rows =
            [
                (At(12, 30), First, true),
                (At(13, 15), First, true),
                (At(13, 0), Second, true),
                (At(13, 0).AddTicks(-1), First, true),
                (At(13, 45), Second, true),
                (At(15, 10), Third, true),
                (At(12, 45), First, false),
                (At(12, 50), Stamp.AddSeconds(40), true),
                (At(12, 55), First.AddTicks(1), true),
                (At(12, 20), First, true),
                (At(12, 20), First, true),
            ];
            for (var index = 0; index < rows.Length; index++)
            {
                await InsertLocationAsync(admin, provider, FirstLocationId + index, rows[index].Key, rows[index].Stamp, rows[index].Processed);
            }
            return
            [
                Intent(601, 6, First, At(12, 0), At(13, 30)),
                Intent(602, 2, Second, At(13, 0), At(13, 45)),
                Intent(603, 1, Third, At(15, 0), At(15, 10)),
            ];
        }

        static IEnumerable<ReadStatement> SplitAll(ReadStatement statement, IComparer<Guid> uuidOrder) => StatementSplitter.Split(statement, uuidOrder) is (ReadStatement first, ReadStatement second)
            ? SplitAll(first, uuidOrder).Concat(SplitAll(second, uuidOrder))
            : [statement];

        static string Describe(ReadStatement statement) =>
            $"{statement.Table.TableName} {statement.Shape} keys {statement.Keys} listed {statement.ListedKeys?.Count} ranges [{string.Join("; ", statement.StampRanges ?? [])}] stamps {statement.StampValues?.Count} after {statement.After} through {statement.Through}";

        static async Task AssertReadsTheFakesRowsAsync(AdapterRowReader reader, InMemoryAdapterTables tables, ReadStatement statement)
        {
            var expected = tables.Read(statement);
            var ids = new List<object>();
            var keys = new List<OrderKey>();
            var summary = await reader.ReadAsync(statement, (row, orderKey) =>
            {
                ids.Add(row.GetValue(row.GetOrdinal("id")));
                keys.Add(orderKey);
            }, Token);
            var expectedIds = expected.Select(row => row["id"]).ToList();
            Assert.True(expectedIds.SequenceEqual(ids), $"{Describe(statement)}: expected [{string.Join(", ", expectedIds)}], read [{string.Join(", ", ids)}].");
            Assert.Equal(expected.Select(row => InMemoryAdapterTables.OrderKeyOf(statement, row)), keys);
            Assert.Equal(new RowReadSummary(ids.Count, 1, 0, 0), summary);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryOtherStreamsStatement_ResumedSplitOrSliced_ReturnsTheFakesRowsInItsOrder(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                await PrepareAsync(admin, provider);
                var (auditLogs, mustRead) = await SeedAuditLogsAsync(admin, provider);
                var statements = new List<ReadStatement>(auditLogs);
                statements.AddRange(await SeedBinaryDataAsync(admin, provider));
                statements.AddRange(await SeedUpsertsAsync(admin, provider));
                statements.AddRange(await SeedReferenceAsync(admin, provider));
                var intents = await SeedLocationsAsync(admin, provider);
                statements.AddRange(ReadPlanner.PlanLocation(TableDeclarations.StatusDataLocations2, intents).Statements);
                var tables = await ReadBackAsync(admin, provider);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);

                // Every row a key list or a window names is read, once, from the key the adapter listed.
                var auditLogIds = auditLogs.SelectMany(statement => tables.Read(statement)).Select(row => (Guid)row["id"]).ToList();
                Assert.Equal(mustRead.Order(), auditLogIds.Order());

                var compared = 0;
                foreach (var statement in statements)
                {
                    var whole = tables.Read(statement);
                    var variants = new List<ReadStatement> { statement };
                    variants.AddRange(whole.Select(row => StatementSplitter.ResumeAfter(statement, InMemoryAdapterTables.OrderKeyOf(statement, row))));
                    variants.AddRange(SplitAll(statement, tables.UuidOrder));
                    if (whole.Count >= 3)
                    {
                        variants.Add(statement with { After = InMemoryAdapterTables.OrderKeyOf(statement, whole[0]), Through = InMemoryAdapterTables.OrderKeyOf(statement, whole[^2]) });
                    }
                    foreach (var variant in variants)
                    {
                        await AssertReadsTheFakesRowsAsync(reader, tables, variant);
                        compared++;
                    }
                }
                Assert.True(compared > 200, $"{compared} statements compared.");
                Assert.Contains(statements, statement => statement.Shape == ReadShape.KeyList);
                Assert.Contains(statements, statement => statement.Shape == ReadShape.Upsert);
                Assert.Contains(statements, statement => statement.Shape == ReadShape.Reference);
                Assert.Contains(statements, statement => statement.Shape == ReadShape.Location);
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
            Assert.Equal(0, await CountTestRowsAsync(admin, provider));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ALocationTablesCounts_AreTheFakes_AndAPageOfMoreThan2100StampsIsCountedAndRead(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                await PrepareAsync(admin, provider);
                var intents = new List<ManifestEntry>(await SeedLocationsAsync(admin, provider));
                // A backlog of 2,500 one-row intents, each window overlapping the next.
                var backlog = new List<ManifestEntry>();
                for (var index = 0; index < 2_500; index++)
                {
                    var from = At(16, 0).AddSeconds(index);
                    var stamp = Stamp.AddMinutes(5).AddMilliseconds(index);
                    backlog.Add(Intent(10_000 + index, 1, stamp, from, from.AddMinutes(1)));
                    await InsertLocationAsync(admin, provider, FirstLocationId + 10_000 + index, from.AddSeconds(30), stamp, true);
                }
                var tables = await ReadBackAsync(admin, provider);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);

                foreach (var page in new[] { intents, backlog })
                {
                    var counts = ReadPlanner.PlanLocationCounts(TableDeclarations.StatusDataLocations2, page);
                    foreach (var count in counts)
                    {
                        Assert.Equal(tables.Count(count), await reader.CountAsync(count, Token));
                    }
                }
                var backlogCount = Assert.Single(ReadPlanner.PlanLocationCounts(TableDeclarations.StatusDataLocations2, backlog));
                Assert.Equal(2_500, backlogCount.StampValues.Count);
                Assert.Equal(2_500, (await reader.CountAsync(backlogCount, Token)).Count);

                var read = Assert.Single(ReadPlanner.PlanLocation(TableDeclarations.StatusDataLocations2, backlog).Statements);
                await AssertReadsTheFakesRowsAsync(reader, tables, read);
                Assert.Equal(2_500, tables.Read(read).Count);
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
            Assert.Equal(0, await CountTestRowsAsync(admin, provider));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ACountRacingAnUpdate_NeverSettlesAPartOfIt(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                await PrepareAsync(admin, provider);
                const int rows = 500;
                const long first = FirstLocationId + 20_000;
                var located = Stamp.AddMinutes(10);
                for (var index = 0; index < rows; index++)
                {
                    await InsertLocationAsync(admin, provider, first + index, At(18, 0).AddSeconds(index), Stamp, false);
                }
                var intent = Intent(20_000, rows, located, At(18, 0), At(18, 0).AddSeconds(rows - 1));
                var count = Assert.Single(ReadPlanner.PlanLocationCounts(TableDeclarations.StatusDataLocations2, [intent]));
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var rule = new LocationSettledRule("StatusDataLocations2", TimeProvider.System);

                // The location service's update, not yet committed when the count starts.
                await using (var updater = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider))
                await using (var update = await updater.BeginTransactionAsync(Token))
                {
                    var text = $"UPDATE {TableName(provider, "StatusDataLocations2")} SET {Quote(provider, "LongLatProcessed")} = @Processed, {Quote(provider, "RecordLastChangedUtc")} = @Located WHERE {Quote(provider, "id")} >= @First AND {Quote(provider, "id")} < @End";
                    var parameters = new DynamicParameters(new { Processed = true, First = first, End = first + rows }).AddDateTime("Located", located);
                    await updater.ExecuteAsync(new CommandDefinition(text, parameters, update, cancellationToken: Token));

                    // PostgreSQL's count reads its snapshot at once; SQL Server's waits for the update's locks.
                    var during = reader.CountAsync(count, Token);
                    await Task.WhenAny(during, Task.Delay(TimeSpan.FromSeconds(2), Token));
                    await update.CommitAsync(Token);
                    var seen = (await during).GetValueOrDefault(located);
                    Assert.InRange(seen, 0, rows);
                    if (provider == "PostgreSQL")
                    {
                        Assert.Equal(0, seen);
                    }
                    var settled = rule.Settle([intent], new Dictionary<DateTime, long> { [located] = seen });
                    Assert.True(seen == rows ? settled.Count == 1 : settled.Count == 0, $"{seen} of {rows} row(s) seen during the update; {settled.Count} intent(s) settled.");
                }

                var after = (await reader.CountAsync(count, Token)).GetValueOrDefault(located);
                Assert.Equal(rows, after);
                Assert.Equal([IntentOutcome.Fulfilled], rule.Settle([intent], new Dictionary<DateTime, long> { [located] = after }).Select(intentSettled => intentSettled.Outcome));
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
            Assert.Equal(0, await CountTestRowsAsync(admin, provider));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ACountTooNarrowToSplit_FailsWithItsTimeout_ADatabaseError(string provider)
        {
            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var held = await holder.BeginTransactionAsync(Token);
            var text = provider == "PostgreSQL"
                ? "LOCK TABLE public.\"StatusDataLocations2\" IN ACCESS EXCLUSIVE MODE;"
                : "SELECT COUNT_BIG(*) FROM [dbo].[StatusDataLocations2] WITH (TABLOCKX, HOLDLOCK);";
            await holder.ExecuteAsync(new CommandDefinition(text, transaction: held, cancellationToken: Token));
            var (reader, _) = await CreateReaderAsync(provider, new AdapterReadLimits(1));
            var count = new LocationCountStatement(TableDeclarations.StatusDataLocations2, KeyRange.Closed(At(12, 0), At(12, 1)), [First]);
            var exception = await Assert.ThrowsAnyAsync<DbException>(() => reader.CountAsync(count, Token));
            Assert.True(AdapterRowReader.IsStatementTimeout(exception, GcapDatabaseTestSupport.ProviderType(provider)), exception.ToString());
            Assert.Equal(PublisherErrorKind.Database, PublisherErrorClassifier.Classify(exception, CancellationToken.None));
        }

        // Processed StatusDataLocations2 rows from firstId on, count of them, stepSeconds apart from start, all of one
        // stamp, each after its StatusData2 row, in two set-based statements: the plan tests need tens of thousands.
        static async Task InsertProcessedLocationsOnSqlServerAsync(DbConnection admin, long firstId, int count, DateTime start, int stepSeconds, DateTime stamp)
        {
            const string Numbers = "WITH n AS (SELECT TOP (@Count) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1) AS i FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) ";
            DynamicParameters Parameters() => new DynamicParameters(new { Count = count, First = firstId, Step = stepSeconds, Device = Device(1), Diagnostic = DiagnosticId, Prefix = $"{GeotabIdPrefix}-status-" }).AddDateTime("Start", start).AddDateTime("Stamp", stamp);
            await admin.ExecuteAsync(new CommandDefinition(Numbers +
                "INSERT INTO [dbo].[StatusData2] ([id], [GeotabId], [DateTime], [DeviceId], [DiagnosticId], [RecordCreationTimeUtc]) " +
                "SELECT @First + n.i, CONCAT(@Prefix, @First + n.i), DATEADD(second, n.i * @Step, @Start), @Device, @Diagnostic, @Stamp FROM n;", Parameters(), cancellationToken: Token));
            await admin.ExecuteAsync(new CommandDefinition(Numbers +
                "INSERT INTO [dbo].[StatusDataLocations2] ([id], [DeviceId], [DateTime], [LongLatProcessed], [RecordLastChangedUtc]) " +
                "SELECT @First + n.i, @Device, DATEADD(second, n.i * @Step, @Start), 1, @Stamp FROM n;", Parameters(), cancellationToken: Token));
        }

        // The plan reads StatusDataLocations2 through a seek on its (LongLatProcessed, DateTime, id) index and lookups
        // only, and examines no more rows than its keys hold.
        static async Task AssertSeeksTheProcessedIndexAsync(DbConnection admin, string plan, long returned, long inKeys)
        {
            const string ProcessedIndex = "LongLatProcessed_DateTime";
            var table = TableDeclarations.StatusDataLocations2.TableName;
            var accesses = PlanCapture.AccessesOf(plan, table);
            Assert.Contains(accesses, access => access.PhysicalOp == "Index Seek" && access.Index.Contains(ProcessedIndex, StringComparison.Ordinal));
            Assert.All(accesses, access => Assert.True(access.Lookup || (access.PhysicalOp == "Index Seek" && access.Index.Contains(ProcessedIndex, StringComparison.Ordinal)), $"{access.PhysicalOp} on {access.Index}"));
            var summary = PlanCapture.FromSqlServerPlan(plan, table, await PlanCapture.PartitionCountAsync(admin, "SQLServer", table), returned);
            Assert.InRange(summary.Examined, 1, inKeys);
        }

        [Fact]
        public async Task OnSqlServer_ALocationSliceAndItsCount_SeekTheSliceThroughTheProcessedIndex()
        {
            // The (LongLatProcessed, DateTime, id) index doesn't hold the stamp, so without a hint the optimizer may judge a
            // scan cheaper than the lookups, and every slice and count then scans its partition: at full size, 19.9 million
            // rows read for a slice of 55,000.
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            try
            {
                await PrepareAsync(admin, "SQLServer");
                // A week of rows of another stamp, then an hour denser with it, and the intent's rows in that hour.
                await InsertProcessedLocationsOnSqlServerAsync(admin, FirstLocationId, 30_000, Day, 20, Second);
                await InsertProcessedLocationsOnSqlServerAsync(admin, FirstLocationId + 100_000, 900, At(12, 0), 4, Second);
                await InsertProcessedLocationsOnSqlServerAsync(admin, FirstLocationId + 200_000, 100, At(12, 0), 36, First);
                var intent = Intent(601, 100, First, At(12, 0), At(12, 0).AddSeconds(36 * 99));
                var table = TableDeclarations.StatusDataLocations2;
                var statement = Assert.Single(ReadPlanner.PlanLocation(table, [intent]).Statements);
                var inKeys = await admin.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT_BIG(*) FROM [dbo].[StatusDataLocations2] WHERE [LongLatProcessed] = 1 AND [DateTime] >= @From AND [DateTime] <= @To;",
                    new DynamicParameters().AddDateTime("From", statement.Keys.From?.Value).AddDateTime("To", statement.Keys.To?.Value), cancellationToken: Token));
                Assert.InRange(inKeys, 1_000, 1_200);

                var (plan, returned) = await PlanCapture.RunOnSqlServerWithPlanAsync(admin, AdapterReadSql.Build(statement, ConnectionInfo.DataAccessProviderType.SQLServer), Token);
                TestContext.Current.TestOutputHelper?.WriteLine(plan);
                Assert.Equal(100, returned);
                await AssertSeeksTheProcessedIndexAsync(admin, plan, returned, inKeys);

                var count = Assert.Single(ReadPlanner.PlanLocationCounts(table, [intent]));
                Assert.Equal(statement.Keys, count.Keys);
                var (countPlan, counted) = await PlanCapture.RunOnSqlServerWithPlanAsync(admin, AdapterReadSql.BuildCount(count, ConnectionInfo.DataAccessProviderType.SQLServer), Token);
                TestContext.Current.TestOutputHelper?.WriteLine(countPlan);
                Assert.Equal(1, counted);
                await AssertSeeksTheProcessedIndexAsync(admin, countPlan, counted, inKeys);
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, "SQLServer");
            }
            Assert.Equal(0, await CountTestRowsAsync(admin, "SQLServer"));
        }

        [Fact]
        public async Task OnSqlServer_ALocationExportPage_ReadsItsPageInTheIndexOrder()
        {
            // An export period is one partition, but a plan cached for every period can't know it: its seek spans the
            // partitions its parameters could reach, the index's order across them isn't known, and every row from the
            // page's start to the period's end is sorted before the page is taken: at full size, 9.9 million rows and a
            // 638 MB memory grant for a page in a half-filled month.
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            try
            {
                await PrepareAsync(admin, "SQLServer");
                await InsertProcessedLocationsOnSqlServerAsync(admin, FirstLocationId, 30_000, Day, 20, First);
                var table = TableDeclarations.StatusDataLocations2;
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync("SQLServer");
                var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
                gate.Open();
                var period = ExportPeriods.Current(await new SourceStateReader(context, gate).ReadPartitionBoundariesAsync(table.TableName, Token), Day, null);
                // The page after the 10,000th row, as an export resumed there reads it.
                var page = ReadStatement.ForPage(table, table.SqlServerPagingKey, period.Keys, new OrderKey([Day.AddSeconds(20 * 9_999), FirstLocationId + 9_999]), 1_000);

                var (plan, returned) = await PlanCapture.RunOnSqlServerWithPlanAsync(admin, AdapterReadSql.Build(page, ConnectionInfo.DataAccessProviderType.SQLServer), Token);
                TestContext.Current.TestOutputHelper?.WriteLine(plan);
                Assert.Equal(1_000, returned);
                // In the index's order, so the plan reads the page and stops: a sort reads every row after the page's start.
                Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
                var summary = PlanCapture.FromSqlServerPlan(plan, table.TableName, await PlanCapture.PartitionCountAsync(admin, "SQLServer", table.TableName), returned);
                Assert.InRange(summary.Examined, returned, 2 * returned);
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, "SQLServer");
            }
            Assert.Equal(0, await CountTestRowsAsync(admin, "SQLServer"));
        }
    }
}
