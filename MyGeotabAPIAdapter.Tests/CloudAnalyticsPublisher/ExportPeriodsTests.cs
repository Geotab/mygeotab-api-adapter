using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Export periods from the partitions' boundaries, a new export's first period's start, the interval check, the
    /// PostgreSQL bounds' parsing; and a run chunk's bounds, a repair's among them, and resume point as stored.
    /// </summary>
    public sealed class ExportPeriodsTests
    {
        static DateTime Utc(int year, int month, int day, int hour = 0, long ticks = 0) => new DateTime(year, month, day, hour, 0, 0, DateTimeKind.Utc).AddTicks(ticks);

        static readonly IReadOnlyList<DateTime> Monthly = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];

        [Fact]
        public void APeriod_RunsFromItsStartOrTheCutoff_ToTheNextBoundary_AndTheLastHasNoEnd()
        {
            var first = ExportPeriods.Current(Monthly, Utc(2024, 11, 3), null);
            Assert.Equal((Utc(2024, 11, 3), (DateTime?)Utc(2025, 1, 1)), (first.Start, first.End));
            Assert.Equal(new KeyRange(new KeyBound(Utc(2024, 11, 3), true), new KeyBound(Utc(2025, 1, 1), false)), first.Keys);

            var cut = ExportPeriods.Current(Monthly, Utc(2025, 1, 1), Utc(2025, 1, 15, 6));
            Assert.Equal(new KeyRange(new KeyBound(Utc(2025, 1, 15, 6), true), new KeyBound(Utc(2025, 2, 1), false)), cut.Keys);
            Assert.Equal(Utc(2025, 1, 1), cut.Start);

            // A cutoff behind the period changes nothing.
            Assert.Equal(new KeyRange(new KeyBound(Utc(2025, 2, 1), true), new KeyBound(Utc(2025, 3, 1), false)), ExportPeriods.Current(Monthly, Utc(2025, 2, 1), Utc(2025, 1, 15)).Keys);

            var last = ExportPeriods.Current(Monthly, Utc(2025, 3, 1), null);
            Assert.Null(last.End);
            Assert.Null(last.Keys.To);
            Assert.Null(ExportPeriods.Current([], Utc(2025, 3, 1), null).End);
        }

        [Fact]
        public void AFirstPeriodsStart_IsAtOrBelowEveryRowItsExportReads()
        {
            var today = Utc(2026, 10, 22, 21);
            // Everything: the lowest key floored to the day, or today when the table is empty.
            Assert.Equal(Utc(2024, 12, 30), ExportPeriods.FirstPeriodStart(Monthly, null, Utc(2024, 12, 30, 17, 5), today));
            Assert.Equal(Utc(2026, 10, 22), ExportPeriods.FirstPeriodStart(Monthly, null, null, today));
            // A cutoff: the start of the partition holding the later of it and the lowest key.
            Assert.Equal(Utc(2025, 2, 1), ExportPeriods.FirstPeriodStart(Monthly, Utc(2025, 2, 10), Utc(2024, 6, 1), today));
            Assert.Equal(Utc(2025, 3, 1), ExportPeriods.FirstPeriodStart(Monthly, Utc(2025, 2, 10), Utc(2025, 4, 2), today));
            Assert.Equal(Utc(2025, 2, 1), ExportPeriods.FirstPeriodStart(Monthly, Utc(2025, 2, 1), null, today));
            // Before the first boundary: the value floored to the day.
            Assert.Equal(Utc(2024, 6, 9), ExportPeriods.FirstPeriodStart(Monthly, Utc(2024, 6, 9, 12), null, today));
        }

        [Theory]
        [InlineData("monthly", 0)]
        [InlineData("Monthly ", 0)]
        [InlineData("weekly", 2)]
        [InlineData("daily", 2)]
        public void Boundaries_OneIntervalApart_AreRegular(string interval, int irregular)
        {
            Assert.Equal(irregular, ExportPeriods.Irregular(Monthly, interval).Count);
            Assert.Empty(ExportPeriods.Irregular([Utc(2025, 1, 1), Utc(2025, 1, 8), Utc(2025, 1, 15)], "weekly"));
            Assert.Empty(ExportPeriods.Irregular([Utc(2025, 1, 31), Utc(2025, 2, 1), Utc(2025, 2, 2)], "daily"));
            Assert.Equal([(Utc(2025, 1, 1), Utc(2025, 3, 1))], ExportPeriods.Irregular([Utc(2025, 1, 1), Utc(2025, 3, 1)], "monthly"));
            Assert.Null(ExportPeriods.Irregular(Monthly, "hourly"));
            Assert.Null(ExportPeriods.Irregular(Monthly, null));
        }

        [Fact]
        public void PostgreSqlsBounds_GiveEachPartitionsEnds_TheDefaultNone()
        {
            var boundaries = SourceStateReader.ParsePostgreSqlBounds("LogRecords2",
            [
                "FOR VALUES FROM ('2025-02-01 00:00:00') TO ('2025-03-01 00:00:00')",
                "DEFAULT",
                "FOR VALUES FROM ('2025-01-01 00:00:00') TO ('2025-02-01 00:00:00')",
                "FOR VALUES FROM ('2025-03-01 00:00:00.5') TO ('2025-04-01 00:00:00')",
            ]);
            Assert.Equal([Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1), Utc(2025, 3, 1, 0, 5_000_000), Utc(2025, 4, 1)], boundaries);
            Assert.All(boundaries, boundary => Assert.Equal(DateTimeKind.Utc, boundary.Kind));
            Assert.Throws<InvalidDataException>(() => SourceStateReader.ParsePostgreSqlBounds("LogRecords2", ["FOR VALUES FROM (MINVALUE) TO ('2025-01-01 00:00:00')"]));
            Assert.Throws<InvalidDataException>(() => SourceStateReader.ParsePostgreSqlBounds("LogRecords2", ["FOR VALUES FROM ('soon') TO ('later')"]));
        }

        static RunReadBounds Export() => new("LogRecords2", 7, OutputKind.Export, Utc(2025, 1, 1), new KeyRange(new KeyBound(Utc(2025, 1, 15, 0, 1), true), new KeyBound(Utc(2025, 2, 1), false)),
            ["DateTime", "id"], new OrderKey([Utc(2025, 1, 20, 3, 1_234_567), 41L]), new OrderKey([Utc(2025, 1, 31, 23, 9_999_999), 7_700_000_000_001L]));

        [Fact]
        public void AChunksBounds_AndAResumePoint_ReadBackExactly()
        {
            var export = Export();
            var read = RunReadBounds.Parse(export.ToJson());
            Assert.Equal(export.ToJson(), read.ToJson());
            Assert.Equal(export.Through, read.Through);
            Assert.Equal(export.After, read.After);
            Assert.Equal(export.Period, read.Period);
            Assert.Equal(Utc(2025, 1, 31, 23, 9_999_999).Ticks, ((DateTime)read.Through.Values[0]).Ticks);

            var snapshot = new RunReadBounds("AuditLogs2", 3, OutputKind.Snapshot, null, null, ["id"], null, new OrderKey([Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")]));
            Assert.Equal(snapshot.Through, RunReadBounds.Parse(snapshot.ToJson()).Through);
            Assert.Null(RunReadBounds.Parse(snapshot.ToJson()).After);

            var point = new RunResumePoint(["DateTime", "id"], export.Through);
            var parsed = RunResumePoint.Parse(point.ToJson());
            Assert.Equal(export.Through, parsed.AfterIn(["DateTime", "id"]));
            // A release that pages the table another way refuses the point.
            Assert.Contains("this release reads the table in (id)", Assert.Throws<InvalidDataException>(() => parsed.AfterIn(["id"])).Message);
        }

        [Theory]
        [InlineData("kind", "stream", "isn't a run's")]
        [InlineData("version", 1, "layout 1")]
        [InlineData("version", 3, "layout 3")]
        [InlineData("period_start", null, "inconsistent")]
        [InlineData("period_from", "2024-12-31T23:59:59.9999999Z", "inconsistent")]
        [InlineData("period_to_inclusive", null, "exactly when the period has an end")]
        [InlineData("period_to_inclusive", true, "inconsistent")]
        [InlineData("period_to_inclusive", 1, "isn't true, false or null")]
        [InlineData("stamp_from", "2025-01-01T00:00:00.0000000Z", "one end of a stamp range")]
        [InlineData("note", 1, "doesn't know: note")]
        public void AChunksBounds_ThisReleaseDidntWrite_AreRefused(string field, object value, string message)
        {
            var bounds = JsonNode.Parse(Export().ToJson()).AsObject();
            bounds[field] = Json(value);
            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => RunReadBounds.Parse(bounds.ToJsonString())).Message);
        }

        static JsonNode Json(object value) => value switch
        {
            null => null,
            string text => JsonValue.Create(text),
            bool flag => JsonValue.Create(flag),
            _ => JsonValue.Create((int)value),
        };

        static readonly StampRange RepairStamps = new(Utc(2025, 3, 2, 4), Utc(2025, 3, 2, 5, 1));

        static RunReadBounds Repair(KeyRange period) => new("LogRecords2", 9, OutputKind.Repair, null, period, ["DateTime", "id"], new OrderKey([Utc(2025, 3, 1, 4, 1), 41L]), new OrderKey([Utc(2025, 3, 1, 4, 2), 42L]), RepairStamps);

        [Fact]
        public void ARepairChunksBounds_KeepTheirStamps_AndWhetherTheirPeriodsEndIsInclusive()
        {
            var slice = Repair(new KeyRange(new KeyBound(Utc(2025, 3, 1, 4), true), new KeyBound(Utc(2025, 3, 1, 5), false)));
            var last = Repair(KeyRange.Closed(Utc(2025, 3, 1, 4), Utc(2025, 3, 1, 4, 9_999_999)));
            var whole = new RunReadBounds("Devices2", 4, OutputKind.Repair, null, null, ["id"], null, new OrderKey([12L]), RepairStamps);
            foreach (var bounds in new[] { slice, last, whole })
            {
                var read = RunReadBounds.Parse(bounds.ToJson());
                Assert.Equal(bounds.ToJson(), read.ToJson());
                Assert.Equal(bounds.Period, read.Period);
                Assert.Equal(RepairStamps, read.Stamps);
                Assert.Equal(OutputKind.Repair, read.Kind);
            }
            Assert.False(RunReadBounds.Parse(slice.ToJson()).Period!.To!.Value.Inclusive);
            Assert.True(RunReadBounds.Parse(last.ToJson()).Period!.To!.Value.Inclusive);
            Assert.Equal(Utc(2025, 3, 1, 4, 9_999_999).Ticks, RunReadBounds.Parse(last.ToJson()).Period!.To!.Value.Value.Ticks);
            Assert.Equal(Utc(2025, 3, 2, 5, 1).Ticks, RunReadBounds.Parse(slice.ToJson()).Stamps!.Value.To.Ticks);

            // An export's and a snapshot's carry neither.
            var export = JsonNode.Parse(Export().ToJson()).AsObject();
            Assert.False(export["period_to_inclusive"]!.GetValue<bool>());
            Assert.Null(export["stamp_from"]);
            Assert.Null(export["stamp_to"]);
            var snapshot = JsonNode.Parse(new RunReadBounds("AuditLogs2", 3, OutputKind.Snapshot, null, null, ["id"], null, new OrderKey([5L])).ToJson()).AsObject();
            Assert.Null(snapshot["period_to_inclusive"]);
            Assert.Null(RunReadBounds.Parse(snapshot.ToJsonString()).Stamps);
        }

        [Fact]
        public void ARepairChunksStatement_ReadsItsPeriod_WithinItsStamps()
        {
            var table = TableDeclarations.All.Single(candidate => candidate.TableName == "LogRecords2");
            var last = Repair(KeyRange.Closed(Utc(2025, 3, 1, 4), Utc(2025, 3, 1, 4, 9_999_999)));
            var statement = last.Statement(table);
            Assert.Equal(ReadShape.Paged, statement.Shape);
            Assert.Equal(RepairStamps, statement.Stamps);
            Assert.Equal(last.Period, statement.Keys);
            Assert.Equal(last.After, statement.After);
            Assert.Equal(last.Through, statement.Through);
            Assert.Null(statement.Limit);
            Assert.Null(Export().Statement(table).Stamps);
        }

        [Fact]
        public void ARepairChunksBounds_ThatCantBe_AreNeverWritten()
        {
            var slice = Repair(new KeyRange(new KeyBound(Utc(2025, 3, 1, 4), true), new KeyBound(Utc(2025, 3, 1, 5), false)));
            slice.Validate();
            // A repair's name has no period; its period starts, inclusive, and ends; it reads within its stamps.
            Assert.Throws<ArgumentException>(() => (slice with { PeriodStart = Utc(2025, 3, 1) }).ToJson());
            Assert.Throws<ArgumentException>(() => (slice with { Period = slice.Period! with { From = new KeyBound(Utc(2025, 3, 1, 4), false) } }).ToJson());
            Assert.Throws<ArgumentException>(() => (slice with { Period = slice.Period! with { From = null } }).ToJson());
            Assert.Throws<ArgumentException>(() => (slice with { Period = slice.Period! with { To = null } }).ToJson());
            Assert.Throws<ArgumentException>(() => (slice with { Stamps = null }).ToJson());
            Assert.Throws<ArgumentException>(() => (slice with { Stamps = new StampRange(RepairStamps.To, RepairStamps.From) }).ToJson());
            (slice with { Stamps = new StampRange(RepairStamps.From, RepairStamps.From) }).Validate();
            // Only a repair's carry stamps.
            Assert.Contains("not this export chunk", Assert.Throws<ArgumentException>(() => (Export() with { Stamps = RepairStamps }).ToJson()).Message);
            Assert.Throws<ArgumentException>(() => new RunReadBounds("AuditLogs2", 3, OutputKind.Snapshot, null, null, ["id"], null, new OrderKey([5L]), RepairStamps).ToJson());

            // Nor read: a repair's stored without its stamps, or with its period's end inclusive and no end.
            var stored = JsonNode.Parse(slice.ToJson()).AsObject();
            stored["stamp_from"] = null;
            stored["stamp_to"] = null;
            Assert.Contains("within its stamps", Assert.Throws<InvalidDataException>(() => RunReadBounds.Parse(stored.ToJsonString())).Message);
            stored = JsonNode.Parse(slice.ToJson()).AsObject();
            stored["period_to"] = null;
            Assert.Contains("exactly when the period has an end", Assert.Throws<InvalidDataException>(() => RunReadBounds.Parse(stored.ToJsonString())).Message);
        }

        [Fact]
        public void AResumePoint_ThisReleaseDidntWrite_IsRefused()
        {
            var point = JsonNode.Parse(new RunResumePoint(["DateTime", "id"], Export().Through).ToJson()).AsObject();
            point["version"] = 2;
            Assert.Contains("layout 2", Assert.Throws<InvalidDataException>(() => RunResumePoint.Parse(point.ToJsonString())).Message);
            point["version"] = 1;
            point["note"] = 1;
            Assert.Contains("doesn't know: note", Assert.Throws<InvalidDataException>(() => RunResumePoint.Parse(point.ToJsonString())).Message);
            point.Remove("note");
            point["after"] = new JsonArray();
            Assert.Throws<InvalidDataException>(() => RunResumePoint.Parse(point.ToJsonString()));
        }

        [Fact]
        public void AChunksBounds_ThatCantBe_AreNeverWritten()
        {
            var export = Export();
            Assert.Throws<ArgumentException>(() => (export with { Period = null }).ToJson());
            Assert.Throws<ArgumentException>(() => (export with { Period = export.Period with { To = new KeyBound(Utc(2025, 2, 1), true) } }).ToJson());
            Assert.Throws<ArgumentException>(() => (export with { Kind = OutputKind.Snapshot }).ToJson());
            Assert.Throws<ArgumentException>(() => (export with { Through = new OrderKey([41L]) }).ToJson());
            Assert.Throws<ArgumentException>(() => (export with { Kind = OutputKind.Stream }).ToJson());
            Assert.Throws<ArgumentException>(() => new RunResumePoint(["id"], new OrderKey([1L, 2L])).ToJson());
        }
    }
}
