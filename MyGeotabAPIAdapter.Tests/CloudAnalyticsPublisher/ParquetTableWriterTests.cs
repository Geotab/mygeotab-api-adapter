using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The data-file writer over readers built from data tables: LogRecords2's values and the publisher's four columns,
    /// the schema's repetition, the footer, the partition key's range, the bind's refusals, the positions a file takes,
    /// the identity's checks, and every CLR type each engine returns for a declared type, read back through DuckDB.
    /// </summary>
    public sealed class ParquetTableWriterTests : IDisposable
    {
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public ParquetTableWriterTests()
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

        string NewPath(string name = "file") => Path.Combine(directory, name + ".parquet");

        static OutputFileIdentity StreamIdentity(long first = 100, long last = 200) =>
            new("5.2.0.0", "5.3.0.0", DataAccessProviderType.PostgreSQL, "fleet_one", 20261021120000, "0123456789ab", OutputKind.Stream, first, last, null);

        static OutputFileIdentity ExportIdentity(long tag = 500, int run = 3) =>
            new("5.2.0.0", "5.3.0.0", DataAccessProviderType.SQLServer, "fleet_two", 20261021130000, "abcdef012345", OutputKind.Export, tag, tag, run);

        static ParquetTableWriter Writer(string path, TableDeclaration declaration, OutputFileIdentity identity) =>
            new(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, declaration, identity);

        static DataTable LogRecords2Table()
        {
            var table = new DataTable();
            table.Columns.Add("id", typeof(long));
            table.Columns.Add("GeotabId", typeof(string));
            table.Columns.Add("DateTime", typeof(DateTime));
            table.Columns.Add("DeviceId", typeof(long));
            table.Columns.Add("Latitude", typeof(double));
            table.Columns.Add("Longitude", typeof(double));
            table.Columns.Add("Speed", typeof(float));
            table.Columns.Add("RecordCreationTimeUtc", typeof(DateTime));
            return table;
        }

        static BuiltFile WriteAll(ParquetTableWriter writer, DataTable table, params long[] positions)
        {
            using var reader = table.CreateDataReader();
            var row = 0;
            while (reader.Read())
            {
                writer.Append(reader, positions[row++]);
            }
            return writer.Close();
        }

        [Fact]
        public void LogRecords2_ValuesAndThePublishersColumnsRoundTrip()
        {
            var path = NewPath();
            var table = LogRecords2Table();
            table.Rows.Add(1L, "b1", new DateTime(2025, 3, 15, 12, 34, 56).AddTicks(1_234_567), 7L, 43.6532, -79.3832, 12.5f, new DateTime(2025, 3, 15, 12, 35, 0).AddTicks(1));
            table.Rows.Add(-5L, "", new DateTime(2024, 1, 1), 7L, double.NaN, DBNull.Value, float.NaN, DateTime.MinValue);
            table.Rows.Add(3L, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
            BuiltFile built;
            using (var writer = Writer(path, TableDeclarations.LogRecords2, StreamIdentity()))
            {
                built = WriteAll(writer, table, 150, 200, 100);
            }
            Assert.Equal(3, built.RowCount);
            var read = ParquetReadBack.Query($"SELECT id, GeotabId, epoch_us(\"DateTime\"), DeviceId, Latitude, Longitude, Speed, epoch_us(RecordCreationTimeUtc), _publisher_generation, _publisher_position, _publisher_kind, _publisher_source FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(new object[] { 1L, "b1", ParquetReadBack.Microseconds((DateTime)table.Rows[0][2]), 7L, 43.6532, -79.3832, 12.5f, ParquetReadBack.Microseconds((DateTime)table.Rows[0][7]), 20261021120000L, 150L, "stream", "fleet_one" }, read[0]);
            Assert.Equal(new object[] { -5L, "", ParquetReadBack.Microseconds(new DateTime(2024, 1, 1)), 7L }, read[1][..4]);
            Assert.True(double.IsNaN((double)read[1][4]));
            Assert.Null(read[1][5]);
            Assert.True(float.IsNaN((float)read[1][6]));
            Assert.Equal(new object[] { ParquetReadBack.Microseconds(DateTime.MinValue), 20261021120000L, 200L, "stream", "fleet_one" }, read[1][7..]);
            Assert.Equal(new object[] { 3L, null, null, null, null, null, null, null, 20261021120000L, 100L, "stream", "fleet_one" }, read[2]);
        }

        [Fact]
        public void Schema_TheAdaptersColumnsAreOptionalAndThePublishersRequired()
        {
            var path = NewPath();
            using (var writer = Writer(path, TableDeclarations.LogRecords2, StreamIdentity()))
            {
                writer.Close();
            }
            var schema = ParquetReadBack.Schema(path);
            Assert.Equal(TableDeclarations.LogRecords2.Columns.Select(column => column.Name).Concat([PublisherColumns.Generation, PublisherColumns.Position, PublisherColumns.Kind, PublisherColumns.Source]), schema.Select(column => column.Name));
            Assert.All(schema.Take(8), column => Assert.Equal("OPTIONAL", column.Repetition));
            Assert.All(schema.Skip(8), column => Assert.Equal("REQUIRED", column.Repetition));
            Assert.Equal(new[] { "INT64", "INT64", "BYTE_ARRAY", "BYTE_ARRAY" }, schema.Skip(8).Select(column => column.Type));
            Assert.Equal(new[] { null, null, "UTF8", "UTF8" }, schema.Skip(8).Select(column => column.ConvertedType));
        }

        [Fact]
        public void Footer_IdentifiesAStreamFileAndARunsFile()
        {
            var stream = NewPath("stream");
            using (var writer = Writer(stream, TableDeclarations.LogRecords2, StreamIdentity()))
            {
                writer.Close();
            }
            Assert.Equal(new Dictionary<string, string>
            {
                ["publisher.version"] = "5.2.0.0",
                ["publisher.layout_version"] = "1",
                ["adapter.database_version"] = "5.3.0.0",
                ["source.engine"] = "PostgreSQL",
                ["source.name"] = "fleet_one",
                ["table"] = "LogRecords2",
                ["table.schema_version"] = "1",
                ["kind"] = "stream",
                ["generation"] = "20261021120000",
                ["generation_token"] = "0123456789ab",
                ["position_first"] = "100",
                ["position_last"] = "200",
            }, ParquetReadBack.Footer(stream));
            var export = NewPath("export");
            using (var writer = Writer(export, TableDeclarations.LogRecords2, ExportIdentity()))
            {
                writer.Close();
            }
            var footer = ParquetReadBack.Footer(export);
            Assert.Equal("SQLServer", footer["source.engine"]);
            Assert.Equal("export", footer["kind"]);
            Assert.Equal(("500", "500", "3"), (footer["position_first"], footer["position_last"], footer["run"]));
            Assert.Equal(13, footer.Count);
        }

        [Fact]
        public void KeyRange_IsThePartitionKeysFlooredMinimumAndMaximumInUtc()
        {
            var table = LogRecords2Table();
            table.Rows.Add(1L, "a", new DateTime(2025, 1, 2, 3, 4, 5).AddTicks(9), 7L, 0.0, 0.0, 0f, new DateTime(2030, 1, 1));
            table.Rows.Add(2L, "b", new DateTime(2024, 12, 31, 23, 59, 59).AddTicks(9_999_999), 7L, 0.0, 0.0, 0f, new DateTime(1990, 1, 1));
            table.Rows.Add(3L, "c", DBNull.Value, 7L, 0.0, 0.0, 0f, DBNull.Value);
            table.Rows.Add(4L, "d", new DateTime(2025, 6, 1), 7L, 0.0, 0.0, 0f, new DateTime(2000, 1, 1));
            BuiltFile built;
            using (var writer = Writer(NewPath(), TableDeclarations.LogRecords2, StreamIdentity()))
            {
                built = WriteAll(writer, table, 100, 100, 100, 100);
            }
            Assert.Equal(new DateTime(2024, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_990), built.KeyFrom);
            Assert.Equal(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), built.KeyTo);
            Assert.Equal(DateTimeKind.Utc, built.KeyFrom.Value.Kind);
            using (var writer = Writer(NewPath("unpartitioned"), TableDeclarations.LogRecords2 with { PartitionKey = null }, StreamIdentity()))
            {
                built = WriteAll(writer, table, 100, 100, 100, 100);
            }
            Assert.Null(built.KeyFrom);
            Assert.Null(built.KeyTo);
        }

        public static TheoryData<string, Func<DataTable, DataTable>> MisshapenReads => new()
        {
            { "position 1", table => { table.Columns["GeotabId"].SetOrdinal(0); return table; } },
            { "returned Id at position 1", table => { table.Columns["id"].ColumnName = "Id"; return table; } },
            { "returned 7 columns", table => { table.Columns.Remove("RecordCreationTimeUtc"); return table; } },
            { "Speed as System.Double", table => { table.Columns.Remove("Speed"); table.Columns.Add("Speed", typeof(double)).SetOrdinal(6); table.Columns["RecordCreationTimeUtc"].SetOrdinal(7); return table; } },
        };

        [Theory]
        [MemberData(nameof(MisshapenReads))]
        public void Bind_RefusesAReadNotShapedLikeTheDeclaration(string expected, Func<DataTable, DataTable> reshape)
        {
            var path = NewPath();
            var table = reshape(LogRecords2Table());
            table.Rows.Add(table.Columns.Cast<DataColumn>().Select(column => (object)DBNull.Value).ToArray());
            using (var writer = Writer(path, TableDeclarations.LogRecords2, StreamIdentity()))
            using (var reader = table.CreateDataReader())
            {
                Assert.True(reader.Read());
                Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => writer.Append(reader, 100)).Message);
            }
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void Append_RefusesAPositionOutsideTheFile()
        {
            var table = LogRecords2Table();
            table.Rows.Add(1L, "a", new DateTime(2025, 1, 1), 7L, 0.0, 0.0, 0f, new DateTime(2025, 1, 1));
            using (var writer = Writer(NewPath("stream"), TableDeclarations.LogRecords2, StreamIdentity(100, 200)))
            using (var reader = table.CreateDataReader())
            {
                Assert.True(reader.Read());
                Assert.Throws<ArgumentOutOfRangeException>(() => writer.Append(reader, 99));
                Assert.Throws<ArgumentOutOfRangeException>(() => writer.Append(reader, 201));
                writer.Append(reader, 100);
                writer.Append(reader, 200);
                Assert.Equal(2, writer.Close().RowCount);
            }
            using (var writer = Writer(NewPath("export"), TableDeclarations.LogRecords2, ExportIdentity(tag: 500)))
            using (var reader = table.CreateDataReader())
            {
                Assert.True(reader.Read());
                Assert.Throws<ArgumentOutOfRangeException>(() => writer.Append(reader, 499));
                Assert.Throws<ArgumentOutOfRangeException>(() => writer.Append(reader, 501));
                writer.Append(reader, 500);
                Assert.Equal(1, writer.Close().RowCount);
            }
        }

        public static TheoryData<string, OutputFileIdentity> InvalidIdentities => new()
        {
            { "generation token", StreamIdentity() with { GenerationToken = "0123456789AB" } },
            { "generation token", StreamIdentity() with { GenerationToken = "0123456789a" } },
            { "generation must be at least 1", StreamIdentity() with { Generation = 0 } },
            { "stream file has no run", StreamIdentity() with { Run = 1 } },
            { "from 1 up", StreamIdentity(0, 5) },
            { "from 1 up", StreamIdentity(10, 9) },
            { "run number must be at least 1", ExportIdentity() with { Run = null } },
            { "run number must be at least 1", ExportIdentity(run: 0) },
            { "one position tag", ExportIdentity() with { PositionLast = 501 } },
            { "one position tag", ExportIdentity(tag: -1) },
            { "must not be empty", StreamIdentity() with { SourceName = " " } },
            { "not supported", StreamIdentity() with { SourceEngine = (DataAccessProviderType)99 } },
        };

        [Theory]
        [MemberData(nameof(InvalidIdentities))]
        public void Identity_ACheckedValueOutOfShapeIsRefusedBeforeAnyFileExists(string expected, OutputFileIdentity identity)
        {
            var path = NewPath();
            Assert.Contains(expected, Assert.Throws<ArgumentException>(() => Writer(path, TableDeclarations.LogRecords2, identity)).Message);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void Identity_RunsCarryTheirTagIncludingZero()
        {
            ExportIdentity(tag: 0, run: 1).Validate();
            (ExportIdentity(tag: 2, run: 2) with { Kind = OutputKind.Snapshot }).Validate();
            (ExportIdentity(tag: 10, run: 1) with { Kind = OutputKind.Repair }).Validate();
            StreamIdentity(1, 1).Validate();
        }

        static readonly TableDeclaration EveryConversion = TableDeclarations.LogRecords2 with
        {
            PartitionKey = null,
            Columns =
            [
                new("i64", ParquetType.Int64), new("i32_int", ParquetType.Int32), new("i32_short", ParquetType.Int32), new("i32_byte", ParquetType.Int32),
                new("i16_short", ParquetType.Int16), new("i16_byte", ParquetType.Int16), new("b", ParquetType.Boolean), new("d", ParquetType.Double),
                new("f", ParquetType.Float), new("s", ParquetType.String), new("u", ParquetType.Uuid), new("bytes", ParquetType.Bytes), new("t", ParquetType.Timestamp),
            ]
        };

        [Fact]
        public void Conversion_AcceptsEveryClrTypeAnEngineReturnsForADeclaredType()
        {
            var path = NewPath();
            var table = new DataTable();
            foreach (var (name, type) in new[] { ("i64", typeof(long)), ("i32_int", typeof(int)), ("i32_short", typeof(short)), ("i32_byte", typeof(byte)), ("i16_short", typeof(short)), ("i16_byte", typeof(byte)), ("b", typeof(bool)), ("d", typeof(double)), ("f", typeof(float)), ("s", typeof(string)), ("u", typeof(Guid)), ("bytes", typeof(byte[])), ("t", typeof(DateTime)) })
            {
                table.Columns.Add(name, type);
            }
            table.Rows.Add(-9L, int.MinValue, short.MinValue, byte.MaxValue, short.MaxValue, (byte)0, true, 1.5, 2.5f, "x", new Guid("A1B2C3D4-0000-0000-0000-00000000000F"), new byte[] { 1, 2 }, new DateTime(2025, 1, 1).AddTicks(1));
            table.Rows.Add(table.Columns.Cast<DataColumn>().Select(column => (object)DBNull.Value).ToArray());
            using (var writer = Writer(path, EveryConversion, StreamIdentity()))
            {
                WriteAll(writer, table, 100, 101);
            }
            var read = ParquetReadBack.Query($"SELECT i64, i32_int, i32_short, i32_byte, i16_short, i16_byte, b, d, f, s, u, bytes, epoch_us(t) FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(new object[] { -9L, int.MinValue, (int)short.MinValue, 255, short.MaxValue, (short)0, true, 1.5, 2.5f, "x", "a1b2c3d4-0000-0000-0000-00000000000f", new byte[] { 1, 2 }, ParquetReadBack.Microseconds(new DateTime(2025, 1, 1)) }, read[0]);
            Assert.All(read[1], Assert.Null);
        }

        public static TheoryData<ParquetType, Type, object> RefusedConversions => new()
        {
            { ParquetType.Int64, typeof(int), 1 },
            { ParquetType.Int32, typeof(long), 1L },
            { ParquetType.Int16, typeof(int), 1 },
            { ParquetType.Boolean, typeof(byte), (byte)1 },
            { ParquetType.Double, typeof(float), 1f },
            { ParquetType.Float, typeof(double), 1.0 },
            { ParquetType.String, typeof(Guid), Guid.Empty },
            { ParquetType.Uuid, typeof(string), "00000000-0000-0000-0000-000000000000" },
            { ParquetType.Bytes, typeof(string), "x" },
            { ParquetType.Timestamp, typeof(DateTimeOffset), DateTimeOffset.UnixEpoch },
        };

        [Theory]
        [MemberData(nameof(RefusedConversions))]
        public void Conversion_RefusesAnyOtherClrType(ParquetType declared, Type clrType, object value)
        {
            var path = NewPath();
            var table = new DataTable();
            table.Columns.Add("c", clrType);
            table.Rows.Add(value);
            using (var writer = Writer(path, TableDeclarations.LogRecords2 with { PartitionKey = null, Columns = [new("c", declared)] }, StreamIdentity()))
            using (var reader = table.CreateDataReader())
            {
                Assert.True(reader.Read());
                Assert.Contains("doesn't accept", Assert.Throws<InvalidOperationException>(() => writer.Append(reader, 100)).Message);
            }
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void Dispose_BeforeClose_DeletesTheFile()
        {
            var path = NewPath();
            var table = LogRecords2Table();
            table.Rows.Add(1L, "a", new DateTime(2025, 1, 1), 7L, 0.0, 0.0, 0f, new DateTime(2025, 1, 1));
            using (var writer = Writer(path, TableDeclarations.LogRecords2, StreamIdentity()))
            using (var reader = table.CreateDataReader())
            {
                Assert.True(reader.Read());
                writer.Append(reader, 100);
                Assert.Equal(1, writer.RowCount);
                Assert.True(writer.EstimatedBytes > 0);
            }
            Assert.False(File.Exists(path));
        }
    }
}
