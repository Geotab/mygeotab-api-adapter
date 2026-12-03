using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publication log's files, read back through DuckDB: its 18 columns in order, the first seven REQUIRED; events
    /// numbered from 1 with the file's log number, generation, token and source; nulls where an event has no value; its
    /// footer; and the events it refuses.
    /// </summary>
    public sealed class PublicationLogTests : IDisposable
    {
        static readonly PublicationLogIdentity Identity = new("5.2.0.0", "5.3.0.0", DataAccessProviderType.PostgreSQL, "fleet_one", 20261021170000, "0a1b2c3d4e5f");
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public PublicationLogTests()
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

        static PublicationLogWriter Writer() => new(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default));

        static readonly DateTime Recorded = new DateTime(2026, 10, 21, 17, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);

        [Fact]
        public void Schema_Has18ColumnsInOrder_TheFirstSevenRequired()
        {
            var path = Path.Combine(directory, "log.parquet");
            Writer().Write(path, Identity, 1, [new PublicationLogEvent(PublicationLogEventType.GenerationStarted, Recorded, Reason: "first start")]);
            var schema = ParquetReadBack.Schema(path);
            Assert.Equal(new[] { "log_number", "event_number", "event", "recorded_utc", "generation", "generation_token", "source", "table_name", "kind", "schema_version", "file_path", "position_first", "position_last", "row_count", "key_from", "key_to", "reason", "detail" }, schema.Select(column => column.Name));
            Assert.Equal(Enumerable.Repeat("REQUIRED", 7).Concat(Enumerable.Repeat("OPTIONAL", 11)), schema.Select(column => column.Repetition));
            Assert.Equal(new[] { "INT64", "INT32", "BYTE_ARRAY", "INT64", "INT64", "BYTE_ARRAY", "BYTE_ARRAY", "BYTE_ARRAY", "BYTE_ARRAY", "INT32", "BYTE_ARRAY", "INT64", "INT64", "INT64", "INT64", "INT64", "BYTE_ARRAY", "BYTE_ARRAY" }, schema.Select(column => column.Type));
            Assert.Equal(new[] { "recorded_utc", "key_from", "key_to" }, schema.Where(column => column.ConvertedType == "TIMESTAMP_MICROS").Select(column => column.Name));
        }

        [Fact]
        public void Events_AreNumberedFromOne_WithTheFilesIdentity_AndNullsWhereTheyHaveNoValue()
        {
            var path = Path.Combine(directory, "log.parquet");
            var keyFrom = new DateTime(2025, 3, 1);
            var keyTo = new DateTime(2025, 3, 31, 23, 59, 59).AddTicks(9_999_999);
            PublicationLogEvent[] events =
            [
                new(PublicationLogEventType.GenerationStarted, Recorded, Reason: "first start", Detail: "{\"cause\":\"new marker\"}"),
                new(PublicationLogEventType.File, Recorded.AddSeconds(1), TableName: "LogRecords2", Kind: OutputKind.Stream, SchemaVersion: 1, FilePath: "LogRecords2/2026/10/21/x.parquet", PositionFirst: 100, PositionLast: 200, RowCount: 5000, KeyFrom: keyFrom, KeyTo: keyTo),
                new(PublicationLogEventType.Gap, Recorded.AddSeconds(2), TableName: "StatusData2", RowCount: 12, KeyFrom: keyFrom, KeyTo: keyFrom, Reason: "retired before published"),
            ];
            var built = Writer().Write(path, Identity, 57, events);
            Assert.Equal(3, built.RowCount);
            Assert.Null(built.KeyFrom);
            var read = ParquetReadBack.Query($"SELECT log_number, event_number, event, epoch_us(recorded_utc), generation, generation_token, source, table_name, kind, schema_version, file_path, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), reason, detail FROM read_parquet({ParquetReadBack.Literal(path)})");
            object[] Identifying(int number, string name, DateTime recorded) => [57L, number, name, ParquetReadBack.Microseconds(recorded), 20261021170000L, "0a1b2c3d4e5f", "fleet_one"];
            Assert.Equal(Identifying(1, "generation_started", Recorded).Concat(new object[] { null, null, null, null, null, null, null, null, null, "first start", "{\"cause\":\"new marker\"}" }), read[0]);
            Assert.Equal(Identifying(2, "file", Recorded.AddSeconds(1)).Concat(new object[] { "LogRecords2", "stream", 1, "LogRecords2/2026/10/21/x.parquet", 100L, 200L, 5000L, ParquetReadBack.Microseconds(keyFrom), ParquetReadBack.Microseconds(keyTo), null, null }), read[1]);
            Assert.Equal(Identifying(3, "gap", Recorded.AddSeconds(2)).Concat(new object[] { "StatusData2", null, null, null, null, null, 12L, ParquetReadBack.Microseconds(keyFrom), ParquetReadBack.Microseconds(keyFrom), "retired before published", null }), read[2]);
        }

        [Fact]
        public void Footer_IdentifiesTheLogFile()
        {
            var path = Path.Combine(directory, "log.parquet");
            Writer().Write(path, Identity, 57, [new PublicationLogEvent(PublicationLogEventType.ExportStarted, Recorded, TableName: "Trips2")]);
            Assert.Equal(new Dictionary<string, string>
            {
                ["publisher.version"] = "5.2.0.0",
                ["publisher.layout_version"] = "1",
                ["adapter.database_version"] = "5.3.0.0",
                ["source.engine"] = "PostgreSQL",
                ["source.name"] = "fleet_one",
                ["table"] = "publication_log",
                ["table.schema_version"] = "1",
                ["generation"] = "20261021170000",
                ["generation_token"] = "0a1b2c3d4e5f",
                ["log_number"] = "57",
            }, ParquetReadBack.Footer(path));
        }

        [Fact]
        public void EveryEventName_IsTheDesignsAndEachRunEventTakesItsTable()
        {
            Assert.Equal(new[] { "file", "export_started", "export_completed", "snapshot_completed", "generation_started", "gap" }, Enum.GetValues<PublicationLogEventType>().Select(eventType => eventType.ToOutputName()));
            var path = Path.Combine(directory, "log.parquet");
            Writer().Write(path, Identity, 1,
            [
                new(PublicationLogEventType.ExportStarted, Recorded, TableName: "Trips2", KeyFrom: new DateTime(2024, 1, 1), KeyTo: new DateTime(2024, 1, 31)),
                new(PublicationLogEventType.ExportCompleted, Recorded, TableName: "Trips2", PositionFirst: 0, PositionLast: 0),
                new(PublicationLogEventType.SnapshotCompleted, Recorded, TableName: "DiagnosticIds2", PositionFirst: 4, PositionLast: 4, RowCount: 0),
            ]);
            Assert.Equal(new object[] { "export_started", "export_completed", "snapshot_completed" }, ParquetReadBack.Query($"SELECT event FROM read_parquet({ParquetReadBack.Literal(path)})").Select(row => row[0]));
        }

        public static TheoryData<string, PublicationLogEvent[]> RefusedEvents => new()
        {
            { "at least one event", [] },
            { "has no file path", [new(PublicationLogEventType.File, Recorded, TableName: "LogRecords2", Kind: OutputKind.Stream, SchemaVersion: 1, PositionFirst: 1, PositionLast: 1, RowCount: 1)] },
            { "has no kind", [new(PublicationLogEventType.File, Recorded, TableName: "LogRecords2", SchemaVersion: 1, FilePath: "a", PositionFirst: 1, PositionLast: 1, RowCount: 1)] },
            { "has no row count", [new(PublicationLogEventType.File, Recorded, TableName: "LogRecords2", Kind: OutputKind.Stream, SchemaVersion: 1, FilePath: "a", PositionFirst: 1, PositionLast: 1)] },
            { "has no table name", [new(PublicationLogEventType.ExportCompleted, Recorded)] },
            { "has no reason", [new(PublicationLogEventType.Gap, Recorded, TableName: "StatusData2")] },
            { "has no reason", [new(PublicationLogEventType.GenerationStarted, Recorded)] },
            { "without both ends in order", [new(PublicationLogEventType.Gap, Recorded, TableName: "StatusData2", KeyFrom: new DateTime(2025, 1, 1), Reason: "r")] },
            { "without both ends in order", [new(PublicationLogEventType.Gap, Recorded, TableName: "StatusData2", KeyFrom: new DateTime(2025, 1, 2), KeyTo: new DateTime(2025, 1, 1), Reason: "r")] },
            { "first position after its last", [new(PublicationLogEventType.ExportCompleted, Recorded, TableName: "Trips2", PositionFirst: 2, PositionLast: 1)] },
        };

        [Theory]
        [MemberData(nameof(RefusedEvents))]
        public void AnEventWithoutWhatItsKindNeeds_IsRefused_AndLeavesNoFile(string expected, PublicationLogEvent[] events)
        {
            var path = Path.Combine(directory, "log.parquet");
            Assert.Contains(expected, Assert.Throws<ArgumentException>(() => Writer().Write(path, Identity, 1, events)).Message);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void TheIdentityAndLogNumber_AreChecked()
        {
            var path = Path.Combine(directory, "log.parquet");
            PublicationLogEvent[] events = [new(PublicationLogEventType.GenerationStarted, Recorded, Reason: "r")];
            Assert.Throws<ArgumentException>(() => Writer().Write(path, Identity, 0, events));
            Assert.Throws<ArgumentException>(() => Writer().Write(path, Identity with { GenerationToken = "nope" }, 1, events));
            Assert.Throws<ArgumentException>(() => Writer().Write(path, Identity with { Generation = 0 }, 1, events));
            Assert.Throws<ArgumentException>(() => Writer().Write(path, Identity with { SourceName = "" }, 1, events));
            Assert.False(File.Exists(path));
        }
    }
}
