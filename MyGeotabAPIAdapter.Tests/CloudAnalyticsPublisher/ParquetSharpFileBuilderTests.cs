using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using ParquetSharp;
using ParquetSharp.Schema;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The ParquetSharp builder's files, read back through DuckDB: each type's node and repetition as declared, values and
    /// nulls, unpaired surrogates written as U+FFFD and warned of, timestamps floored to whole microseconds on both sides of 1970, statistics equal to the data, the settings,
    /// the row-group and chunk caps, the size estimate, Close's order (footer, flush to disk, then the measures), and an
    /// abandoned file deleted.
    /// </summary>
    public sealed class ParquetSharpFileBuilderTests : IDisposable
    {
        static readonly Dictionary<string, string> NoFooter = [];
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public ParquetSharpFileBuilderTests()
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

        static ParquetSharpFileBuilder Builder(string path, IReadOnlyList<OutputColumn> columns, ParquetWriterOptions options = null, Action<string> flushToDisk = null)
        {
            return new ParquetSharpFileBuilder(path, columns, NoFooter, options ?? ParquetWriterOptions.Default, flushToDisk);
        }

        static readonly ParquetType[] AllTypes = Enum.GetValues<ParquetType>();

        static OutputColumn[] OneOfEachType(bool required) => AllTypes.Select(type => new OutputColumn((required ? "r_" : "o_") + type, type, required)).ToArray();

        static void SetTypical(IParquetFileBuilder builder, int column, ParquetType type, int seed)
        {
            switch (type)
            {
                case ParquetType.Int64: builder.SetInt64(column, seed); break;
                case ParquetType.Int32: builder.SetInt32(column, seed); break;
                case ParquetType.Int16: builder.SetInt16(column, (short)seed); break;
                case ParquetType.Boolean: builder.SetBoolean(column, seed % 2 == 0); break;
                case ParquetType.Double: builder.SetDouble(column, seed + 0.5); break;
                case ParquetType.Float: builder.SetFloat(column, seed + 0.25f); break;
                case ParquetType.String: builder.SetString(column, "s" + seed); break;
                case ParquetType.Uuid: builder.SetString(column, new Guid(seed, 0, 0, new byte[8]).ToString("D")); break;
                case ParquetType.Bytes: builder.SetBytes(column, [(byte)seed]); break;
                case ParquetType.Timestamp: builder.SetTimestamp(column, new DateTime(2025, 1, 1).AddSeconds(seed)); break;
                default: throw new NotSupportedException(type.ToString());
            }
        }

        [Fact]
        public void Schema_DeclaresEachTypesNodeAndRepetition()
        {
            var path = NewPath();
            var columns = OneOfEachType(required: false).Concat(OneOfEachType(required: true)).ToArray();
            using (var builder = Builder(path, columns))
            {
                for (var column = 0; column < columns.Length; column++)
                {
                    if (columns[column].Required)
                    {
                        SetTypical(builder, column, columns[column].Type, 1);
                    }
                    else
                    {
                        builder.SetNull(column);
                    }
                }
                builder.EndRow();
                builder.Close();
            }
            var schema = ParquetReadBack.Schema(path);
            Assert.Equal(columns.Select(column => column.Name), schema.Select(column => column.Name));
            foreach (var (declared, written) in columns.Zip(schema))
            {
                Assert.Equal(declared.Required ? "REQUIRED" : "OPTIONAL", written.Repetition);
                var (physical, converted) = declared.Type switch
                {
                    ParquetType.Int64 => ("INT64", null),
                    ParquetType.Int32 => ("INT32", null),
                    ParquetType.Int16 => ("INT32", "INT_16"),
                    ParquetType.Boolean => ("BOOLEAN", null),
                    ParquetType.Double => ("DOUBLE", null),
                    ParquetType.Float => ("FLOAT", null),
                    ParquetType.String or ParquetType.Uuid => ("BYTE_ARRAY", "UTF8"),
                    ParquetType.Bytes => ("BYTE_ARRAY", null),
                    ParquetType.Timestamp => ("INT64", "TIMESTAMP_MICROS"),
                    _ => throw new NotSupportedException(declared.Type.ToString())
                };
                Assert.Equal(physical, written.Type);
                Assert.Equal(converted, written.ConvertedType);
                switch (declared.Type)
                {
                    case ParquetType.Int16:
                        Assert.StartsWith("IntType(", written.LogicalType);
                        Assert.Contains("isSigned=1", written.LogicalType);
                        break;
                    case ParquetType.String or ParquetType.Uuid:
                        Assert.Equal("StringType()", written.LogicalType);
                        break;
                    case ParquetType.Timestamp:
                        Assert.Contains("isAdjustedToUTC=1", written.LogicalType);
                        Assert.Contains("MICROS=MicroSeconds()", written.LogicalType);
                        break;
                    default:
                        Assert.Null(written.LogicalType);
                        break;
                }
            }
        }

        [Fact]
        public void Values_RoundTripWithNullsAndBounds()
        {
            var path = NewPath();
            var columns = OneOfEachType(required: false);
            var guid = Guid.NewGuid().ToString("D");
            using (var builder = Builder(path, columns))
            {
                object[][] rows =
                [
                    [long.MinValue, int.MinValue, short.MinValue, true, double.NaN, float.PositiveInfinity, "", "00000000-0000-0000-0000-000000000000", Array.Empty<byte>(), DateTime.MinValue],
                    [null, null, null, null, null, null, null, null, null, null],
                    [long.MaxValue, int.MaxValue, short.MaxValue, false, double.NegativeInfinity, float.NaN, "\u00e9\u2713\u65e5\u672c\u0001", guid, new byte[] { 0, 255, 7 }, DateTime.MaxValue],
                ];
                foreach (var row in rows)
                {
                    for (var column = 0; column < columns.Length; column++)
                    {
                        switch (row[column])
                        {
                            case null: builder.SetNull(column); break;
                            case long value: builder.SetInt64(column, value); break;
                            case int value: builder.SetInt32(column, value); break;
                            case short value: builder.SetInt16(column, value); break;
                            case bool value: builder.SetBoolean(column, value); break;
                            case double value: builder.SetDouble(column, value); break;
                            case float value: builder.SetFloat(column, value); break;
                            case string value: builder.SetString(column, value); break;
                            case byte[] value: builder.SetBytes(column, value); break;
                            case DateTime value: builder.SetTimestamp(column, value); break;
                        }
                    }
                    builder.EndRow();
                }
                Assert.Equal(3, builder.Close().RowCount);
            }
            var read = ParquetReadBack.Query($"SELECT o_Int64, o_Int32, o_Int16, o_Boolean, o_Double, o_Float, o_String, o_Uuid, o_Bytes, epoch_us(o_Timestamp) FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(3, read.Count);
            Assert.Equal(new object[] { long.MinValue, int.MinValue, short.MinValue, true }, read[0][..4]);
            Assert.True(double.IsNaN((double)read[0][4]));
            Assert.Equal(float.PositiveInfinity, read[0][5]);
            Assert.Equal(new object[] { "", "00000000-0000-0000-0000-000000000000", Array.Empty<byte>(), ParquetReadBack.Microseconds(DateTime.MinValue) }, read[0][6..]);
            Assert.All(read[1], Assert.Null);
            Assert.Equal(new object[] { long.MaxValue, int.MaxValue, short.MaxValue, false, double.NegativeInfinity }, read[2][..5]);
            Assert.True(float.IsNaN((float)read[2][5]));
            Assert.Equal(new object[] { "\u00e9\u2713\u65e5\u672c\u0001", guid, new byte[] { 0, 255, 7 }, ParquetReadBack.Microseconds(DateTime.MaxValue) }, read[2][6..]);
        }

        [Fact]
        public void UnpairedSurrogates_AreWrittenAsTheReplacementCharacter_AndAValidPairRoundTrips()
        {
            var path = NewPath();
            string[] values = ["a\ud800b", "\udc00", "\udc00\ud800", "\ud83d\ude00"];
            using (var builder = Builder(path, [new OutputColumn("s", ParquetType.String, true)]))
            {
                foreach (var value in values)
                {
                    builder.SetString(0, value);
                    builder.EndRow();
                }
                builder.Close();
            }
            var read = ParquetReadBack.Query($"SELECT s FROM read_parquet({ParquetReadBack.Literal(path)})").Select(row => (string)row[0]);
            Assert.Equal(["a\ufffdb", "\ufffd", "\ufffd\ufffd", "\ud83d\ude00"], read);
        }

        [Fact]
        public void UnpairedSurrogates_AreWarnedOfOncePerColumnWithTheirCount_AndNothingElseIs()
        {
            using var capture = new LogLineCapture(typeof(ParquetSharpFileBuilder));
            OutputColumn[] columns = [new("a", ParquetType.String, false), new("b", ParquetType.String, false), new("c", ParquetType.String, false)];
            string[][] rows = [["x\ud800", "ok", "\ud83d\ude00"], ["\udc00", "\udbff", "fine"], ["y", "z", "w"]];
            foreach (var name in new[] { "surrogates", "abandoned-surrogates" })
            {
                using var builder = Builder(NewPath(name), columns);
                foreach (var row in rows)
                {
                    for (var column = 0; column < columns.Length; column++)
                    {
                        builder.SetString(column, row[column]);
                    }
                    builder.EndRow();
                }
                if (name == "surrogates")
                {
                    builder.Close();
                }
            }
            using (var valid = Builder(NewPath("valid"), columns))
            {
                valid.SetString(0, "\u00e9\u2713");
                valid.SetString(1, "\ud83d\ude00");
                valid.SetString(2, "");
                valid.EndRow();
                valid.Close();
            }

            const string Held = " held an unpaired UTF-16 surrogate, which UTF-8 can't encode; each was written as U+FFFD.";
            Assert.Equal(
                ["WARN|surrogates.parquet: 2 value(s) of column a" + Held, "WARN|surrogates.parquet: 1 value(s) of column b" + Held],
                capture.Lines.Where(line => line.Contains("surrogates.parquet", StringComparison.Ordinal) || line.Contains("valid.parquet", StringComparison.Ordinal)));
        }

        [Fact]
        public void Timestamps_AreFlooredToWholeMicrosecondsOnBothSidesOf1970AndNeverConverted()
        {
            var path = NewPath();
            DateTime[] values =
            [
                new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Unspecified).AddTicks(9_999_999),
                DateTime.UnixEpoch.AddTicks(9),
                DateTime.UnixEpoch.AddTicks(10),
                new DateTime(2025, 3, 15, 12, 34, 56, DateTimeKind.Local).AddTicks(1_234_567),
                new DateTime(2025, 3, 15, 12, 34, 56, DateTimeKind.Utc).AddTicks(1_234_567),
                new DateTime(1900, 6, 1, 0, 0, 0, DateTimeKind.Unspecified).AddTicks(-1),
            ];
            using (var builder = Builder(path, [new OutputColumn("t", ParquetType.Timestamp, false)]))
            {
                foreach (var value in values)
                {
                    builder.SetTimestamp(0, value);
                    builder.EndRow();
                }
                builder.Close();
            }
            var read = ParquetReadBack.Query($"SELECT epoch_us(t) FROM read_parquet({ParquetReadBack.Literal(path)})").Select(row => (long)row[0]).ToArray();
            Assert.Equal(values.Select(ParquetReadBack.Microseconds), read);
            Assert.Equal(-1, read[0]);
            Assert.Equal(0, read[1]);
            Assert.Equal(1, read[2]);
            Assert.Equal(read[3], read[4]);
        }

        [Fact]
        public void TimestampStatistics_EqualEachRowGroupsData()
        {
            var path = NewPath();
            DateTime[] values =
            [
                new DateTime(2024, 2, 29, 23, 59, 59).AddTicks(9_999_999),
                new DateTime(1969, 12, 31, 23, 59, 59).AddTicks(1),
                new DateTime(2030, 1, 1),
                new DateTime(9999, 12, 31, 23, 59, 59).AddTicks(9_999_999),
                new DateTime(1, 1, 1),
                new DateTime(2025, 6, 1, 0, 0, 0).AddTicks(5),
            ];
            using (var builder = Builder(path, [new OutputColumn("t", ParquetType.Timestamp, false)], new ParquetWriterOptions { MaxRowGroupRows = 3 }))
            {
                foreach (var value in values)
                {
                    builder.SetTimestamp(0, value);
                    builder.EndRow();
                }
                builder.Close();
            }
            var expected = values.Chunk(3).Select(group => (group.Min(ParquetReadBack.Microseconds), group.Max(ParquetReadBack.Microseconds))).ToList();
            Assert.Equal(expected, ParquetReadBack.TimestampStatistics(path, "t"));
        }

        [Fact]
        public void Settings_AreTheDeclaredOnesInTheFile()
        {
            using (var properties = ParquetSharpFileBuilder.CreateWriterProperties())
            using (var columnPath = new ColumnPath("any"))
            {
                Assert.Equal(Compression.Snappy, properties.Compression(columnPath));
                Assert.True(properties.StatisticsEnabled(columnPath));
                Assert.True(properties.DictionaryEnabled(columnPath));
                Assert.True(properties.WritePageIndexForPath(columnPath));
            }
            var path = NewPath();
            var columns = OneOfEachType(required: false);
            using (var builder = Builder(path, columns))
            {
                for (var row = 0; row < 50; row++)
                {
                    for (var column = 0; column < columns.Length; column++)
                    {
                        SetTypical(builder, column, columns[column].Type, row % 5);
                    }
                    builder.EndRow();
                }
                builder.Close();
            }
            var chunks = ParquetReadBack.Metadata(path);
            Assert.Equal(columns.Length, chunks.Count);
            Assert.All(chunks, chunk => Assert.Equal("SNAPPY", chunk.Compression));
            Assert.All(chunks, chunk => Assert.Equal((long?)0, chunk.NullCount));
            Assert.All(chunks.Where(chunk => chunk.Column is "o_String" or "o_Uuid"), chunk => Assert.Contains("RLE_DICTIONARY", chunk.Encodings));
            Assert.All(chunks, chunk => Assert.NotNull(chunk.StatsMin));
            var file = ParquetReadBack.FileMetadata(path);
            Assert.StartsWith("parquet-cpp-arrow version ", file.CreatedBy);
            Assert.Equal(50, file.Rows);
            Assert.Equal(columns.Length, file.ColumnOrders.Split("TYPE_ORDER=TypeDefinedOrder()").Length - 1);
        }

        [Fact]
        public void RowGroups_CloseAtTheRowCap()
        {
            var path = NewPath();
            using (var builder = Builder(path, [new OutputColumn("n", ParquetType.Int64, true)], new ParquetWriterOptions { MaxRowGroupRows = 10, MaxChunkRows = 4 }))
            {
                for (var row = 0; row < 25; row++)
                {
                    builder.SetInt64(0, row);
                    builder.EndRow();
                }
                builder.Close();
            }
            Assert.Equal(new long[] { 10, 10, 5 }, ParquetReadBack.Metadata(path).Select(chunk => chunk.RowGroupRows));
            Assert.Equal(Enumerable.Range(0, 25).Select(row => (object)(long)row), ParquetReadBack.Query($"SELECT n FROM read_parquet({ParquetReadBack.Literal(path)})").Select(row => row[0]));
        }

        [Fact]
        public void RowGroups_CloseAtTheByteCap_AndTheEstimateCountsTheValues()
        {
            var path = NewPath();
            var text = new string('x', 300);
            using (var builder = Builder(path, [new OutputColumn("n", ParquetType.Int64, true), new OutputColumn("s", ParquetType.String, true)], new ParquetWriterOptions { MaxRowGroupBytes = 1000 }))
            {
                for (var row = 0; row < 10; row++)
                {
                    builder.SetInt64(0, row);
                    builder.SetString(1, text);
                    builder.EndRow();
                }
                Assert.Equal(10 * 308, builder.EstimatedBytes);
                builder.Close();
            }
            Assert.Equal(new long[] { 4, 4, 2 }, ParquetReadBack.Metadata(path).Where(chunk => chunk.Column == "n").Select(chunk => chunk.RowGroupRows));
        }

        [Theory]
        [InlineData(3, 1L << 30)]
        [InlineData(1024, 1L)]
        public void Chunks_SeveralPerRowGroupKeepEveryValueInOrder(int maxChunkRows, long maxChunkBytes)
        {
            var path = NewPath();
            using (var builder = Builder(path, [new OutputColumn("n", ParquetType.Int64, false), new OutputColumn("s", ParquetType.String, false)], new ParquetWriterOptions { MaxChunkRows = maxChunkRows, MaxChunkBytes = maxChunkBytes }))
            {
                for (var row = 0; row < 20; row++)
                {
                    builder.SetInt64(0, row);
                    if (row % 3 == 0)
                    {
                        builder.SetNull(1);
                    }
                    else
                    {
                        builder.SetString(1, "v" + row);
                    }
                    builder.EndRow();
                }
                builder.Close();
            }
            Assert.Equal(new long[] { 20 }, ParquetReadBack.Metadata(path).Where(chunk => chunk.Column == "n").Select(chunk => chunk.RowGroupRows));
            var read = ParquetReadBack.Query($"SELECT n, s FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(Enumerable.Range(0, 20).Select(row => new object[] { (long)row, row % 3 == 0 ? null : "v" + row }), read);
        }

        [Fact]
        public void EstimatedBytes_CountsEachTypeAsDocumented()
        {
            var columns = OneOfEachType(required: false).Append(new OutputColumn("nothing", ParquetType.Int64, false)).ToArray();
            using var builder = Builder(NewPath(), columns);
            builder.SetInt64(0, 1);
            builder.SetInt32(1, 1);
            builder.SetInt16(2, 1);
            builder.SetBoolean(3, true);
            builder.SetDouble(4, 1);
            builder.SetFloat(5, 1);
            builder.SetString(6, "\u00e9");
            builder.SetString(7, Guid.Empty.ToString("D"));
            builder.SetBytes(8, new byte[5]);
            builder.SetTimestamp(9, DateTime.UnixEpoch);
            builder.SetNull(10);
            builder.EndRow();
            Assert.Equal(8 + 4 + 4 + 1 + 8 + 4 + 2 + 36 + 5 + 8, builder.EstimatedBytes);
        }

        [Fact]
        public void Close_WritesTheFooterThenFlushesTheWholeFileToDiskThenMeasuresIt()
        {
            var path = NewPath();
            var flushes = new List<(string Path, long Length)>();
            BuiltFile built;
            using (var builder = Builder(path, [new OutputColumn("n", ParquetType.Int64, true)], flushToDisk: flushedPath =>
            {
                flushes.Add((flushedPath, new FileInfo(flushedPath).Length));
                ParquetSharpFileBuilder.FlushToDisk(flushedPath);
            }))
            {
                for (var row = 0; row < 100; row++)
                {
                    builder.SetInt64(0, row);
                    builder.EndRow();
                }
                built = builder.Close();
            }
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new[] { (path, (long)bytes.Length) }, flushes);
            Assert.Equal(path, built.Path);
            Assert.Equal(100, built.RowCount);
            Assert.Equal(bytes.Length, built.SizeBytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), built.Sha256);
            Assert.Equal(Convert.ToHexStringLower(MD5.HashData(bytes)), built.Md5);
            Assert.Null(built.KeyFrom);
            Assert.Equal(100, ParquetReadBack.FileMetadata(path).Rows);
        }

        [Fact]
        public void AFileWithoutRows_IsAValidFile()
        {
            var path = NewPath();
            using (var builder = Builder(path, OneOfEachType(required: true)))
            {
                Assert.Equal(0, builder.Close().RowCount);
            }
            Assert.Equal(0, ParquetReadBack.FileMetadata(path).Rows);
            Assert.Equal(AllTypes.Length, ParquetReadBack.Schema(path).Count);
        }

        [Fact]
        public void Dispose_WithoutClose_DeletesTheFile_WhateverItHolds()
        {
            var written = NewPath("written");
            using (var builder = Builder(written, [new OutputColumn("n", ParquetType.Int64, true)], new ParquetWriterOptions { MaxRowGroupRows = 2 }))
            {
                for (var row = 0; row < 5; row++)
                {
                    builder.SetInt64(0, row);
                    builder.EndRow();
                }
            }
            Assert.False(File.Exists(written));
            var failed = NewPath("failed");
            using (var builder = Builder(failed, [new OutputColumn("n", ParquetType.Int64, true), new OutputColumn("m", ParquetType.Int64, true)]))
            {
                builder.SetInt64(0, 1);
                Assert.Throws<InvalidOperationException>(builder.EndRow);
            }
            Assert.False(File.Exists(failed));
        }

        [Fact]
        public void Rows_RefuseAMissingARepeatedOrAMistypedColumnAndANullInARequiredOne()
        {
            using var builder = Builder(NewPath(), [new OutputColumn("n", ParquetType.Int64, true), new OutputColumn("s", ParquetType.String, true), new OutputColumn("t", ParquetType.Timestamp, false)]);
            builder.SetInt64(0, 1);
            Assert.Contains("already set", Assert.Throws<InvalidOperationException>(() => builder.SetInt64(0, 2)).Message);
            Assert.Contains("can't set", Assert.Throws<InvalidOperationException>(() => builder.SetInt64(2, 2)).Message);
            Assert.Contains("REQUIRED", Assert.Throws<InvalidOperationException>(() => builder.SetNull(1)).Message);
            Assert.Contains("s, t", Assert.Throws<InvalidOperationException>(builder.EndRow).Message);
            Assert.Contains("not ended", Assert.Throws<InvalidOperationException>(() => builder.Close()).Message);
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetNull(3));
        }

        [Fact]
        public void Columns_MustBeNamedOnceEach()
        {
            Assert.Throws<ArgumentException>(() => Builder(NewPath(), [new OutputColumn("n", ParquetType.Int64, true), new OutputColumn("n", ParquetType.String, false)]));
            Assert.Throws<ArgumentException>(() => Builder(NewPath(), []));
        }

        [Fact]
        public void AClosedFile_TakesNoMoreRows()
        {
            var path = NewPath();
            using var builder = Builder(path, [new OutputColumn("n", ParquetType.Int64, true)]);
            builder.Close();
            Assert.Throws<InvalidOperationException>(() => builder.SetInt64(0, 1));
            Assert.Throws<InvalidOperationException>(() => builder.Close());
            builder.Dispose();
            Assert.True(File.Exists(path));
        }
    }
}
