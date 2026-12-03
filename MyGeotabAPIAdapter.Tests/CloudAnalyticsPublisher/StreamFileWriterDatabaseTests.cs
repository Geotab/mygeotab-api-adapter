using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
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
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Class A's stream files on each engine: the read scenario's three batches as one group, read through the real
    /// reader and written by the real writer with a small target, so the file is cut into parts. Read back through
    /// DuckDB, the parts hold the batches' rows, each once, in the read order, every one at the group's position; and
    /// each part rebuilt from its parsed bounds holds the same rows. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class StreamFileWriterDatabaseTests : IDisposable
    {
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;
        static readonly GcapStream Stream = GcapStreamCatalog.GetByTableName("LogRecords2");
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-stream-file-tests", Guid.NewGuid().ToString("N"));

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public StreamFileWriterDatabaseTests()
        {
            Directory.CreateDirectory(Path.Combine(directory, "built"));
            Directory.CreateDirectory(Path.Combine(directory, "rebuilt"));
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static List<(long Id, long Position)> ReadBack(string path) =>
            ParquetReadBack.Query($"SELECT id, _publisher_position FROM read_parquet({ParquetReadBack.Literal(path)}, file_row_number = true) ORDER BY file_row_number")
                .Select(row => ((long)row[0], (long)row[1]))
                .ToList();

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AGroupWrittenInParts_HoldsItsRowsOnce_AndEachPartRebuildsWithTheSameRows(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var (rows, entries, batchRows) = ReadPlanScenario.Build(Device, FirstRowId);
            try
            {
                var tables = await SeedAsync(admin, provider, rows);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var writer = new StreamFileWriter(reader, new ParquetTableWriterFactory(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default)), new RowSizeEstimates());
                var settings = new StreamFileSettings("5.3.0.0", "5.3.0.0", GcapDatabaseTestSupport.ProviderType(provider), "fleet_db", 20261022120000, "fedcba987654", Path.Combine(directory, "built"), 1_000);
                var result = await writer.WriteAsync(settings, Table, Stream, [new EntryGroup(entries)], Token);

                Assert.True(result.Files.Count > 2, $"{result.Files.Count} part(s).");
                Assert.Equal(Enumerable.Range(1, result.Files.Count), result.Files.Select(file => file.Part));
                Assert.Empty(result.Shortfalls);
                var readOrder = ReadPlanner.PlanInsertOnlyFeed(Table, Stream, entries).Statements.SelectMany(tables.Read).Select(row => (long)row["id"]).ToList();
                Assert.Equal(batchRows.Order(), readOrder.Order());
                var parts = result.Files.Select(file => ReadBack(file.Built.Path)).ToList();
                Assert.Equal(readOrder, parts.SelectMany(part => part.Select(row => row.Id)));
                Assert.All(parts.SelectMany(part => part), row => Assert.Equal(entries[^1].Id, row.Position));
                Assert.Equal(result.Files.Select(file => file.Built.RowCount), parts.Select(part => (long)part.Count));

                // The rows, not the bytes: a rebuild's checksums go into its row before it's written, so the same rows in
                // other bytes would still publish correctly.
                foreach (var file in result.Files)
                {
                    var rebuilt = await writer.RebuildAsync(settings with { LocalDirectory = Path.Combine(directory, "rebuilt") }, Table, Stream, StreamReadBounds.Parse(file.Bounds.ToJson()), Token);
                    Assert.Equal(file.FileName, rebuilt.FileName);
                    Assert.Equal(ReadBack(file.Built.Path), ReadBack(rebuilt.Built.Path));
                }
            }
            finally
            {
                await CleanUpAsync(admin, provider);
            }
        }
    }
}
