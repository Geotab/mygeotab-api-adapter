using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using System;
using System.IO;
using System.Text.Json.Nodes;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A pending cycle's effects, as stored: every field read back exactly, and anything this release didn't write refused.
    /// </summary>
    public class CycleEffectsTests
    {
        static CycleEffects Sample() => new(
            [
                new StreamEffect("LogRecords2", "LogRecordProcessor2", new ManifestFingerprint(811, new DateTime(2026, 10, 22, 9, 14, 59), new DateTime(2026, 10, 22, 9, 15, 1).AddTicks(1234567), 12000)),
                new StreamEffect("Devices2", "DeviceProcessor2", new ManifestFingerprint(812, new DateTime(2026, 10, 22, 9, 15, 0), new DateTime(2026, 10, 22, 9, 15, 0), 3)),
            ],
            [new TableEffect("StatusData2", new DateTime(2025, 1, 31, 23, 59, 59, 999).AddTicks(9999))],
            [
                new RunEffect("LogRecords2", 7, RunState.Running, "{\"after\":[\"2025-03-01T00:00:00.1234567Z\",42]}", 4, new DateTime(2025, 3, 1).AddTicks(1), 30000, 811,
                    new ManifestFingerprint(811, new DateTime(2026, 10, 22, 9, 14, 59), new DateTime(2026, 10, 22, 9, 15, 1).AddTicks(1234567), 12000)),
                new RunEffect("DeviceStatusInfo2", 12, RunState.Done, null, 2, null, 840, 12, null, new DateTime(2026, 10, 22, 9, 15, 0, 1, DateTimeKind.Utc).AddTicks(2345)),
            ]);

        [Fact]
        public void ToJsonThenParse_GivesBackEveryField()
        {
            var effects = Sample();
            var read = CycleEffects.Parse(effects.ToJson());
            Assert.Equal(effects.Streams, read.Streams);
            Assert.Equal(effects.Tables, read.Tables);
            Assert.Equal(effects.Runs, read.Runs);
            Assert.Equal(effects.ToJson(), read.ToJson());
            Assert.Equal(new DateTime(2026, 10, 22, 9, 15, 1).AddTicks(1234567).Ticks, read.Streams[0].LastConsumed.StampMax.Ticks);
            Assert.Equal(new DateTime(2025, 3, 1).AddTicks(1).Ticks, read.Runs[0].NextPeriodStart.Value.Ticks);
            Assert.Null(read.Runs[0].SnapshotStartedUtc);
            Assert.Equal(new DateTime(2026, 10, 22, 9, 15, 0, 1).AddTicks(2345).Ticks, read.Runs[1].SnapshotStartedUtc.Value.Ticks);
            Assert.True(CycleEffects.Parse(CycleEffects.None.ToJson()).IsEmpty);
            Assert.False((CycleEffects.None with { Runs = [effects.Runs[1]] }).IsEmpty);
        }

        [Theory]
        [InlineData("streams")]
        [InlineData("tables")]
        [InlineData("runs")]
        public void Parse_RefusesAMissingOrUnknownField(string field)
        {
            var missing = JsonNode.Parse(Sample().ToJson()).AsObject();
            missing.Remove(field);
            Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(missing.ToJsonString()));

            var extra = JsonNode.Parse(Sample().ToJson()).AsObject();
            extra[field][0].AsObject().Add("note", 1);
            Assert.Contains("note", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(extra.ToJsonString())).Message);
        }

        [Fact]
        public void Parse_RefusesWhatThisReleaseDidntWrite()
        {
            Assert.Throws<InvalidDataException>(() => CycleEffects.Parse("not json"));
            Assert.Throws<InvalidDataException>(() => CycleEffects.Parse("[]"));

            var doubled = JsonNode.Parse(Sample().ToJson()).AsObject();
            doubled["streams"].AsArray().Add(doubled["streams"][0].DeepClone());
            Assert.Contains("twice", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(doubled.ToJsonString())).Message);

            var noCursor = JsonNode.Parse(Sample().ToJson()).AsObject();
            noCursor["streams"][0]["fingerprint"]["id"] = 0;
            Assert.Contains("cursor", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(noCursor.ToJsonString())).Message);

            var wrongTime = JsonNode.Parse(Sample().ToJson()).AsObject();
            wrongTime["tables"][0]["skipped_key_min"] = "2025-01-31";
            Assert.Contains("skipped_key_min", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(wrongTime.ToJsonString())).Message);
        }

        [Fact]
        public void Parse_RefusesARunEffectWithoutItsSnapshotStart_OrWithOneNotInTheStoredForm()
        {
            var missing = JsonNode.Parse(Sample().ToJson()).AsObject();
            missing["runs"][1].AsObject().Remove("snapshot_started");
            Assert.Contains("snapshot_started", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(missing.ToJsonString())).Message);

            var wrongTime = JsonNode.Parse(Sample().ToJson()).AsObject();
            wrongTime["runs"][1]["snapshot_started"] = "2026-10-22";
            Assert.Contains("snapshot_started", Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(wrongTime.ToJsonString())).Message);
        }

        [Theory]
        [InlineData("state", "registered", "isn't one a cycle sets")]
        [InlineData("state", "abandoned", "isn't one a cycle sets")]
        [InlineData("run", 0, "names no run")]
        [InlineData("next_chunk", 0, "chunk number below 1")]
        [InlineData("records_written", -1, "row count or tag below 0")]
        [InlineData("tag", 812, "fingerprint is manifest row 811's")]
        public void Parse_RefusesARunEffectNoCycleWrites(string field, object value, string message)
        {
            var effects = JsonNode.Parse(Sample().ToJson()).AsObject();
            effects["runs"][0][field] = value is string text ? JsonValue.Create(text) : JsonValue.Create((int)value);
            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => CycleEffects.Parse(effects.ToJsonString())).Message);
        }

        [Fact]
        public void ToJson_RefusesAStreamOrARunTwice_AndAStateNoCycleSets()
        {
            var effects = Sample();
            Assert.Throws<ArgumentException>(() => (effects with { Streams = [effects.Streams[0], effects.Streams[0]] }).ToJson());
            Assert.Contains("twice", Assert.Throws<ArgumentException>(() => (effects with { Runs = [effects.Runs[0], effects.Runs[0] with { State = RunState.Done }] }).ToJson()).Message);
            Assert.Throws<ArgumentException>(() => (effects with { Runs = [effects.Runs[1] with { State = RunState.Abandoned }] }).ToJson());
            Assert.Throws<ArgumentException>(() => (effects with { Runs = [effects.Runs[1] with { State = RunState.Registered }] }).ToJson());
        }
    }
}
