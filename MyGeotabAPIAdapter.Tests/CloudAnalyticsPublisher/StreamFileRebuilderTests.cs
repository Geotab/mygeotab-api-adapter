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
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A recorded stream file or run chunk built again from its row's read bounds alone, under its own name; a row whose
    /// bounds build another name or are another run's, a chunk's row without its numbers, and a file that doesn't build
    /// from bounds, are refused.
    /// </summary>
    public sealed class StreamFileRebuilderTests : IDisposable
    {
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;

        // The rebuild makes the cycle's folder if it's gone, so the local paths go below a folder of the test's own.
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-rebuild-tests", Guid.NewGuid().ToString("N"));
        static readonly GcapStream Stream = GcapStreamCatalog.GetByTableName("LogRecords2");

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

        static async Task<(FakeAdapterRowReader Reader, StreamFile Part, RecordingWriterFactory Built)> BuildPartAsync()
        {
            var (rows, entries, _) = ReadPlanScenario.Build(device => device, 1000);
            var tables = new InMemoryAdapterTables();
            foreach (var row in rows)
            {
                tables.Add("LogRecords2", row);
            }
            var reader = new FakeAdapterRowReader(tables);
            var built = new RecordingWriterFactory(100);
            var estimates = new RowSizeEstimates();
            estimates.Record("LogRecords2", 1_000, 10);
            var settings = new StreamFileSettings(CycleWorld.Identity.PublisherVersion, CycleWorld.Identity.AdapterDatabaseVersion, CycleWorld.Identity.SourceEngine, CycleWorld.Identity.SourceName, 20261022120000, "fedcba987654", "built", 1_000);
            var result = await new StreamFileWriter(reader, built, estimates).WriteAsync(settings, Table, Stream, [new EntryGroup(entries)], Token);
            return (reader, result.Files[1], built);
        }

        static PendingFileRow RowOf(StreamFile file, string path) => new(7, 3, PendingFileRole.Data, path, "LogRecords2", OutputKind.Stream, "LogRecordProcessor2", file.FirstEntryId, file.LastEntryId,
            null, null, file.Part, file.Built.KeyFrom, file.Built.KeyTo, file.Bounds.ToJson(), file.Built.RowCount, file.Built.SizeBytes, "0", "0", PendingFileState.Recorded);

        static PendingCycleRow Cycle => new(3, Guid.NewGuid(), 3, 20261022120000, "fedcba987654", "v1", CycleEffects.None.ToJson(), "{}");

        [Fact]
        public async Task ARecordedPart_IsBuiltAgainFromItsBoundsAlone_UnderItsOwnName()
        {
            var (reader, part, built) = await BuildPartAsync();
            var rebuiltWriters = new RecordingWriterFactory(100);
            var rebuilder = new StreamFileRebuilder(new StreamFileWriter(reader, rebuiltWriters, new RowSizeEstimates()), new RunChunkWriter(reader, rebuiltWriters, new RowSizeEstimates(), CycleWorld.Identity.SourceEngine), CycleWorld.Identity);
            var localPath = Path.Combine(root, "work", "cycle-3", part.FileName);
            var rebuilt = await rebuilder.RebuildAsync(Cycle, RowOf(part, "LogRecords2/2026/10/22/" + part.FileName), localPath, Token);

            var writer = Assert.Single(rebuiltWriters.Created);
            Assert.Equal(Path.GetFullPath(localPath), Path.GetFullPath(writer.Path));
            Assert.Equal(built.Created[1].Rows, writer.Rows);
            Assert.Equal(built.Created[1].Identity, writer.Identity);
            Assert.Equal(part.Built.RowCount, rebuilt.RowCount);
        }

        [Fact]
        public async Task ARowWhoseBoundsBuildAnotherName_OrAFileThatDoesntBuildFromBounds_IsRefused()
        {
            var (reader, part, _) = await BuildPartAsync();
            var rebuilder = new StreamFileRebuilder(new StreamFileWriter(reader, new RecordingWriterFactory(100), new RowSizeEstimates()), new RunChunkWriter(reader, new RecordingWriterFactory(100), new RowSizeEstimates(), CycleWorld.Identity.SourceEngine), CycleWorld.Identity);
            var wrongName = Path.Combine(root, "work", "cycle-3", "LogRecords2-something-else.parquet");
            var row = RowOf(part, "LogRecords2/2026/10/22/" + part.FileName);
            Assert.Contains("not the file its row records", (await Assert.ThrowsAsync<InvalidOperationException>(() => rebuilder.RebuildAsync(Cycle, row, wrongName, Token))).Message);

            foreach (var other in new[] { row with { Kind = null, TableName = null }, row with { ReadBounds = null } })
            {
                Assert.Contains("doesn't build again from read bounds", (await Assert.ThrowsAsync<NotSupportedException>(() => rebuilder.RebuildAsync(Cycle, other, wrongName, Token))).Message);
            }
            // An export's or a repair's row with bounds that aren't a chunk's.
            Assert.Contains("has no version", (await Assert.ThrowsAsync<InvalidDataException>(() => rebuilder.RebuildAsync(Cycle, row with { Kind = OutputKind.Export, ReadBounds = "{}" }, wrongName, Token))).Message);
            Assert.Contains("has no run", (await Assert.ThrowsAsync<InvalidDataException>(() => rebuilder.RebuildAsync(Cycle, row with { Kind = OutputKind.Repair }, wrongName, Token))).Message);
        }

        static PendingFileRow RunRowOf(RunChunk chunk, ExportRunRow run, OutputKind kind) => new(7, 3, PendingFileRole.Data, $"{run.TableName}/{chunk.FileName}", run.TableName, kind, null, run.PositionTag, run.PositionTag, run.RunNumber,
            kind == OutputKind.Snapshot ? null : chunk.ChunkNumber, kind == OutputKind.Snapshot ? chunk.ChunkNumber : null, chunk.Built.KeyFrom, chunk.Built.KeyTo, chunk.Bounds.ToJson(), chunk.Built.RowCount, chunk.Built.SizeBytes, "0", "0", PendingFileState.Recorded);

        [Fact]
        public async Task ARunsRecordedChunk_IsBuiltAgainFromItsBounds_UnderItsOwnName_AndOnlyAsItsRowHasIt()
        {
            var tables = new InMemoryAdapterTables();
            for (var id = 1; id <= 4; id++)
            {
                tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, 7_700_000_001, new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc).AddHours(id), ReadPlanScenario.Stamp));
                tables.Add("Devices2", TableDeclarations.Devices2.Columns.ToDictionary(column => column.Name, column => column.Name == "id" ? (object)(long)(10 + id) : null));
            }
            var reader = new FakeAdapterRowReader(tables);
            var built = new RecordingWriterFactory(100);
            var runs = new RunChunkWriter(reader, built, new RowSizeEstimates(), CycleWorld.Identity.SourceEngine);
            // Three rows to a chunk.
            var settings = new StreamFileSettings(CycleWorld.Identity.PublisherVersion, CycleWorld.Identity.AdapterDatabaseVersion, CycleWorld.Identity.SourceEngine, CycleWorld.Identity.SourceName, 20261022120000, "fedcba987654", "built", 250);
            var registered = new DateTime(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc);
            var export = new ExportRunRow("LogRecords2", 4, RunKind.Export, RunReasons.FirstStart, null, 20261022120000, 45, null, null, null, null, null, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, 1, 0, RunState.Registered, registered, null);
            var snapshot = new ExportRunRow("Devices2", 2, RunKind.Snapshot, RunReasons.FirstStart, null, 20261022120000, 46, null, null, null, null, null, null, null, 1, 0, RunState.Registered, registered, null);
            // Three hour slices, from the second row's key through the third's: a chunk each.
            var repair = new ExportRunRow("LogRecords2", 6, RunKind.Repair, RunReasons.PurgeSummary, null, 20261022120000, 47, null, new DateTime(2025, 1, 2, 1, 0, 0, DateTimeKind.Utc), new DateTime(2025, 1, 2, 3, 0, 0, DateTimeKind.Utc),
                ReadPlanScenario.Stamp, ReadPlanScenario.Stamp, null, null, 1, 0, RunState.Registered, registered, null);
            var recorded = new List<(PendingFileRow Row, RunChunk Chunk)>();
            foreach (var (run, table, kind, boundaries) in new (ExportRunRow, TableDeclaration, OutputKind, IReadOnlyList<DateTime>)[]
            {
                (export, Table, OutputKind.Export, [new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc)]),
                (snapshot, TableDeclarations.Devices2, OutputKind.Snapshot, []),
                (repair, Table, OutputKind.Repair, []),
            })
            {
                using var reading = runs.Start(settings, table, run, boundaries);
                for (var page = 0; reading.IsDone == false; page++)
                {
                    Assert.True(page < 1_000, $"Run {run.RunNumber} hasn't ended after {page} pages.");
                    await reading.ReadPageAsync(10, Token);
                }
                reading.Close();
                recorded.AddRange(reading.Chunks.Select(chunk => (RunRowOf(chunk, run, kind), chunk)));
            }
            Assert.Equal([3L, 1L, 3L, 1L, 1L, 1L, 1L], recorded.Select(file => file.Row.RecordCount));
            Assert.All(recorded.Skip(4), file => Assert.Contains("_repair_000006_", file.Chunk.FileName));

            var rebuiltWriters = new RecordingWriterFactory(100);
            var rebuilder = new StreamFileRebuilder(new StreamFileWriter(reader, rebuiltWriters, new RowSizeEstimates()), new RunChunkWriter(reader, rebuiltWriters, new RowSizeEstimates(), CycleWorld.Identity.SourceEngine), CycleWorld.Identity);
            foreach (var (row, chunk) in recorded)
            {
                var localPath = Path.Combine(root, "work", "cycle-3", chunk.FileName);
                var rebuilt = await rebuilder.RebuildAsync(Cycle, row, localPath, Token);
                var original = built.Created.Single(writer => Path.GetFileName(writer.Path) == chunk.FileName);
                var writer = rebuiltWriters.Created[^1];
                Assert.Equal(Path.GetFullPath(localPath), Path.GetFullPath(writer.Path));
                Assert.Equal(original.Rows, writer.Rows);
                Assert.Equal(original.Identity, writer.Identity);
                Assert.Equal(row.RecordCount, rebuilt.RowCount);
            }

            // A row the bounds aren't for, or one without its numbers, is refused; another chunk's number builds another
            // name.
            var (first, firstChunk) = recorded[0];
            var path = Path.Combine(root, "work", "cycle-3", firstChunk.FileName);
            foreach (var other in new[] { first with { RunNumber = 5 }, first with { TableName = "StatusData2" }, first with { Kind = OutputKind.Snapshot, ChunkNumber = null, PartNumber = 1 } })
            {
                Assert.Contains("not the file's", (await Assert.ThrowsAsync<InvalidDataException>(() => rebuilder.RebuildAsync(Cycle, other, path, Token))).Message);
            }
            Assert.Contains("has no chunk or part number", (await Assert.ThrowsAsync<InvalidDataException>(() => rebuilder.RebuildAsync(Cycle, first with { ChunkNumber = null, PartNumber = 1 }, path, Token))).Message);
            Assert.Contains("has no tag", (await Assert.ThrowsAsync<InvalidDataException>(() => rebuilder.RebuildAsync(Cycle, first with { PositionFirst = null }, path, Token))).Message);
            Assert.Contains("not the file its row records", (await Assert.ThrowsAsync<InvalidOperationException>(() => rebuilder.RebuildAsync(Cycle, first with { ChunkNumber = 2 }, path, Token))).Message);
        }
    }
}
