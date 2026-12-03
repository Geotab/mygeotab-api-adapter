using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Data;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The writer's boundary values beyond those of <see cref="ParquetSharpFileBuilderTests"/> and
    /// <see cref="ParquetTableWriterTests"/>: the adapter's sentinel dates and the representable extremes in a table's
    /// timestamps and partition key, and the longest text and bytes, larger than a chunk, a page and the statistics'
    /// limit, each read back whole.
    /// </summary>
    public sealed class OutputBoundaryValuesTests : IDisposable
    {
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public OutputBoundaryValuesTests()
        {
            Directory.CreateDirectory(directory);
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

        static readonly OutputFileIdentity Identity = new("5.2.0.0", "5.3.0.0", DataAccessProviderType.SQLServer, "fleet_one", 20261021160000, "a1b2c3d4e5f6", OutputKind.Snapshot, 9, 9, 9);

        [Fact]
        public void SentinelDatesAndTheExtremes_AreWrittenExactly_AndBoundTheKeyRange()
        {
            DateTime[] dates =
            [
                new DateTime(1912, 6, 23),
                new DateTime(2099, 12, 31),
                new DateTime(1900, 1, 1),
                new DateTime(2100, 1, 1),
                DateTime.MinValue,
                DateTime.MaxValue,
                DateTime.UnixEpoch,
            ];
            var table = new DataTable();
            foreach (var column in TableDeclarations.LogRecords2.Columns)
            {
                table.Columns.Add(column.Name, column.Type switch { ParquetType.Int64 => typeof(long), ParquetType.String => typeof(string), ParquetType.Double => typeof(double), ParquetType.Float => typeof(float), _ => typeof(DateTime) });
            }
            for (var row = 0; row < dates.Length; row++)
            {
                table.Rows.Add(-1L - row, "s" + row, dates[row], -1L, -90.0, 180.0, 0f, dates[dates.Length - 1 - row]);
            }
            var path = Path.Combine(directory, "sentinels.parquet");
            BuiltFile built;
            using (var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, TableDeclarations.LogRecords2, Identity))
            using (var reader = table.CreateDataReader())
            {
                while (reader.Read())
                {
                    writer.Append(reader, 9);
                }
                built = writer.Close();
            }
            var read = ParquetReadBack.Query($"SELECT id, epoch_us(\"DateTime\"), epoch_us(RecordCreationTimeUtc) FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(dates.Select((date, row) => new object[] { -1L - row, ParquetReadBack.Microseconds(date), ParquetReadBack.Microseconds(dates[dates.Length - 1 - row]) }), read);
            Assert.Equal(ParquetReadBack.Microseconds(DateTime.MinValue), ParquetReadBack.Microseconds(built.KeyFrom.Value));
            Assert.Equal(ParquetReadBack.Microseconds(DateTime.MaxValue), ParquetReadBack.Microseconds(built.KeyTo.Value));
            Assert.Equal(new[] { (dates.Min(ParquetReadBack.Microseconds), dates.Max(ParquetReadBack.Microseconds)) }, ParquetReadBack.TimestampStatistics(path, "DateTime"));
        }

        [Fact]
        public void TheLongestTextAndBytes_AreWrittenWhole()
        {
            const int Size = 16 * 1024 * 1024;
            var random = new Random(39357);
            var bytes = new byte[Size];
            random.NextBytes(bytes);
            // Two-byte and three-byte UTF-8 characters among ASCII, as long text in nvarchar(max) or text could hold.
            var text = string.Create(Size, random, (span, generator) =>
            {
                for (var index = 0; index < span.Length; index++)
                {
                    span[index] = (index % 7) switch { 0 => '\u00e9', 1 => '\u65e5', _ => (char)generator.Next('a', 'z' + 1) };
                }
            });
            var declaration = TableDeclarations.Zones2 with { Columns = [new("id", ParquetType.Int64), new("Points", ParquetType.String), new("Blob", ParquetType.Bytes)] };
            var table = new DataTable();
            table.Columns.Add("id", typeof(long));
            table.Columns.Add("Points", typeof(string));
            table.Columns.Add("Blob", typeof(byte[]));
            table.Rows.Add(1L, text, bytes);
            table.Rows.Add(2L, "short", new byte[] { 1 });
            var path = Path.Combine(directory, "longest.parquet");
            using (var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, declaration, Identity))
            using (var reader = table.CreateDataReader())
            {
                while (reader.Read())
                {
                    writer.Append(reader, 9);
                }
                Assert.True(writer.EstimatedBytes > 2L * Size);
                Assert.Equal(2, writer.Close().RowCount);
            }
            var read = ParquetReadBack.Query($"SELECT id, Points, Blob FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(2, read.Count);
            Assert.Equal(text, (string)read[0][1]);
            Assert.Equal(bytes, (byte[])read[0][2]);
            Assert.Equal(new object[] { 2L, "short", new byte[] { 1 } }, read[1]);
        }
    }
}
