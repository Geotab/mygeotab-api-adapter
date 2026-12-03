using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The marker's content: every field written and read back exactly, the same bytes for the same content, and a strict
    /// reader that refuses another layout, a missing, unknown or duplicated field, a value of the wrong kind, and content
    /// no marker may hold, naming the field each time.
    /// </summary>
    public class MarkerContentTests
    {
        internal static MarkerContent Sample(Action<Dictionary<string, MarkerStream>, Dictionary<string, MarkerRuns>> adjust = null)
        {
            var streams = new Dictionary<string, MarkerStream>(StringComparer.Ordinal)
            {
                ["StatusData2"] = new("StatusDataProcessor2", new ManifestFingerprint(812, new DateTime(2026, 10, 22, 9, 15, 0, 123, 400), new DateTime(2026, 10, 22, 9, 15, 2, 7, 900), 4100)),
                ["LogRecords2"] = new("LogRecordProcessor2", new ManifestFingerprint(811, new DateTime(2026, 10, 22, 9, 14, 59), new DateTime(2026, 10, 22, 9, 15, 1, 500), 12000)),
            };
            var runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)
            {
                ["LogRecords2"] = new(3, 790, new ManifestFingerprint(790, new DateTime(2026, 10, 22, 8, 0, 0), new DateTime(2026, 10, 22, 8, 0, 1), 9000)),
                ["Devices2"] = new(2, 640, null),
                ["DeviceStatusInfo2"] = new(7, null, null),
            };
            adjust?.Invoke(streams, runs);
            return new MarkerContent(
                DestinationId: Guid.Parse("6b1f9c2e-4a7d-4e1b-9c3a-0d2e8f7a6b5c"),
                InstanceId: Guid.Parse("0f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a"),
                Source: "demo_fleet",
                Generation: 20261022091500,
                GenerationToken: "3f9a1c0e7b2d",
                GenerationReason: "first publish",
                GenerationStartedUtc: new DateTime(2026, 10, 22, 9, 15, 0, DateTimeKind.Utc),
                LogNumber: 41,
                CycleNumber: 40,
                CycleId: Guid.Parse("a1b2c3d4-e5f6-4071-8293-a4b5c6d7e8f9"),
                AnnouncedCycleId: Guid.Parse("b2c3d4e5-f6a7-4182-9304-b5c6d7e8f9a0"),
                AnnouncedLogNumber: 42,
                Streams: streams,
                Runs: runs,
                MaxPosition: 812,
                PublisherVersion: "5.3.0.0",
                UpdatedUtc: new DateTime(2026, 10, 22, 9, 16, 30, DateTimeKind.Utc).AddTicks(1234567),
                WriteId: "0123456789abcdef0123456789abcdef",
                Version: 57);
        }

        static JsonObject AsJson(MarkerContent content) => JsonNode.Parse(content.ToBytes()).AsObject();

        static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

        static MarkerFormatException ParseFails(JsonNode node) => Assert.Throws<MarkerFormatException>(() => MarkerContent.Parse(Bytes(node)));

        [Fact]
        public void ToBytesThenParse_GivesBackEveryField_AndTheSameBytes()
        {
            var content = Sample();
            var bytes = content.ToBytes();
            var read = MarkerContent.Parse(bytes);

            Assert.Equal(content.DestinationId, read.DestinationId);
            Assert.Equal(content.InstanceId, read.InstanceId);
            Assert.Equal(content.Source, read.Source);
            Assert.Equal(content.Generation, read.Generation);
            Assert.Equal(content.GenerationToken, read.GenerationToken);
            Assert.Equal(content.GenerationReason, read.GenerationReason);
            Assert.Equal(content.GenerationStartedUtc, read.GenerationStartedUtc);
            Assert.Equal(content.LogNumber, read.LogNumber);
            Assert.Equal(content.CycleNumber, read.CycleNumber);
            Assert.Equal(content.CycleId, read.CycleId);
            Assert.Equal(content.AnnouncedCycleId, read.AnnouncedCycleId);
            Assert.Equal(content.AnnouncedLogNumber, read.AnnouncedLogNumber);
            Assert.Equal(content.Streams.OrderBy(entry => entry.Key, StringComparer.Ordinal), read.Streams.OrderBy(entry => entry.Key, StringComparer.Ordinal));
            Assert.Equal(content.Runs.OrderBy(entry => entry.Key, StringComparer.Ordinal), read.Runs.OrderBy(entry => entry.Key, StringComparer.Ordinal));
            Assert.Equal(content.MaxPosition, read.MaxPosition);
            Assert.Equal(content.PublisherVersion, read.PublisherVersion);
            Assert.Equal(content.UpdatedUtc, read.UpdatedUtc);
            Assert.Equal(content.WriteId, read.WriteId);
            Assert.Equal(content.Version, read.Version);
            Assert.Equal(bytes, read.ToBytes());
        }

        [Fact]
        public void ToBytes_IsCompactUtf8_InTheFixedOrder_WithEachMapSortedByKey()
        {
            var bytes = Sample().ToBytes();
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "No byte order mark.");
            var text = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("\n", text);
            Assert.DoesNotContain(": ", text);

            using var document = JsonDocument.Parse(bytes);
            Assert.Equal(
                ["layout_version", "destination_id", "instance_id", "source", "generation", "generation_token", "generation_reason", "generation_started_utc", "log_number", "cycle_number", "cycle_id", "announced_cycle_id", "announced_log_number", "runs", "streams", "max_position", "publisher_version", "updated_utc", "write_id", "version"],
                document.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(["DeviceStatusInfo2", "Devices2", "LogRecords2"], document.RootElement.GetProperty("runs").EnumerateObject().Select(property => property.Name));
            Assert.Equal(["LogRecords2", "StatusData2"], document.RootElement.GetProperty("streams").EnumerateObject().Select(property => property.Name));
            Assert.Equal(1, document.RootElement.GetProperty("layout_version").GetInt32());

            // Built from maps in another order, the same content gives the same bytes.
            var reordered = Sample((streams, runs) =>
            {
                var streamEntries = streams.Reverse().ToList();
                streams.Clear();
                streamEntries.ForEach(entry => streams.Add(entry.Key, entry.Value));
                var runEntries = runs.Reverse().ToList();
                runs.Clear();
                runEntries.ForEach(entry => runs.Add(entry.Key, entry.Value));
            });
            Assert.Equal(bytes, reordered.ToBytes());
        }

        [Fact]
        public void Times_KeepAllSevenDecimals_AndComeBackAsUtc()
        {
            var json = AsJson(Sample());
            Assert.Equal("2026-10-22T09:16:30.1234567Z", (string)json["updated_utc"]);
            Assert.Equal("2026-10-22T09:15:00.1234000Z", (string)json["streams"]["StatusData2"]["stamp_min"]);

            var read = MarkerContent.Parse(Bytes(json));
            Assert.Equal(DateTimeKind.Utc, read.UpdatedUtc.Kind);
            Assert.Equal(new DateTime(2026, 10, 22, 9, 16, 30).AddTicks(1234567).Ticks, read.UpdatedUtc.Ticks);
            Assert.Equal(new DateTime(2026, 10, 22, 9, 15, 2, 7, 900).Ticks, read.Streams["StatusData2"].LastConsumed.StampMax.Ticks);
        }

        [Fact]
        public void NullsAndEmptyMaps_RoundTrip()
        {
            var content = Sample() with
            {
                LogNumber = 0,
                CycleNumber = 0,
                CycleId = null,
                AnnouncedCycleId = null,
                AnnouncedLogNumber = null,
                Streams = new Dictionary<string, MarkerStream>(),
                Runs = new Dictionary<string, MarkerRuns>(),
                MaxPosition = null,
            };
            var json = AsJson(content);
            Assert.Null(json["cycle_id"]);
            Assert.True(json.ContainsKey("cycle_id"));
            Assert.Empty(json["streams"].AsObject());

            var read = MarkerContent.Parse(Bytes(json));
            Assert.Null(read.CycleId);
            Assert.Null(read.AnnouncedCycleId);
            Assert.Null(read.AnnouncedLogNumber);
            Assert.Null(read.MaxPosition);
            Assert.Empty(read.Streams);
            Assert.Empty(read.Runs);
        }

        [Fact]
        public void ANullCycleIdAboveCycleZero_RoundTrips_AndOwesGenerationStarted()
        {
            // A generation was reserved after cycle 40: its first cycle logs generation_started.
            var read = MarkerContent.Parse((Sample() with { CycleId = null }).ToBytes());
            Assert.Null(read.CycleId);
            Assert.Equal(40, read.CycleNumber);
            Assert.True(read.OwesGenerationStarted);
            Assert.False(Sample().OwesGenerationStarted);
        }

        [Fact]
        public void ASnapshotTablesMaxTag_IsRefused()
        {
            var json = AsJson(Sample());
            json["runs"]["DeviceStatusInfo2"]["max_tag"] = 7;
            Assert.Contains("runs.DeviceStatusInfo2.max_tag", ParseFails(json).Message);

            var runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) { ["DeviceStatusInfo2"] = new(7, 7, null) };
            Assert.Contains("isn't streamed", Assert.Throws<ArgumentException>(() => (Sample() with { Runs = runs }).Validate()).Message);
        }

        [Theory]
        [InlineData("2")]
        [InlineData("0")]
        [InlineData("\"1\"")]
        [InlineData("1.0")]
        public void Parse_RefusesAnotherLayout_SayingWhichIsRead(string layout)
        {
            var json = AsJson(Sample());
            json["layout_version"] = JsonNode.Parse(layout);
            var exception = ParseFails(json);
            Assert.Contains("layout 1 only", exception.Message);
            Assert.Contains("A later release wrote it", exception.Message);
        }

        public static TheoryData<string> TopLevelFields => new(
            "layout_version", "destination_id", "instance_id", "source", "generation", "generation_token", "generation_reason",
            "generation_started_utc", "log_number", "cycle_number", "cycle_id", "announced_cycle_id", "announced_log_number",
            "runs", "streams", "max_position", "publisher_version", "updated_utc", "write_id", "version");

        [Theory]
        [MemberData(nameof(TopLevelFields))]
        public void Parse_RefusesAMissingField_NamingIt(string field)
        {
            var json = AsJson(Sample());
            json.Remove(field);
            Assert.Contains(field, ParseFails(json).Message);
        }

        [Theory]
        [InlineData("streams.LogRecords2.service")]
        [InlineData("streams.LogRecords2.record_count")]
        [InlineData("runs.Devices2.max_tag_fingerprint")]
        [InlineData("runs.LogRecords2.max_tag_fingerprint.stamp_max")]
        public void Parse_RefusesAMissingNestedField_NamingIt(string path)
        {
            var json = AsJson(Sample());
            var parts = path.Split('.');
            var parent = parts.Take(parts.Length - 1).Aggregate((JsonNode)json, (node, part) => node[part]);
            parent.AsObject().Remove(parts[^1]);
            Assert.Contains(parts[^1], ParseFails(json).Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("streams.LogRecords2")]
        [InlineData("runs.Devices2")]
        [InlineData("runs.LogRecords2.max_tag_fingerprint")]
        public void Parse_RefusesAFieldItDoesntKnow(string path)
        {
            var json = AsJson(Sample());
            var target = path.Length == 0 ? json : path.Split('.').Aggregate((JsonNode)json, (node, part) => node[part]);
            target.AsObject().Add("comment", "added by hand");
            var exception = ParseFails(json);
            Assert.Contains("doesn't know", exception.Message);
            Assert.Contains("comment", exception.Message);
        }

        [Fact]
        public void Parse_RefusesAFieldGivenTwice()
        {
            var text = Encoding.UTF8.GetString(Sample().ToBytes());
            var doubled = text.Replace("\"source\":\"demo_fleet\"", "\"source\":\"demo_fleet\",\"source\":\"other_fleet\"", StringComparison.Ordinal);
            Assert.NotEqual(text, doubled);
            Assert.Throws<MarkerFormatException>(() => MarkerContent.Parse(Encoding.UTF8.GetBytes(doubled)));
        }

        [Theory]
        [InlineData("generation", "\"20261022091500\"")]
        [InlineData("generation", "20261022091500.5")]
        [InlineData("generation", "true")]
        [InlineData("log_number", "null")]
        [InlineData("source", "42")]
        [InlineData("streams", "[]")]
        [InlineData("runs", "null")]
        [InlineData("destination_id", "\"6B1F9C2E-4A7D-4E1B-9C3A-0D2E8F7A6B5C\"")]
        [InlineData("destination_id", "\"6b1f9c2e4a7d4e1b9c3a0d2e8f7a6b5c\"")]
        [InlineData("cycle_id", "\"not a uuid\"")]
        [InlineData("updated_utc", "\"2026-10-22T09:16:30.123456Z\"")]
        [InlineData("updated_utc", "\"2026-10-22T09:16:30.1234567\"")]
        [InlineData("updated_utc", "\"2026-10-22T09:16:30.1234567+00:00\"")]
        [InlineData("updated_utc", "\"22/10/2026 09:16:30\"")]
        [InlineData("max_position", "\"812\"")]
        [InlineData("version", "9223372036854775808")]
        public void Parse_RefusesAValueOfTheWrongKind_NamingTheField(string field, string value)
        {
            var json = AsJson(Sample());
            json[field] = JsonNode.Parse(value);
            Assert.Contains(field, ParseFails(json).Message);
        }

        [Theory]
        [InlineData("streams.LogRecords2.id", "\"811\"")]
        [InlineData("streams.LogRecords2.stamp_min", "1700000000")]
        [InlineData("streams.LogRecords2.record_count", "4294967296")]
        [InlineData("runs.Devices2.last_run_number", "2.5")]
        [InlineData("runs.Devices2.max_tag_fingerprint", "[]")]
        public void Parse_RefusesANestedValueOfTheWrongKind_NamingTheField(string path, string value)
        {
            var json = AsJson(Sample());
            var parts = path.Split('.');
            var parent = parts.Take(parts.Length - 1).Aggregate((JsonNode)json, (node, part) => node[part]);
            parent[parts[^1]] = JsonNode.Parse(value);
            Assert.Contains(parts[^1], ParseFails(json).Message);
        }

        [Theory]
        [InlineData("announced_log_number", "null", "announced_cycle_id")]
        [InlineData("announced_log_number", "43", "announced_log_number")]
        [InlineData("cycle_number", "0", "cycle_id")]
        [InlineData("generation", "0", "generation")]
        [InlineData("generation_token", "\"3F9A1C0E7B2D\"", "generation_token")]
        [InlineData("generation_token", "\"3f9a1c0e7b2\"", "generation_token")]
        [InlineData("generation_reason", "\"\"", "generation_reason")]
        [InlineData("generation_reason", "\"a reason much longer than thirty characters\"", "generation_reason")]
        [InlineData("source", "\"\"", "source")]
        [InlineData("max_position", "0", "max_position")]
        [InlineData("version", "0", "version")]
        [InlineData("log_number", "-1", "log_number")]
        [InlineData("write_id", "\"0123456789ABCDEF0123456789ABCDEF\"", "write_id")]
        [InlineData("destination_id", "\"00000000-0000-0000-0000-000000000000\"", "destination_id")]
        public void Parse_RefusesContentNoMarkerMayHold_NamingTheField(string field, string value, string named)
        {
            var json = AsJson(Sample());
            json[field] = JsonNode.Parse(value);
            var exception = ParseFails(json);
            Assert.Contains("inconsistent", exception.Message);
            Assert.Contains(named, exception.Message);
        }

        [Fact]
        public void Parse_RefusesStreamsAndRunsThatNoTableHas()
        {
            var unknownStream = AsJson(Sample());
            unknownStream["streams"]["Rules3"] = unknownStream["streams"]["LogRecords2"].DeepClone();
            Assert.Contains("streams.Rules3", ParseFails(unknownStream).Message);

            var wrongService = AsJson(Sample());
            wrongService["streams"]["LogRecords2"]["service"] = "StatusDataProcessor2";
            Assert.Contains("must be LogRecordProcessor2", ParseFails(wrongService).Message);

            var lowerCase = AsJson(Sample());
            lowerCase["streams"]["logrecords2"] = lowerCase["streams"]["LogRecords2"].DeepClone();
            lowerCase["streams"].AsObject().Remove("LogRecords2");
            Assert.Contains("streams.logrecords2", ParseFails(lowerCase).Message);

            var unknownRuns = AsJson(Sample());
            unknownRuns["runs"]["EntityMetadata2"] = unknownRuns["runs"]["Devices2"].DeepClone();
            Assert.Contains("runs.EntityMetadata2", ParseFails(unknownRuns).Message);

            var tagMismatch = AsJson(Sample());
            tagMismatch["runs"]["LogRecords2"]["max_tag"] = 791;
            Assert.Contains("must equal max_tag", ParseFails(tagMismatch).Message);

            var stampsBackwards = AsJson(Sample());
            stampsBackwards["streams"]["LogRecords2"]["stamp_min"] = "2026-10-22T10:00:00.0000000Z";
            Assert.Contains("stamp_min", ParseFails(stampsBackwards).Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("\"marker\"")]
        [InlineData("{\"layout_version\":1}")]
        public void Parse_RefusesWhatIsntAMarker(string text)
        {
            Assert.Throws<MarkerFormatException>(() => MarkerContent.Parse(Encoding.UTF8.GetBytes(text)));
        }

        [Fact]
        public void ToBytes_RefusesContentThatCouldntBeReadBack()
        {
            Assert.Throws<ArgumentException>(() => (Sample() with { UpdatedUtc = new DateTime(2026, 10, 22, 9, 0, 0, DateTimeKind.Local) }).ToBytes());
            Assert.Throws<ArgumentException>(() => (Sample() with { GenerationToken = "zzzzzzzzzzzz" }).ToBytes());
            Assert.Throws<ArgumentException>(() => (Sample() with { AnnouncedLogNumber = null }).ToBytes());
            Assert.Throws<ArgumentException>(() => Sample((streams, runs) => streams["Trips2"] = new MarkerStream("TripProcessor2", null)).ToBytes());
        }

        [Fact]
        public void NewWriteId_IsThirtyTwoLowercaseHexCharacters_AndNewEachTime()
        {
            var ids = Enumerable.Range(0, 100).Select(_ => MarkerContent.NewWriteId()).ToList();
            Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }
    }
}
