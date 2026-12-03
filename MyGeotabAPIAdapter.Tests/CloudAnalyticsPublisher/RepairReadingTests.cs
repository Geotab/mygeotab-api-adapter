using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A purge summary's repair, or a writer gap's once its tag is fixed, read in pages into chunks, on the tables in
    /// memory: classes A and L read its key window in hour slices, the last through its highest key, a location table its
    /// processed rows only; class U its key window whole; class R its whole table; each within its stamps, both ends
    /// included. Its chunks are named as a repair's, carry its tag, are numbered on across cycles, and are built again
    /// from their bounds within the same stamps. A writer gap's repair without its tag, and one without stamps or keys,
    /// are refused. And each one's gap event, from the details it carries.
    /// </summary>
    public sealed class RepairReadingTests
    {
        const long Tag = 52;
        const long DeviceId = 7_700_000_007;
        static readonly DateTime Stamp = ReadPlanScenario.Stamp;
        static readonly StampRange Stamps = new(Stamp, Stamp.AddMinutes(10));

        // The window from 04:00 to 06:30 on March 1st: slices from 04:00, 05:00 and 06:00, the last through 06:30.
        static readonly DateTime KeyMin = Utc(2025, 3, 1, 4);
        static readonly DateTime KeyMax = Utc(2025, 3, 1, 6, 30);

        // The rows of LogRecordTables the repair reads, in its order.
        static readonly long[] InWindowAndStamps = [11, 12, 15, 16, 17, 21, 18];

        readonly RecordingWriterFactory writers = new(100);

        static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

        static CancellationToken Token => TestContext.Current.CancellationToken;

        // Three rows to a chunk: a row's estimate is 100 bytes.
        static StreamFileSettings Settings(DataAccessProviderType engine = DataAccessProviderType.PostgreSQL) =>
            new("5.3.0.0-test", "5.3.0.0", engine, "demo_fleet", 20261022091500, "3f9a1c0e7b2d", Path.Combine(Path.GetTempPath(), "gcap-repair-reading-tests"), 250);

        // A purge summary's repair of the table over the keys, within the stamps; or a writer gap's, its tag fixed.
        static ExportRunRow Repair(string table, DateTime? keyMin, DateTime? keyMax, string reason = RunReasons.PurgeSummary) =>
            new(table, 9, RunKind.Repair, reason, null, 20261022091500, Tag, null, keyMin, keyMax, Stamps.From, Stamps.To, null, null, 1, 0, RunState.Registered, Utc(2026, 10, 22), null);

        static ExportRunRow Resumed(ExportRunRow run, RunEffect effect) =>
            run with { State = effect.State, ResumeAfter = effect.ResumeAfter, NextChunkNumber = effect.NextChunkNumber, NextPeriodStart = effect.NextPeriodStart, RecordsWritten = effect.RecordsWritten };

        // LogRecords2's rows in and around the window and the stamps: at both ends of each, and a tick outside.
        static InMemoryAdapterTables LogRecordTables()
        {
            var tables = new InMemoryAdapterTables();
            foreach (var (id, key, stamp) in new (long, DateTime, DateTime)[]
            {
                (11, KeyMin, Stamps.From),
                (12, Utc(2025, 3, 1, 4, 10), Stamps.To),
                (13, Utc(2025, 3, 1, 4, 20), Stamps.To.AddTicks(1)),
                (14, Utc(2025, 3, 1, 4, 30), Stamps.From.AddTicks(-1)),
                (15, Utc(2025, 3, 1, 4, 40), Stamp.AddMinutes(1)),
                (16, Utc(2025, 3, 1, 4, 50), Stamp),
                (17, Utc(2025, 3, 1, 5), Stamp),
                (18, KeyMax, Stamp),
                (19, KeyMax.AddTicks(1), Stamp),
                (20, KeyMin.AddTicks(-1), Stamp),
                (21, Utc(2025, 3, 1, 6), Stamp),
            })
            {
                tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, DeviceId, key, stamp));
            }
            return tables;
        }

        static Dictionary<string, object> Row(TableDeclaration table, IReadOnlyDictionary<string, object> values) =>
            table.Columns.ToDictionary(column => column.Name, column => values.TryGetValue(column.Name, out var value) ? value : null);

        // A run that never ends fails here rather than hanging the test.
        static async Task<RunEffect> ReadToTheEndAsync(RunReading reading, int pageLimit)
        {
            for (var page = 0; reading.IsDone == false; page++)
            {
                Assert.True(page < 1_000, $"Run {reading.Run.RunNumber} hasn't ended after {page} pages.");
                await reading.ReadPageAsync(pageLimit, Token);
            }
            return reading.Close();
        }

        IEnumerable<long> RowsOf(RunChunk chunk) => writers.Created.First(writer => Path.GetFileName(writer.Path) == chunk.FileName && writer.Closed).Rows.Select(row => row.Id);

        [Fact]
        public void ClassesAAndL_ReadTheirWindowInHourSlices_TheLastThroughItsHighestKey()
        {
            var logRecords = TableDeclarations.LogRecords2;
            var repair = Repair("LogRecords2", KeyMin, KeyMax);
            var first = RepairPeriods.At(logRecords, repair, null);
            Assert.Equal(new ExportPeriod(KeyMin, Utc(2025, 3, 1, 5), new KeyRange(new KeyBound(KeyMin, true), new KeyBound(Utc(2025, 3, 1, 5), false))), first);
            Assert.Equal(first, RepairPeriods.At(logRecords, repair, KeyMin));
            Assert.Equal(new ExportPeriod(Utc(2025, 3, 1, 5), Utc(2025, 3, 1, 6), new KeyRange(new KeyBound(Utc(2025, 3, 1, 5), true), new KeyBound(Utc(2025, 3, 1, 6), false))), RepairPeriods.At(logRecords, repair, Utc(2025, 3, 1, 5)));
            Assert.Equal(new ExportPeriod(Utc(2025, 3, 1, 6), null, KeyRange.Closed(Utc(2025, 3, 1, 6), KeyMax)), RepairPeriods.At(logRecords, repair, Utc(2025, 3, 1, 6)));
            Assert.Equal(new ExportPeriod(KeyMax, null, KeyRange.Closed(KeyMax, KeyMax)), RepairPeriods.At(logRecords, repair, KeyMax));
            Assert.Equal(first, RepairPeriods.At(TableDeclarations.StatusDataLocations2, repair with { TableName = "StatusDataLocations2" }, null));

            // An hour exactly: a last slice of one instant. One key: one slice. No end passes the latest time.
            var hour = repair with { KeyMax = KeyMin.AddHours(1) };
            Assert.Equal(KeyMin.AddHours(1), RepairPeriods.At(logRecords, hour, null).End);
            Assert.Equal(new ExportPeriod(KeyMin.AddHours(1), null, KeyRange.Closed(KeyMin.AddHours(1), KeyMin.AddHours(1))), RepairPeriods.At(logRecords, hour, KeyMin.AddHours(1)));
            Assert.Equal(new ExportPeriod(KeyMin, null, KeyRange.Closed(KeyMin, KeyMin)), RepairPeriods.At(logRecords, repair with { KeyMax = KeyMin }, null));
            Assert.Null(RepairPeriods.At(logRecords, repair with { KeyMax = KeyMin.AddHours(1).AddTicks(-1) }, null).End);
            var latest = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
            var last = repair with { KeyMin = latest.AddHours(-2), KeyMax = latest };
            Assert.Equal(latest.AddHours(-1), RepairPeriods.At(logRecords, last, null).End);
            Assert.Equal(latest, RepairPeriods.At(logRecords, last, latest.AddHours(-1)).End);
            Assert.Equal(new ExportPeriod(latest, null, KeyRange.Closed(latest, latest)), RepairPeriods.At(logRecords, last, latest));
            Assert.Null(RepairPeriods.At(logRecords, last with { KeyMin = latest.AddMinutes(-30) }, null).End);
        }

        [Fact]
        public void ClassU_ReadsItsWindowWhole_ClassR_ItsWholeTable_AndAnythingElseIsRefused()
        {
            var trips = Repair("Trips2", Utc(2025, 1, 1), Utc(2025, 3, 1));
            var whole = new ExportPeriod(Utc(2025, 1, 1), null, KeyRange.Closed(Utc(2025, 1, 1), Utc(2025, 3, 1)));
            Assert.Equal(whole, RepairPeriods.At(TableDeclarations.Trips2, trips, null));
            Assert.Equal(whole, RepairPeriods.At(TableDeclarations.Trips2, trips, Utc(2025, 1, 1)));
            Assert.Throws<ArgumentException>(() => RepairPeriods.At(TableDeclarations.Trips2, trips, Utc(2025, 2, 1)));
            var devices = Repair("Devices2", null, null);
            Assert.Null(RepairPeriods.At(TableDeclarations.Devices2, devices, null));
            Assert.Throws<ArgumentException>(() => RepairPeriods.At(TableDeclarations.Devices2, devices, Utc(2025, 1, 1)));

            // Not a repair, or another table's; a table with no stream; no window, or one that ends before it starts; a
            // start outside it.
            var logRecords = TableDeclarations.LogRecords2;
            var repair = Repair("LogRecords2", KeyMin, KeyMax);
            Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair with { Kind = RunKind.Export }, null));
            Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair with { TableName = "StatusData2" }, null));
            Assert.Contains("has no stream", Assert.Throws<ArgumentException>(() => RepairPeriods.At(TableDeclarations.DiagnosticIds2, repair with { TableName = "DiagnosticIds2" }, null)).Message);
            Assert.Contains("no key window", Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair with { KeyMin = null }, null)).Message);
            Assert.Contains("no key window", Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair with { KeyMax = null }, null)).Message);
            Assert.Contains("no key window", Assert.Throws<ArgumentException>(() => RepairPeriods.At(TableDeclarations.Trips2, trips with { KeyMax = null }, null)).Message);
            Assert.Contains("no key window", Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair with { KeyMax = KeyMin.AddTicks(-1) }, null)).Message);
            Assert.Contains("outside its keys", Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair, KeyMin.AddTicks(-1))).Message);
            Assert.Contains("outside its keys", Assert.Throws<ArgumentException>(() => RepairPeriods.At(logRecords, repair, KeyMax.AddTicks(1))).Message);
        }

        [Theory]
        [InlineData(1, RunReasons.PurgeSummary)]
        [InlineData(2, RunReasons.PurgeSummary)]
        [InlineData(10_000, RunReasons.PurgeSummary)]
        [InlineData(2, RunReasons.WriterGap)]
        public async Task AClassARepair_ReadsItsSlicesWithinItsStamps_IntoChunksNamedAsARepairs(int pageLimit, string reason)
        {
            var reader = new FakeAdapterRowReader(LogRecordTables());
            var runs = new RunChunkWriter(reader, writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), TableDeclarations.LogRecords2, Repair("LogRecords2", KeyMin, KeyMax, reason), []);

            var effect = await ReadToTheEndAsync(reading, pageLimit);

            // The first slice's four rows, cut after three; the second's one; the third's two, through the highest key.
            var chunks = reading.Chunks;
            Assert.Equal([[11L, 12L, 15L], [16L], [17L], [21L, 18L]], chunks.Select(chunk => RowsOf(chunk).ToArray()));
            Assert.Equal(Enumerable.Range(1, 4).Select(chunk => OutputNames.RepairFile("LogRecords2", 20261022091500, "3f9a1c0e7b2d", 9, chunk)), chunks.Select(chunk => chunk.FileName));
            Assert.All(writers.Created, writer => Assert.Equal((OutputKind.Repair, Tag, Tag, (int?)9), (writer.Identity.Kind, writer.Identity.PositionFirst, writer.Identity.PositionLast, writer.Identity.Run)));
            Assert.All(writers.Created.SelectMany(writer => writer.Rows), row => Assert.Equal(Tag, row.Position));
            // Each chunk's bounds: no period start, its slice's keys, and the stamps.
            var firstSlice = new KeyRange(new KeyBound(KeyMin, true), new KeyBound(Utc(2025, 3, 1, 5), false));
            Assert.Equal([firstSlice, firstSlice, new KeyRange(new KeyBound(Utc(2025, 3, 1, 5), true), new KeyBound(Utc(2025, 3, 1, 6), false)), KeyRange.Closed(Utc(2025, 3, 1, 6), KeyMax)], chunks.Select(chunk => chunk.Bounds.Period));
            Assert.All(chunks, chunk => Assert.Equal((OutputKind.Repair, (DateTime?)null, (StampRange?)Stamps), (chunk.Bounds.Kind, chunk.Bounds.PeriodStart, chunk.Bounds.Stamps)));
            // Every statement reads within the stamps, and no more than an hour of keys.
            Assert.All(reader.Attempted, statement => Assert.Equal(Stamps, statement.Stamps));
            Assert.All(reader.Attempted, statement => Assert.True(statement.Keys.To.Value.Value - statement.Keys.From.Value.Value <= RepairPeriods.Slice));

            Assert.Equal(new RunEffect("LogRecords2", 9, RunState.Done, null, 5, Utc(2025, 3, 1, 6), 7, Tag, null), effect);
            Assert.Equal(7, reading.RowsRead);
        }

        [Fact]
        public async Task ARepair_ResumesInTheNextCycle_MidSliceOrAtTheNextSlice_ItsChunksNumberedOn()
        {
            var runs = new RunChunkWriter(new FakeAdapterRowReader(LogRecordTables()), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var run = Repair("LogRecords2", KeyMin, KeyMax);
            var chunks = new List<RunChunk>();
            RunEffect mid;
            using (var first = runs.Start(Settings(), TableDeclarations.LogRecords2, run, []))
            {
                // Two pages of the first slice: three rows make a chunk, and the fourth's is closed with the cycle.
                await first.ReadPageAsync(2, Token);
                await first.ReadPageAsync(2, Token);
                mid = first.Close();
                chunks.AddRange(first.Chunks);
            }
            Assert.Equal((RunState.Running, (DateTime?)null, 3, 4L), (mid.State, mid.NextPeriodStart, mid.NextChunkNumber, mid.RecordsWritten));
            Assert.Equal(new OrderKey([Utc(2025, 3, 1, 4, 50), 16L]), RunResumePoint.Parse(mid.ResumeAfter).AfterIn(["DateTime", "id"]));

            RunEffect next;
            using (var second = runs.Start(Settings(), TableDeclarations.LogRecords2, Resumed(run, mid), []))
            {
                // The first slice has no more: the run moves on to the next, its resume point cleared.
                Assert.Equal(0, await second.ReadPageAsync(2, Token));
                next = second.Close();
                chunks.AddRange(second.Chunks);
            }
            Assert.Equal((RunState.Running, (DateTime?)Utc(2025, 3, 1, 5), (string)null, 3, 4L), (next.State, next.NextPeriodStart, next.ResumeAfter, next.NextChunkNumber, next.RecordsWritten));

            using var third = runs.Start(Settings(), TableDeclarations.LogRecords2, Resumed(Resumed(run, mid), next), []);
            var done = await ReadToTheEndAsync(third, 2);
            chunks.AddRange(third.Chunks);

            Assert.Equal(Enumerable.Range(1, chunks.Count), chunks.Select(chunk => chunk.ChunkNumber));
            Assert.Equal(InWindowAndStamps, chunks.SelectMany(RowsOf));
            Assert.Equal((RunState.Done, 7L, Utc(2025, 3, 1, 6)), (done.State, done.RecordsWritten, done.NextPeriodStart.Value));
            // The chunk closed with the first cycle starts after the chunk before it.
            Assert.Equal(new OrderKey([Utc(2025, 3, 1, 4, 40), 15L]), chunks[1].Bounds.After);
        }

        [Theory]
        [InlineData(RunReasons.PurgeSummary)]
        [InlineData(RunReasons.WriterGap)]
        public async Task AClassLRepair_ReadsItsProcessedRowsOnly_WithinItsStamps(string reason)
        {
            var tables = new InMemoryAdapterTables();
            var locations = TableDeclarations.StatusDataLocations2;
            foreach (var (id, key, processed, stamp) in new (long, DateTime, bool, DateTime)[]
            {
                (1, Utc(2025, 1, 5, 0, 1), true, Stamps.From),
                (2, Utc(2025, 1, 5, 0, 2), false, Stamp),
                (3, Utc(2025, 1, 5, 0, 3), true, Stamps.To.AddTicks(1)),
                (4, Utc(2025, 1, 5, 1, 30), true, Stamps.To),
            })
            {
                tables.Add("StatusDataLocations2", Row(locations, new Dictionary<string, object> { ["id"] = id, ["DateTime"] = key, ["LongLatProcessed"] = processed, ["RecordLastChangedUtc"] = stamp }));
            }
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.SQLServer);
            using var reading = runs.Start(Settings(DataAccessProviderType.SQLServer), locations, Repair("StatusDataLocations2", Utc(2025, 1, 5), Utc(2025, 1, 5, 2), reason), []);

            var effect = await ReadToTheEndAsync(reading, 10);

            // A chunk for each slice that read a row; the last slice, of one instant, reads none.
            Assert.Equal([[1L], [4L]], reading.Chunks.Select(chunk => RowsOf(chunk).ToArray()));
            Assert.Equal((RunState.Done, Utc(2025, 1, 5, 2), 2L), (effect.State, effect.NextPeriodStart.Value, effect.RecordsWritten));
        }

        [Theory]
        [InlineData(RunReasons.PurgeSummary)]
        [InlineData(RunReasons.WriterGap)]
        public async Task AClassURepair_ReadsItsWindowWhole_WithinItsStamps(string reason)
        {
            var tables = new InMemoryAdapterTables();
            var trips = TableDeclarations.Trips2;
            foreach (var (id, start, stamp) in new (long, DateTime, DateTime)[]
            {
                (1, Utc(2025, 1, 1), Stamps.From),
                (2, Utc(2025, 1, 20), Stamps.To),
                (3, Utc(2025, 2, 1), Stamp),
                (4, Utc(2025, 2, 1).AddTicks(1), Stamp),
                (5, Utc(2025, 1, 10), Stamps.From.AddTicks(-1)),
                (6, Utc(2025, 1, 31), Stamp.AddMinutes(1)),
            })
            {
                tables.Add("Trips2", Row(trips, new Dictionary<string, object> { ["id"] = id, ["Start"] = start, ["RecordLastChangedUtc"] = stamp }));
            }
            var reader = new FakeAdapterRowReader(tables);
            var runs = new RunChunkWriter(reader, writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), trips, Repair("Trips2", Utc(2025, 1, 1), Utc(2025, 2, 1), reason), []);

            var effect = await ReadToTheEndAsync(reading, 2);

            // One period over the whole window, both ends included: a month, not sliced.
            var whole = KeyRange.Closed(Utc(2025, 1, 1), Utc(2025, 2, 1));
            Assert.Equal([[1L, 2L, 6L], [3L]], reading.Chunks.Select(chunk => RowsOf(chunk).ToArray()));
            Assert.All(reader.Attempted, statement => Assert.Equal((whole, (StampRange?)Stamps), (statement.Keys, statement.Stamps)));
            Assert.All(reading.Chunks, chunk => Assert.Equal(whole, chunk.Bounds.Period));
            Assert.Equal((RunState.Done, (DateTime?)null, 4L), (effect.State, effect.NextPeriodStart, effect.RecordsWritten));
        }

        [Theory]
        [InlineData(RunReasons.PurgeSummary)]
        [InlineData(RunReasons.WriterGap)]
        public async Task AClassRRepair_ReadsItsWholeTable_WithinItsStamps(string reason)
        {
            var tables = new InMemoryAdapterTables();
            foreach (var (id, stamp) in new (long, DateTime)[] { (1, Stamps.From), (2, Stamps.To.AddTicks(1)), (3, Stamps.To), (4, Stamps.From.AddTicks(-1)) })
            {
                tables.Add("Devices2", Row(TableDeclarations.Devices2, new Dictionary<string, object> { ["id"] = id, ["RecordLastChangedUtc"] = stamp }));
            }
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), TableDeclarations.Devices2, Repair("Devices2", null, null, reason), []);

            var effect = await ReadToTheEndAsync(reading, 10);

            var chunk = Assert.Single(reading.Chunks);
            Assert.Equal([1L, 3L], RowsOf(chunk));
            Assert.Equal(((KeyRange)null, (StampRange?)Stamps), (chunk.Bounds.Period, chunk.Bounds.Stamps));
            Assert.Equal(new RunEffect("Devices2", 9, RunState.Done, null, 2, null, 2, Tag, null), effect);
        }

        [Fact]
        public void ARepairThatCantBeRead_IsRefused()
        {
            var runs = new RunChunkWriter(new FakeAdapterRowReader(new InMemoryAdapterTables()), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var logRecords = TableDeclarations.LogRecords2;
            var repair = Repair("LogRecords2", KeyMin, KeyMax);
            // A writer gap's before its tag is fixed, or while its gap is open; another reason's.
            Assert.Contains("has no tag yet", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { Reason = RunReasons.WriterGap, PositionTag = 0 }, [])).Message);
            Assert.Contains("no stamps", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { Reason = RunReasons.WriterGap, StampMax = null }, [])).Message);
            Assert.Contains("isn't read in pages", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { Reason = RunReasons.Interval }, [])).Message);
            runs.Start(Settings(), logRecords, repair with { Reason = RunReasons.WriterGap, PositionTag = 1 }, []).Dispose();
            // No stamps, or stamps that end before they start; no keys; a period outside them; a run that's done.
            Assert.Contains("no stamps", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { StampMin = null }, [])).Message);
            Assert.Contains("no stamps", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { StampMax = null }, [])).Message);
            Assert.Contains("no stamps", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { StampMax = Stamps.From.AddTicks(-1) }, [])).Message);
            runs.Start(Settings(), logRecords, repair with { StampMax = Stamps.From }, []).Dispose();
            Assert.Contains("no key window", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { KeyMin = null, KeyMax = null }, [])).Message);
            Assert.Contains("outside its keys", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { State = RunState.Running, NextPeriodStart = KeyMax.AddTicks(1) }, [])).Message);
            Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords, repair with { State = RunState.Done }, []));
            // A declaration whose partition key its class contradicts.
            Assert.Contains("declared without a partition key", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), logRecords with { PartitionKey = null }, repair, [])).Message);
            Assert.Contains("declared with a partition key", Assert.Throws<ArgumentException>(() => runs.Start(Settings(), TableDeclarations.Devices2 with { PartitionKey = "RecordLastChangedUtc" }, Repair("Devices2", null, null), [])).Message);
        }

        [Fact]
        public async Task ARepairsChunk_BecomesACycleFileWithItsChunkNumber_AndIsBuiltAgainWithinItsStamps()
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var repair = Repair("LogRecords2", KeyMin, KeyMax);
            using var reading = runs.Start(Settings(), TableDeclarations.LogRecords2, repair, []);
            await ReadToTheEndAsync(reading, 10);

            var chunk = reading.Chunks[0];
            Assert.Equal(new CycleDataFile("LogRecords2", chunk.FileName, OutputKind.Repair, null, Tag, Tag, 9, 1, null, chunk.Bounds.ToJson(), chunk.Built), CycleDataFile.FromRun(chunk, repair));
            Assert.Throws<ArgumentException>(() => CycleDataFile.FromRun(chunk, repair with { Kind = RunKind.Export }));

            foreach (var built in reading.Chunks)
            {
                var rebuilt = await runs.RebuildAsync(Settings(), TableDeclarations.LogRecords2, RunReadBounds.Parse(built.Bounds.ToJson()), built.ChunkNumber, Tag, Token);
                Assert.Equal(built.FileName, rebuilt.FileName);
                Assert.Equal(RowsOf(built), writers.Created[^1].Rows.Select(row => row.Id));
            }

            // A row inserted inside the first chunk's range joins it within the stamps, and not outside them.
            tables.Add("LogRecords2", ReadPlanScenario.LogRecord(30, DeviceId, Utc(2025, 3, 1, 4, 5), Stamp));
            tables.Add("LogRecords2", ReadPlanScenario.LogRecord(31, DeviceId, Utc(2025, 3, 1, 4, 6), Stamps.To.AddTicks(1)));
            await runs.RebuildAsync(Settings(), TableDeclarations.LogRecords2, chunk.Bounds, chunk.ChunkNumber, Tag, Token);
            Assert.Equal([11L, 30L, 12L, 15L], writers.Created[^1].Rows.Select(row => row.Id));
        }

        [Fact]
        public void ARepairsPageSql_FiltersItsStamps_OnEachEngine()
        {
            var slice = new KeyRange(new KeyBound(KeyMin, true), new KeyBound(Utc(2025, 3, 1, 5), false));
            var postgreSql = AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.LogRecords2, ["DateTime", "id"], slice, null, 10, Stamps), DataAccessProviderType.PostgreSQL);
            Assert.Contains("x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1 AND x.\"RecordCreationTimeUtc\" >= @s0 AND x.\"RecordCreationTimeUtc\" <= @s1", postgreSql.Text);
            Assert.Equal(["k0", "k1", "limit", "s0", "s1"], postgreSql.Parameters.ParameterNames.Order());
            var sqlServer = AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10, Stamps), DataAccessProviderType.SQLServer);
            Assert.Contains("WHERE x.[RecordLastChangedUtc] >= @s0 AND x.[RecordLastChangedUtc] <= @s1", sqlServer.Text);
            Assert.StartsWith("SELECT TOP (@limit) ", sqlServer.Text);

            // An export's page has none, and stamps that end before they start are refused.
            Assert.DoesNotContain("@s0", AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10), DataAccessProviderType.SQLServer).Text);
            Assert.Contains("end before they start", Assert.Throws<ArgumentException>(() => ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10, new StampRange(Stamps.To, Stamps.From))).Message);
            Assert.Equal(new StampRange(Stamp, Stamp), ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10, new StampRange(Stamp, Stamp)).Stamps);
        }

        // A summary of two batches over two windows, and its first repair, carrying its details.
        static (PurgeSummaryRow Summary, ExportRunRow Run) PurgedSummary()
        {
            var keyRanges = GcapManifestPurger.FormatKeyRanges([(Utc(2025, 3, 26), Utc(2025, 3, 26, 1)), (Utc(2025, 4, 2), Utc(2025, 4, 2, 1))]);
            var summary = new PurgeSummaryRow(5, "LogRecords2", "LogRecordProcessor2", 41, 43, 3, 7, Stamps.From, Stamps.To, Utc(2025, 3, 26), Utc(2025, 4, 2, 1), keyRanges);
            var request = PurgeRepairs.Plan([summary], new Dictionary<(string TableName, string ServiceId), long>(), ["LogRecords2"]).Requests[0];
            return (summary, Repair("LogRecords2", request.KeyMin, request.KeyMax) with { GapDetail = request.GapDetail });
        }

        [Fact]
        public void APurgeSummarysGap_ComesFromItsFirstRepairsDetails()
        {
            var (summary, run) = PurgedSummary();
            var recorded = Utc(2026, 10, 23, 9);
            Assert.Equal(new PublicationLogEvent(PublicationLogEventType.Gap, recorded, TableName: "LogRecords2", PositionFirst: 41, PositionLast: 43, RowCount: 7, KeyFrom: Utc(2025, 3, 26), KeyTo: Utc(2025, 4, 2, 1), Reason: "purged before publication", Detail: run.GapDetail), RunEvents.PurgeGap(run, recorded));

            // A reference table's summary has no keys, and nor has its gap.
            var stream = GcapStreamCatalog.GetByTableName("Devices2");
            var devices = PurgeRepairs.Plan([summary with { TableName = "Devices2", ServiceId = stream.ServiceId, KeyMin = null, KeyMax = null, KeyRanges = null }], new Dictionary<(string TableName, string ServiceId), long>(), ["Devices2"]).Requests.Single();
            var gap = RunEvents.PurgeGap(Repair("Devices2", null, null) with { GapDetail = devices.GapDetail }, recorded);
            Assert.Equal(((DateTime?)null, (DateTime?)null, (long?)7), (gap.KeyFrom, gap.KeyTo, gap.RowCount));
        }

        [Fact]
        public void APurgeGap_FromARunThatIsntAPurgeSummarysFirstRepair_OrFromDetailsItDidntKeep_IsRefused()
        {
            var (_, run) = PurgedSummary();
            var recorded = Utc(2026, 10, 23, 9);
            Assert.Throws<ArgumentException>(() => RunEvents.PurgeGap(run with { Kind = RunKind.Export }, recorded));
            Assert.Throws<ArgumentException>(() => RunEvents.PurgeGap(run with { Reason = RunReasons.WriterGap }, recorded));
            Assert.Throws<ArgumentException>(() => RunEvents.PurgeGap(run with { GapDetail = null }, recorded));
            Assert.Throws<InvalidDataException>(() => RunEvents.PurgeGap(run with { GapDetail = "{" }, recorded));

            foreach (var (field, value, message) in new (string, JsonNode, string)[]
            {
                ("source", JsonValue.Create("writer gap"), "isn't from a purge summary"),
                ("rows", JsonValue.Create("7"), "rows"),
                ("rows", JsonValue.Create(-1), "out of order"),
                ("first_manifest_id", JsonValue.Create(44), "out of order"),
                ("key_max", null, "out of order"),
                ("key_min", JsonValue.Create("2025-04-02T01:00:00.0000001Z"), "out of order"),
                ("note", JsonValue.Create(1), "doesn't know: note"),
            })
            {
                var detail = JsonNode.Parse(run.GapDetail).AsObject();
                detail[field] = value;
                Assert.Contains(message, Assert.Throws<InvalidDataException>(() => RunEvents.PurgeGap(run with { GapDetail = detail.ToJsonString() }, recorded)).Message);
            }
            var missing = JsonNode.Parse(run.GapDetail).AsObject();
            missing.Remove("rows");
            Assert.Contains("has no rows", Assert.Throws<InvalidDataException>(() => RunEvents.PurgeGap(run with { GapDetail = missing.ToJsonString() }, recorded)).Message);
        }

        // A writer gap's ended repair of the table, its stamps from the announced stamp less the margin to the unannounced
        // one plus it, carrying the details the rule writes.
        static ExportRunRow EndedWriterGapRepair(string table, DateTime? keyMin, DateTime? keyMax)
        {
            var announced = Utc(2026, 10, 1, 8);
            var unannounced = Utc(2026, 10, 1, 9, 30);
            var detail = new WriterGapDetail("LogRecordProcessor2", "ADAPTER-7", WriterGapDetail.Observed, announced, unannounced, WriterGapDetail.EndedByQuiet, 30);
            return Repair(table, keyMin, keyMax, RunReasons.WriterGap) with { StampMin = announced - WriterGaps.StampMargin, StampMax = unannounced + WriterGaps.StampMargin, GapDetail = detail.ToJson() };
        }

        [Fact]
        public void AWriterGapsGap_ComesFromItsRepairsDetails_WithItsStamps_AndWhatItCantGuarantee()
        {
            var keyMin = Utc(2026, 9, 1, 7, 45);
            var run = EndedWriterGapRepair("LogRecords2", keyMin, Utc(2026, 10, 1, 9, 45));
            var recorded = Utc(2026, 10, 23, 9);

            var gap = RunEvents.WriterGap(run, recorded);

            // No manifest ids and no count: the writes carried none.
            Assert.Equal(new PublicationLogEvent(PublicationLogEventType.Gap, recorded, TableName: "LogRecords2", KeyFrom: keyMin, KeyTo: Utc(2026, 10, 1, 9, 45), Reason: "written without announcement", Detail: gap.Detail), gap);
            var expected = new JsonObject
            {
                ["source"] = "writer gap",
                ["run"] = 9,
                ["service"] = "LogRecordProcessor2",
                ["machine"] = "ADAPTER-7",
                ["found"] = "observed",
                ["announced"] = "2026-10-01T08:00:00.0000000Z",
                ["unannounced"] = "2026-10-01T09:30:00.0000000Z",
                ["ended_by"] = "no change for 60 minutes",
                ["lookback_days"] = 30,
                ["stamp_min"] = "2026-10-01T07:45:00.0000000Z",
                ["stamp_max"] = "2026-10-01T09:45:00.0000000Z",
                ["not_guaranteed"] = new JsonArray("rows keyed before 2026-09-01T07:45:00.0000000Z", "rows keyed after 2026-10-01T09:45:00.0000000Z", "stamps more than 15 minutes from the database's clock"),
            };
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(gap.Detail)), gap.Detail);

            // A reference table's repair has no keys: nor has its gap, and only its stamps can't be guaranteed.
            var devices = RunEvents.WriterGap(EndedWriterGapRepair("Devices2", null, null), recorded);
            Assert.Equal(((DateTime?)null, (DateTime?)null), (devices.KeyFrom, devices.KeyTo));
            Assert.True(JsonNode.DeepEquals(new JsonArray("stamps more than 15 minutes from the database's clock"), JsonNode.Parse(devices.Detail)["not_guaranteed"]), devices.Detail);
        }

        [Fact]
        public void AWriterGap_FromARunThatIsntAnEndedWriterGapRepair_OrFromDetailsTheRuleDidntWrite_IsRefused()
        {
            var run = EndedWriterGapRepair("LogRecords2", Utc(2026, 9, 1, 7, 45), Utc(2026, 10, 1, 9, 45));
            var recorded = Utc(2026, 10, 23, 9);
            RunEvents.WriterGap(run with { KeyMax = run.KeyMin }, recorded);
            foreach (var wrong in new[]
            {
                run with { Kind = RunKind.Export },
                run with { Reason = RunReasons.PurgeSummary },
                run with { GapDetail = null },
                run with { StampMin = null },
                run with { StampMax = null },
            })
            {
                Assert.Throws<ArgumentException>(() => RunEvents.WriterGap(wrong, recorded));
            }
            // A purge summary's gap from it is refused too.
            Assert.Throws<ArgumentException>(() => RunEvents.PurgeGap(run, recorded));

            foreach (var wrong in new[]
            {
                run with { GapDetail = "{" },
                run with { GapDetail = run.GapDetail.Replace("\"writer gap\"", "\"purge summary\"", StringComparison.Ordinal) },
                run with { GapDetail = run.GapDetail.Replace("\"no change for 60 minutes\"", "null", StringComparison.Ordinal) },
                run with { KeyMax = null },
                run with { KeyMin = null },
                run with { KeyMax = run.KeyMin.Value.AddTicks(-1) },
            })
            {
                Assert.Throws<InvalidDataException>(() => RunEvents.WriterGap(wrong, recorded));
            }
            var missing = JsonNode.Parse(run.GapDetail).AsObject();
            missing.Remove("lookback_days");
            Assert.Throws<InvalidDataException>(() => RunEvents.WriterGap(run with { GapDetail = missing.ToJsonString() }, recorded));
        }
    }
}
