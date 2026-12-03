using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A run read in pages into chunks, on the tables in memory: every row of every period once, the chunks cut at the
    /// target and at each period's end, numbered on across cycles; a resume after the last chunk's last key; each engine's
    /// paging order; a location table's processed rows; a chunk built again from its bounds; a boundary that appears
    /// mid-run; a page resumed after a timeout with the rest of its limit.
    /// </summary>
    public sealed class RunReadingTests
    {
        const long Tag = 45;
        const long DeviceId = 7_700_000_007;
        static readonly TableDeclaration LogRecords = TableDeclarations.LogRecords2;
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
        readonly RecordingWriterFactory writers = new(100);

        static DateTime Utc(int year, int month, int day, int hour = 0, long ticks = 0) => new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Utc).AddTicks(ticks);

        static CancellationToken Token => TestContext.Current.CancellationToken;

        // Three rows to a chunk: a row's estimate is 100 bytes.
        static StreamFileSettings Settings(DataAccessProviderType engine = DataAccessProviderType.PostgreSQL) =>
            new("5.3.0.0-test", "5.3.0.0", engine, "demo_fleet", 20261022091500, "3f9a1c0e7b2d", Path.Combine(Path.GetTempPath(), "gcap-run-reading-tests"), 250);

        static ExportRunRow Export(DateTime nextPeriodStart, DateTime? cutoff = null) =>
            new("LogRecords2", 7, RunKind.Export, RunReasons.FirstStart, null, 20261022091500, Tag, cutoff, null, null, null, null, nextPeriodStart, null, 1, 0, RunState.Registered, Utc(2026, 10, 22), null);

        static ExportRunRow Resumed(ExportRunRow run, RunEffect effect) =>
            run with { State = effect.State, ResumeAfter = effect.ResumeAfter, NextChunkNumber = effect.NextChunkNumber, NextPeriodStart = effect.NextPeriodStart, RecordsWritten = effect.RecordsWritten };

        // LogRecords2's rows: before the first partition, in each, and past the newest (a bad clock).
        static InMemoryAdapterTables LogRecordTables(IComparer<Guid> uuidOrder = null)
        {
            var tables = new InMemoryAdapterTables(uuidOrder);
            var keys = new[]
            {
                Utc(2024, 12, 20, 5), Utc(2024, 12, 31, 23, 9_999_999),
                Utc(2025, 1, 1), Utc(2025, 1, 2), Utc(2025, 1, 3), Utc(2025, 1, 4), Utc(2025, 1, 31, 23, 9_999_999),
                Utc(2025, 2, 14),
                Utc(2025, 3, 1), Utc(2025, 6, 1),
            };
            for (var index = 0; index < keys.Length; index++)
            {
                // Ids against the keys' order, so SQL Server's id paging reads another order than PostgreSQL's.
                tables.Add("LogRecords2", ReadPlanScenario.LogRecord(100 - index * 7 % 10, DeviceId, keys[index], ReadPlanScenario.Stamp));
            }
            return tables;
        }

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

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(10_000)]
        public async Task AnExport_ReadsEveryRowOnce_InChunksCutAtTheTargetAndAtEachPeriodsEnd(int pageLimit)
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), LogRecords, Export(Utc(2024, 12, 20)), Boundaries);

            var effect = await ReadToTheEndAsync(reading, pageLimit);

            var chunks = reading.Chunks;
            Assert.Equal(Enumerable.Range(1, chunks.Count), chunks.Select(chunk => chunk.ChunkNumber));
            // December's 2 rows; January's 5, cut after 3; February's 1; March's and June's 2.
            Assert.Equal([2, 3, 2, 1, 2], chunks.Select(chunk => RowsOf(chunk).Count()));
            Assert.Equal(["20241220", "20250101", "20250101", "20250201", "20250301"], chunks.Select(chunk => chunk.FileName.Split('_')[5]));
            Assert.All(chunks, chunk => Assert.Equal(OutputNames.ExportFile("LogRecords2", 20261022091500, "3f9a1c0e7b2d", 7, ExportPeriods.NameDate(chunk.Bounds.PeriodStart.Value), chunk.ChunkNumber), chunk.FileName));
            var read = chunks.SelectMany(RowsOf).ToList();
            Assert.Equal(tables.Rows("LogRecords2").Select(row => (long)row["id"]).Order(), read.Order());
            Assert.All(writers.Created.SelectMany(writer => writer.Rows), row => Assert.Equal(Tag, row.Position));
            Assert.All(writers.Created, writer => Assert.Equal((OutputKind.Export, Tag, Tag, (int?)7), (writer.Identity.Kind, writer.Identity.PositionFirst, writer.Identity.PositionLast, writer.Identity.Run)));

            Assert.Equal(new RunEffect("LogRecords2", 7, RunState.Done, null, chunks.Count + 1, Utc(2025, 3, 1), read.Count, Tag, null), effect);
            Assert.Equal(read.Count, reading.RowsRead);
        }

        [Fact]
        public async Task EachChunk_BuiltAgainFromItsBounds_ReadsItsOwnRows_AndARowInsertedInsideItsRange()
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), LogRecords, Export(Utc(2024, 12, 20)), Boundaries);
            await ReadToTheEndAsync(reading, 2);

            foreach (var chunk in reading.Chunks)
            {
                var rebuilt = await runs.RebuildAsync(Settings(), LogRecords, RunReadBounds.Parse(chunk.Bounds.ToJson()), chunk.ChunkNumber, Tag, Token);
                Assert.Equal(chunk.FileName, rebuilt.FileName);
                Assert.Equal(RowsOf(chunk), writers.Created[^1].Rows.Select(row => row.Id));
            }

            // January's first chunk ends at January 3rd: a row inserted on the 2nd joins it; one on the 3rd, after its last
            // row in the order, doesn't, nor does one in the next chunk's range.
            var january = reading.Chunks[1];
            tables.Add("LogRecords2", ReadPlanScenario.LogRecord(500, DeviceId, Utc(2025, 1, 2, 12), ReadPlanScenario.Stamp));
            tables.Add("LogRecords2", ReadPlanScenario.LogRecord(501, DeviceId, Utc(2025, 1, 3, 1), ReadPlanScenario.Stamp));
            await runs.RebuildAsync(Settings(), LogRecords, january.Bounds, january.ChunkNumber, Tag, Token);
            Assert.Equal(RowsOf(january).Append(500).Order(), writers.Created[^1].Rows.Select(row => row.Id).Order());
        }

        [Fact]
        public async Task AnExport_ResumesInTheNextCycle_AfterItsLastChunksLastKey_ItsChunksNumberedOn()
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var run = Export(Utc(2024, 12, 20));
            RunEffect effect;
            var chunks = new List<RunChunk>();
            using (var first = runs.Start(Settings(), LogRecords, run, Boundaries))
            {
                // December's two rows, then two of January's.
                await first.ReadPageAsync(2, Token);
                await first.ReadPageAsync(2, Token);
                await first.ReadPageAsync(2, Token);
                effect = first.Close();
                chunks.AddRange(first.Chunks);
            }
            Assert.Equal((RunState.Running, Utc(2025, 1, 1), 4L, 3), (effect.State, effect.NextPeriodStart.Value, effect.RecordsWritten, effect.NextChunkNumber));
            Assert.Equal(new OrderKey([Utc(2025, 1, 2), 100L - 3 * 7 % 10]), RunResumePoint.Parse(effect.ResumeAfter).AfterIn(["DateTime", "id"]));

            using var second = runs.Start(Settings(), LogRecords, Resumed(run, effect), Boundaries);
            var done = await ReadToTheEndAsync(second, 2);
            chunks.AddRange(second.Chunks);

            Assert.Equal(Enumerable.Range(1, chunks.Count), chunks.Select(chunk => chunk.ChunkNumber));
            Assert.Equal(tables.Rows("LogRecords2").Select(row => (long)row["id"]).Order(), chunks.SelectMany(RowsOf).Order());
            Assert.Equal((RunState.Done, 10L), (done.State, done.RecordsWritten));
            // The resumed chunk's bounds start after the resume point.
            Assert.Equal(new OrderKey([Utc(2025, 1, 2), 100L - 3 * 7 % 10]), second.Chunks[0].Bounds.After);
        }

        [Fact]
        public async Task OnSqlServer_AnExportPagesById_WithinEachPeriod()
        {
            var tables = LogRecordTables(UuidOrder.SqlServer);
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.SQLServer);
            Assert.Equal(["id"], runs.PagingKey(LogRecords));
            using var reading = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, Export(Utc(2024, 12, 20)), Boundaries);
            var cycle = await reading.ReadPageAsync(4, Token);
            var effect = reading.Close();

            // December's two rows end the first page early; January's resume point is cleared.
            Assert.Equal(2, cycle);
            Assert.Null(effect.ResumeAfter);
            Assert.Equal(Utc(2025, 1, 1), effect.NextPeriodStart);

            using var rest = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, Resumed(Export(Utc(2024, 12, 20)), effect), Boundaries);
            await rest.ReadPageAsync(2, Token);
            var middle = rest.Close();
            Assert.Equal(["id"], RunResumePoint.Parse(middle.ResumeAfter).OrderColumns);
            using var last = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, Resumed(Export(Utc(2024, 12, 20)), middle), Boundaries);
            await ReadToTheEndAsync(last, 2);

            var chunks = reading.Chunks.Concat(rest.Chunks).Concat(last.Chunks).ToList();
            Assert.Equal(tables.Rows("LogRecords2").Select(row => (long)row["id"]).Order(), chunks.SelectMany(RowsOf).Order());
            // Within a period, by id.
            Assert.All(chunks, chunk => Assert.Equal(RowsOf(chunk).Order(), RowsOf(chunk)));
        }

        [Fact]
        public async Task AnExportFromACutoff_ReadsFromIt_TheHoldAtItsPartitionsStart()
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var cutoff = Utc(2025, 1, 3);
            using var reading = runs.Start(Settings(), LogRecords, Export(ExportPeriods.FirstPeriodStart(Boundaries, cutoff, Utc(2024, 12, 20, 5), Utc(2026, 10, 22)), cutoff), Boundaries);
            await ReadToTheEndAsync(reading, 3);

            Assert.Equal("20250101", reading.Chunks[0].FileName.Split('_')[5]);
            Assert.Equal(new KeyBound(cutoff, true), reading.Chunks[0].Bounds.Period.From);
            Assert.Equal(tables.Rows("LogRecords2").Where(row => (DateTime)row["DateTime"] >= cutoff).Select(row => (long)row["id"]).Order(), reading.Chunks.SelectMany(RowsOf).Order());
        }

        [Fact]
        public async Task ABoundaryThatAppearsMidRun_OnlyReReadsRowsDatedPastIt()
        {
            var tables = LogRecordTables();
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.SQLServer);
            var run = Export(Utc(2025, 2, 1));
            // The last period, unbounded, read in part.
            using var first = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, run, [Utc(2025, 1, 1), Utc(2025, 2, 1)]);
            await first.ReadPageAsync(2, Token);
            var effect = first.Close();
            // Then March's partition is made.
            using var second = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, Resumed(run, effect), Boundaries);
            await ReadToTheEndAsync(second, 2);

            var read = first.Chunks.Concat(second.Chunks).SelectMany(RowsOf).ToList();
            var expected = tables.Rows("LogRecords2").Where(row => (DateTime)row["DateTime"] >= Utc(2025, 2, 1)).Select(row => (long)row["id"]).ToList();
            Assert.Equal(expected.Order(), read.Distinct().Order());
            Assert.All(read.GroupBy(id => id).Where(group => group.Count() > 1), group => Assert.True((DateTime)tables.Rows("LogRecords2").Single(row => (long)row["id"] == group.Key)["DateTime"] >= Utc(2025, 3, 1)));
        }

        [Fact]
        public async Task ASnapshot_ReadsItsWholeTableByItsPagingKey_InParts()
        {
            var tables = new InMemoryAdapterTables();
            var devices = TableDeclarations.Devices2;
            foreach (var id in new long[] { 9, 3, 7, 1, 5 })
            {
                tables.Add("Devices2", devices.Columns.ToDictionary(column => column.Name, column => column.Name == "id" ? (object)id : null));
            }
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var snapshot = new ExportRunRow("Devices2", 3, RunKind.Snapshot, RunReasons.FirstStart, null, 20261022091500, 77, null, null, null, null, null, null, null, 1, 0, RunState.Registered, Utc(2026, 10, 22), null);
            using var reading = runs.Start(Settings(), devices, snapshot, []);
            var effect = await ReadToTheEndAsync(reading, 2);

            Assert.Equal([[1L, 3L, 5L], [7L, 9L]], reading.Chunks.Select(chunk => RowsOf(chunk).ToArray()));
            Assert.Equal([OutputNames.SnapshotFile("Devices2", 20261022091500, "3f9a1c0e7b2d", 3, 1), OutputNames.SnapshotFile("Devices2", 20261022091500, "3f9a1c0e7b2d", 3, 2)], reading.Chunks.Select(chunk => chunk.FileName));
            Assert.Equal(new RunEffect("Devices2", 3, RunState.Done, null, 3, null, 5, 77, null), effect);
            Assert.All(reading.Chunks, chunk => Assert.Null(chunk.Bounds.Period));
        }

        [Fact]
        public async Task ASnapshotsFirstRead_CarriesTheCyclesClock_AndNoLaterReadOrOtherRunDoes()
        {
            var tables = new InMemoryAdapterTables();
            var devices = TableDeclarations.Devices2;
            foreach (var id in new long[] { 1, 2, 3, 4 })
            {
                tables.Add("Devices2", devices.Columns.ToDictionary(column => column.Name, column => column.Name == "id" ? (object)id : null));
            }
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var snapshot = new ExportRunRow("Devices2", 3, RunKind.Snapshot, RunReasons.Interval, null, 20261022091500, 77, null, null, null, null, null, null, null, 1, 0, RunState.Registered, Utc(2026, 10, 22), null);
            var started = Utc(2026, 10, 22, 9, 1_234_567);

            // The first cycle reads two rows of the registered snapshot; the next, the rest of it, running.
            RunEffect first;
            using (var reading = runs.Start(Settings(), devices, snapshot, [], started))
            {
                await reading.ReadPageAsync(2, Token);
                first = reading.Close();
            }
            Assert.Equal((RunState.Running, (DateTime?)started), (first.State, first.SnapshotStartedUtc));
            using (var reading = runs.Start(Settings(), devices, Resumed(snapshot, first), [], started.AddMinutes(1)))
            {
                var rest = await ReadToTheEndAsync(reading, 2);
                Assert.Equal((RunState.Done, (DateTime?)null), (rest.State, rest.SnapshotStartedUtc));
            }

            // An export's first read carries none, nor a snapshot's read without the clock.
            var exports = new RunChunkWriter(new FakeAdapterRowReader(LogRecordTables()), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using (var export = exports.Start(Settings(), LogRecords, Export(Utc(2024, 12, 20)), Boundaries, started))
            {
                Assert.Null((await ReadToTheEndAsync(export, 10)).SnapshotStartedUtc);
            }
            using (var reading = runs.Start(Settings(), devices, snapshot with { RunNumber = 4 }, []))
            {
                Assert.Null((await ReadToTheEndAsync(reading, 10)).SnapshotStartedUtc);
            }
        }

        [Fact]
        public async Task ARunsChunks_BecomeCycleFiles_AtItsTagWithItsNumber_AndNoOtherRunTakesThem()
        {
            var runs = new RunChunkWriter(new FakeAdapterRowReader(LogRecordTables()), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var export = Export(Utc(2024, 12, 20));
            using var reading = runs.Start(Settings(), LogRecords, export, Boundaries);
            await ReadToTheEndAsync(reading, 10);
            var chunk = reading.Chunks[1];
            Assert.Equal(new CycleDataFile("LogRecords2", chunk.FileName, OutputKind.Export, null, Tag, Tag, 7, 2, null, chunk.Bounds.ToJson(), chunk.Built), CycleDataFile.FromRun(chunk, export));
            Assert.Throws<ArgumentException>(() => CycleDataFile.FromRun(chunk, export with { RunNumber = 8 }));
            Assert.Throws<ArgumentException>(() => CycleDataFile.FromRun(chunk, export with { TableName = "StatusData2" }));
            Assert.Throws<ArgumentException>(() => CycleDataFile.FromRun(chunk, export with { Kind = RunKind.Repair }));

            var tables = new InMemoryAdapterTables();
            tables.Add("Devices2", TableDeclarations.Devices2.Columns.ToDictionary(column => column.Name, column => column.Name == "id" ? (object)1L : null));
            var snapshotRuns = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var snapshot = new ExportRunRow("Devices2", 3, RunKind.Snapshot, RunReasons.FirstStart, null, 20261022091500, 77, null, null, null, null, null, null, null, 1, 0, RunState.Registered, Utc(2026, 10, 22), null);
            using var snapshotReading = snapshotRuns.Start(Settings(), TableDeclarations.Devices2, snapshot, []);
            await ReadToTheEndAsync(snapshotReading, 10);
            var part = snapshotReading.Chunks.Single();
            Assert.Equal(new CycleDataFile("Devices2", part.FileName, OutputKind.Snapshot, null, 77, 77, 3, null, 1, part.Bounds.ToJson(), part.Built), CycleDataFile.FromRun(part, snapshot));
        }

        [Fact]
        public async Task ALocationTablesExport_ReadsItsProcessedRowsOnly()
        {
            var tables = new InMemoryAdapterTables();
            var locations = TableDeclarations.StatusDataLocations2;
            foreach (var (id, processed) in new[] { (1L, true), (2L, false), (3L, true) })
            {
                tables.Add("StatusDataLocations2", locations.Columns.ToDictionary(column => column.Name, column => column.Name switch
                {
                    "id" => (object)id,
                    "DateTime" => Utc(2025, 1, 5).AddMinutes(id),
                    "LongLatProcessed" => processed,
                    _ => null,
                }));
            }
            var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            var export = Export(Utc(2025, 1, 5)) with { TableName = "StatusDataLocations2" };
            using var reading = runs.Start(Settings(), locations, export, Boundaries);
            await ReadToTheEndAsync(reading, 10);

            Assert.Equal([1L, 3L], reading.Chunks.SelectMany(RowsOf));
        }

        [Fact]
        public async Task APageThatTimesOutAfterRows_ResumesWithTheRestOfItsLimit()
        {
            var tables = LogRecordTables();
            var reader = new FakeAdapterRowReader(tables, attempt => attempt == 1 ? 1 : null);
            var runs = new RunChunkWriter(reader, writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = runs.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)), Boundaries);

            Assert.Equal(3, await reading.ReadPageAsync(3, Token));
            Assert.Equal([3, 2], reader.Attempted.Select(statement => statement.Limit.Value));

            // A page that timed out as its last row streamed has all it asked for.
            var attempts = 0;
            var page = ReadStatement.ForPage(LogRecords, ["DateTime", "id"], new KeyRange(new KeyBound(Utc(2025, 1, 1), true), null), null, 2);
            await AdapterRowReader.ReadStatementsAsync(page, (_, _) => { }, (statement, number, onRow, token) =>
            {
                attempts++;
                return Task.FromResult(new ReadAttempt(2, new OrderKey([Utc(2025, 1, 2), 1L]), ExceptionDispatchInfo.Capture(new TimeoutException())));
            }, UuidOrder.PostgreSql, Token);
            Assert.Equal(1, attempts);
        }

        [Fact]
        public async Task APageIsNeverSplit_SoOneThatTimesOutBeforeAnyRow_FailsWithItsTimeout()
        {
            // SQL Server pages some tables by id, which halves by key wouldn't keep in order.
            var january = new KeyRange(new KeyBound(Utc(2025, 1, 1), true), new KeyBound(Utc(2025, 2, 1), false));
            Assert.Null(StatementSplitter.Split(ReadStatement.ForPage(LogRecords, ["id"], january, null, 10), UuidOrder.SqlServer));
            Assert.Null(StatementSplitter.Split(ReadStatement.ForPage(LogRecords, ["DateTime", "id"], january, new OrderKey([Utc(2025, 1, 2), 3L]), 10), UuidOrder.PostgreSql));
            Assert.Null(StatementSplitter.Split(ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10), UuidOrder.PostgreSql));

            var reader = new FakeAdapterRowReader(LogRecordTables(), _ => 0);
            var runs = new RunChunkWriter(reader, writers, new RowSizeEstimates(), DataAccessProviderType.SQLServer);
            using var reading = runs.Start(Settings(DataAccessProviderType.SQLServer), LogRecords, Export(Utc(2025, 1, 1)), Boundaries);
            await Assert.ThrowsAsync<TimeoutException>(() => reading.ReadPageAsync(3, Token));
            Assert.Single(reader.Attempted);
        }

        [Fact]
        public async Task AChunksBounds_ReadInAnotherOrder_AreRefused_WhenItsBuiltAgain()
        {
            var tables = LogRecordTables();
            var postgreSql = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            using var reading = postgreSql.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)), Boundaries);
            await reading.ReadPageAsync(2, Token);
            reading.Close();
            var chunk = reading.Chunks[0];

            // A database moved to the other engine pages LogRecords2 by id, so its chunks' bounds read other rows.
            var sqlServer = new RunChunkWriter(new FakeAdapterRowReader(tables), writers, new RowSizeEstimates(), DataAccessProviderType.SQLServer);
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() => sqlServer.RebuildAsync(Settings(DataAccessProviderType.SQLServer), LogRecords, chunk.Bounds, chunk.ChunkNumber, Tag, Token));
            Assert.Contains("was read in the order (DateTime, id), and this release reads the table in (id)", refused.Message);
        }

        [Fact]
        public void ARunThatIsntReadInPagesHere_IsRefused()
        {
            var runs = new RunChunkWriter(new FakeAdapterRowReader(new InMemoryAdapterTables()), writers, new RowSizeEstimates(), DataAccessProviderType.PostgreSQL);
            Assert.Throws<ArgumentException>(() => runs.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)) with { Kind = RunKind.Repair }, Boundaries));
            Assert.Throws<ArgumentException>(() => runs.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)) with { Kind = RunKind.Snapshot }, Boundaries));
            Assert.Throws<ArgumentException>(() => runs.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)) with { State = RunState.Done }, Boundaries));
            Assert.Throws<ArgumentException>(() => runs.Start(Settings(), TableDeclarations.Devices2, Export(Utc(2025, 1, 1)), Boundaries));
            Assert.Throws<InvalidDataException>(() => runs.Start(Settings(), LogRecords, Export(Utc(2025, 1, 1)) with { ResumeAfter = new RunResumePoint(["id"], new OrderKey([4L])).ToJson() }, Boundaries));
        }

        [Fact]
        public void APagesSql_IsAPlainRange_InThePagingOrder_WithTheEnginesLimit()
        {
            var period = new KeyRange(new KeyBound(Utc(2025, 1, 1), true), new KeyBound(Utc(2025, 2, 1), false));
            var postgreSql = AdapterReadSql.Build(ReadStatement.ForPage(LogRecords, ["DateTime", "id"], period, new OrderKey([Utc(2025, 1, 2), 7L]), 10_000), DataAccessProviderType.PostgreSQL).Text;
            Assert.EndsWith("ORDER BY x.\"DateTime\", x.\"id\" LIMIT @limit;", postgreSql);
            Assert.Contains("x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1", postgreSql);
            var sqlServer = AdapterReadSql.Build(ReadStatement.ForPage(LogRecords, ["id"], period, null, 10_000), DataAccessProviderType.SQLServer).Text;
            Assert.StartsWith("SELECT TOP (@limit) ", sqlServer);
            // A period's page is compiled for its values on SQL Server, so its seek is on the period's one partition.
            Assert.EndsWith("ORDER BY x.[id] OPTION (RECOMPILE);", sqlServer);
            Assert.DoesNotContain("OPTION", postgreSql);

            // A run's page of a location table reads processed rows only, on both engines, whichever location table:
            // RunRegistrar.PositionTagAsync relies on it.
            foreach (var locationTable in new[] { TableDeclarations.StatusDataLocations2, TableDeclarations.FaultDataLocations2 })
            {
                Assert.Contains("x.\"LongLatProcessed\" = true", AdapterReadSql.Build(ReadStatement.ForPage(locationTable, ["DateTime", "id"], period, null, 5), DataAccessProviderType.PostgreSQL).Text);
                Assert.Contains("x.[LongLatProcessed] = 1", AdapterReadSql.Build(ReadStatement.ForPage(locationTable, ["DateTime", "id"], period, null, 5), DataAccessProviderType.SQLServer).Text);
            }
            Assert.DoesNotContain("LongLatProcessed", AdapterReadSql.Build(ReadStatement.ForPage(LogRecords, ["DateTime", "id"], period, null, 5), DataAccessProviderType.PostgreSQL).Text);
            var location = AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.StatusDataLocations2, ["DateTime", "id"], period, null, 5), DataAccessProviderType.SQLServer).Text;
            Assert.Contains("x.[LongLatProcessed] = 1", location);
            Assert.EndsWith("ORDER BY x.[DateTime], x.[id] OPTION (RECOMPILE);", location);
            var snapshot = AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, null), DataAccessProviderType.PostgreSQL).Text;
            Assert.DoesNotContain("WHERE", snapshot);
            Assert.DoesNotContain("LIMIT", snapshot);
            Assert.EndsWith("ORDER BY x.[id];", AdapterReadSql.Build(ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], null, null, 10_000), DataAccessProviderType.SQLServer).Text);

            Assert.Throws<ArgumentException>(() => AdapterReadSql.Build(ReadStatement.ForWindow(LogRecords, period, null) with { Limit = 5 }, DataAccessProviderType.PostgreSQL));
            Assert.Throws<ArgumentException>(() => ReadStatement.ForPage(TableDeclarations.Devices2, ["id"], period, null, 5));
            Assert.Throws<ArgumentException>(() => ReadStatement.ForPage(LogRecords, ["id"], null, null, 5));
        }
    }
}
