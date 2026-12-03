using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Purge summaries into repairs: one per window of a summary's key ranges, each over its stamps, the first carrying the
    /// summary's details; one over its keys when it has no key ranges, or ones that can't be read; a reference table's over
    /// its stamps alone. A summary at or below its stream's cursor as it was before the summary was written, or a
    /// partitioned table's with no keys, is consumed without a repair; so is a switched-off table's, a partitioned table's
    /// lowest key, or lowest window start, becoming its skipped key; another service's is left. Catalog order, then
    /// summary, then window.
    /// </summary>
    public sealed class PurgeRepairsTests
    {
        static readonly DateTime StampMin = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);
        static readonly DateTime StampMax = new(2026, 9, 20, 10, 0, 0, DateTimeKind.Utc);
        static readonly IReadOnlyList<string> AllOn = TableDeclarations.All.Select(table => table.TableName).ToList();
        static readonly Dictionary<(string TableName, string ServiceId), long> NoCursors = new();

        static DateTime Key(int day) => new(2026, 9, day, 0, 0, 0, DateTimeKind.Utc);

        static string Ranges(params (DateTime Min, DateTime Max)[] windows) => GcapManifestPurger.FormatKeyRanges(windows);

        static PurgeSummaryRow Summary(long id, string table, long first, long last, DateTime? keyMin, DateTime? keyMax, string keyRanges) =>
            new(id, table, GcapStreamCatalog.GetByTableName(table).ServiceId, first, last, 3, 1200, StampMin, StampMax, keyMin, keyMax, keyRanges);

        static Dictionary<(string TableName, string ServiceId), long> Cursor(string table, long id) =>
            new() { [(table, GcapStreamCatalog.GetByTableName(table).ServiceId)] = id };

        static List<(string Table, DateTime? KeyMin, DateTime? KeyMax, DateTime? StampMin, DateTime? StampMax)> Bounds(PurgeRepairPlan plan) =>
            plan.Requests.Select(request => (request.TableName, request.KeyMin, request.KeyMax, request.StampMin, request.StampMax)).ToList();

        [Fact]
        public void EachWindowOfASummarysKeyRanges_IsARepairOverItsStamps_TheFirstCarryingTheSummarysDetails()
        {
            var plan = PurgeRepairs.Plan([Summary(7, "LogRecords2", 41, 45, Key(1), Key(9), Ranges((Key(1), Key(2)), (Key(5), Key(5)), (Key(8), Key(9))))], NoCursors, AllOn);

            Assert.Equal([7L], plan.ConsumedSummaryIds);
            Assert.Empty(plan.Dropped);
            Assert.Equal([("LogRecords2", Key(1), Key(2), StampMin, StampMax), ("LogRecords2", Key(5), Key(5), StampMin, StampMax), ("LogRecords2", Key(8), Key(9), StampMin, StampMax)], Bounds(plan));
            Assert.All(plan.Requests, request =>
            {
                request.Validate();
                Assert.Equal((RunKind.Repair, RunReasons.PurgeSummary), (request.Kind, request.Reason));
                Assert.Null(request.RequestId);
                Assert.Null(request.CutoffFrom);
                Assert.Null(request.NextPeriodStart);
                Assert.False(request.TagFixedWhenReading);
            });
            Assert.Equal([false, true, true], plan.Requests.Select(request => request.GapDetail == null));

            using var detail = JsonDocument.Parse(plan.Requests[0].GapDetail);
            var root = detail.RootElement;
            Assert.Equal(["source", "summary", "first_manifest_id", "last_manifest_id", "batches", "rows", "stamp_min", "stamp_max", "key_min", "key_max", "windows"], root.EnumerateObject().Select(property => property.Name));
            Assert.Equal("purge summary", root.GetProperty("source").GetString());
            Assert.Equal([7L, 41L, 45L, 3L, 1200L, 3L], new[] { "summary", "first_manifest_id", "last_manifest_id", "batches", "rows", "windows" }.Select(name => root.GetProperty(name).GetInt64()));
            Assert.Equal([StampMin, StampMax, Key(1), Key(9)], new[] { "stamp_min", "stamp_max", "key_min", "key_max" }.Select(name => StoredJson.Time(root, name, "The gap")));
        }

        [Theory]
        [InlineData(44L, false)]
        [InlineData(45L, true)]
        [InlineData(46L, true)]
        public void ASummaryAtOrBelowItsStreamsCursor_IsConsumedWithoutARepair(long cursor, bool dropped)
        {
            var summary = Summary(7, "LogRecords2", 41, 45, Key(1), Key(2), null);

            var plan = PurgeRepairs.Plan([summary], Cursor("LogRecords2", cursor), AllOn);

            Assert.Equal([7L], plan.ConsumedSummaryIds);
            if (dropped)
            {
                Assert.Empty(plan.Requests);
                Assert.Equal([(summary, "its batches were all at or below the stream's cursor before it was written, so their rows were published")], plan.Dropped);
            }
            else
            {
                Assert.Equal([("LogRecords2", Key(1), Key(2), StampMin, StampMax)], Bounds(plan));
                Assert.Empty(plan.Dropped);
            }
        }

        [Fact]
        public void APartitionedTablesSummaryWithNoKeys_IsConsumedWithoutARepair()
        {
            var summary = Summary(3, "StatusData2", 50, 52, null, null, null);

            var plan = PurgeRepairs.Plan([summary], NoCursors, AllOn);

            Assert.Equal([3L], plan.ConsumedSummaryIds);
            Assert.Empty(plan.Requests);
            Assert.Equal([(summary, "its batches wrote no row with a key, so there's nothing to read again")], plan.Dropped);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AReferenceTablesSummary_IsOneRepairOverItsStampsAlone(bool withKeys)
        {
            // A reference table has no partition key, so any keys a summary of it held would mean nothing.
            var plan = PurgeRepairs.Plan([withKeys ? Summary(5, "Devices2", 6, 7, Key(1), Key(9), Ranges((Key(1), Key(2)))) : Summary(5, "Devices2", 6, 7, null, null, null)], NoCursors, AllOn);

            Assert.Equal([("Devices2", (DateTime?)null, (DateTime?)null, (DateTime?)StampMin, (DateTime?)StampMax)], Bounds(plan));
            plan.Requests[0].Validate();
            using var detail = JsonDocument.Parse(plan.Requests[0].GapDetail);
            Assert.Equal(1, detail.RootElement.GetProperty("windows").GetInt32());
            Assert.Equal([5L], plan.ConsumedSummaryIds);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("[]")]
        [InlineData("not json")]
        [InlineData("{}")]
        [InlineData("[1]")]
        [InlineData("[{\"KeyMin\":\"2026-09-02T00:00:00.0000000Z\"}]")]
        [InlineData("[{\"KeyMin\":null,\"KeyMax\":\"2026-09-02T00:00:00.0000000Z\"}]")]
        [InlineData("[{\"KeyMin\":1,\"KeyMax\":2}]")]
        [InlineData("[{\"KeyMin\":\"2026-09-02\",\"KeyMax\":\"2026-09-03\"}]")]
        [InlineData("[{\"KeyMin\":\"2026-09-03T00:00:00.0000000Z\",\"KeyMax\":\"2026-09-02T00:00:00.0000000Z\"}]")]
        public void WithNoKeyRanges_OrOnesThatCantBeRead_ASummarysRepairReadsFromItsLowestKeyToItsHighest(string keyRanges)
        {
            var plan = PurgeRepairs.Plan([Summary(7, "LogRecords2", 41, 45, Key(1), Key(9), keyRanges)], NoCursors, AllOn);

            Assert.Equal([("LogRecords2", Key(1), Key(9), StampMin, StampMax)], Bounds(plan));
            using var detail = JsonDocument.Parse(plan.Requests[0].GapDetail);
            Assert.Equal(1, detail.RootElement.GetProperty("windows").GetInt32());
        }

        [Fact]
        public void AnotherServicesSummary_AndAnUnknownTablesSummary_AreLeft_WhateverTheSwitches()
        {
            var plan = PurgeRepairs.Plan(
            [
                Summary(1, "LogRecords2", 41, 45, Key(1), Key(2), null) with { ServiceId = "SomeOtherProcessor2" },
                Summary(2, "StatusData2", 41, 45, Key(1), Key(2), null) with { ServiceId = "SomeOtherProcessor2" },
                Summary(3, "LogRecords2", 41, 45, Key(1), Key(2), null) with { TableName = "NoSuchTable2" },
                Summary(4, "Devices2", 6, 7, null, null, null) with { TableName = "devices2" },
            ], NoCursors, AllOn.Where(table => table != "StatusData2").ToList());

            Assert.Empty(plan.Requests);
            Assert.Empty(plan.ConsumedSummaryIds);
            Assert.Empty(plan.Dropped);
            Assert.Empty(plan.SkippedKeys);
        }

        [Fact]
        public void ASwitchedOffTablesSummaries_AreConsumedWithoutARepair_TheLowestKeyKeptAsItsSkippedKey()
        {
            // StatusData2's: one keyed, one with key ranges and no keys of its own, one with the lowest key, one keyless,
            // all at or below its cursor; and Devices2's, a reference table's, keyed though it has no partitions.
            var keyed = Summary(2, "StatusData2", 41, 45, Key(5), Key(9), null);
            var ranged = Summary(5, "StatusData2", 46, 50, null, null, Ranges((Key(4), Key(6)), (Key(8), Key(9))));
            var lowest = Summary(6, "StatusData2", 51, 52, Key(3), Key(3), null);
            var keyless = Summary(8, "StatusData2", 53, 54, null, null, null);
            var devices = Summary(7, "Devices2", 6, 7, Key(1), Key(2), null);

            var plan = PurgeRepairs.Plan([devices, keyless, lowest, ranged, keyed], Cursor("StatusData2", 99), AllOn.Where(table => table is not ("StatusData2" or "Devices2")).ToList());

            Assert.Empty(plan.Requests);
            Assert.Equal([2L, 5L, 6L, 8L, 7L], plan.ConsumedSummaryIds);
            Assert.Equal([new TableEffect("StatusData2", Key(3))], plan.SkippedKeys);
            Assert.Equal(
            [
                (keyed, "its table is switched off, so its export starts at or before 2026-09-05T00:00:00.0000000Z once it's switched back on"),
                (ranged, "its table is switched off, so its export starts at or before 2026-09-04T00:00:00.0000000Z once it's switched back on"),
                (lowest, "its table is switched off, so its export starts at or before 2026-09-03T00:00:00.0000000Z once it's switched back on"),
                (keyless, "its table is switched off, and its batches wrote no row with a key"),
                (devices, "its table is switched off, and is snapshotted whole once it's switched back on"),
            ], plan.Dropped);
        }

        [Fact]
        public void Repairs_AreInCatalogOrder_ThenBySummary_ThenByWindow()
        {
            // Devices2 is a reference table, after every partitioned one; LogRecords2 is the first of those.
            var plan = PurgeRepairs.Plan(
            [
                Summary(1, "Devices2", 6, 7, null, null, null),
                Summary(9, "LogRecords2", 46, 50, Key(20), Key(21), null),
                Summary(4, "LogRecords2", 41, 45, Key(1), Key(9), Ranges((Key(8), Key(9)), (Key(1), Key(2)))),
                Summary(2, "StatusData2", 41, 45, Key(3), Key(4), null),
            ], NoCursors, AllOn);

            Assert.Equal([4L, 9L, 2L, 1L], plan.ConsumedSummaryIds);
            Assert.Equal(
            [
                ("LogRecords2", Key(1), Key(2), StampMin, StampMax),
                ("LogRecords2", Key(8), Key(9), StampMin, StampMax),
                ("LogRecords2", Key(20), Key(21), StampMin, StampMax),
                ("StatusData2", Key(3), Key(4), StampMin, StampMax),
                ("Devices2", null, null, StampMin, StampMax),
            ], Bounds(plan));
            Assert.Equal([4L, null, 9L, 2L, 1L], plan.Requests.Select(request => request.GapDetail == null ? (long?)null : JsonDocument.Parse(request.GapDetail).RootElement.GetProperty("summary").GetInt64()));
        }

        [Fact]
        public void TheKeyRangesTheAdaptersSafetyNetWrites_AreRead_InOrder_AsUtc()
        {
            var windows = new (DateTime Min, DateTime Max)[]
            {
                (new DateTime(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc).AddTicks(1), new DateTime(2026, 10, 3, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999)),
                (new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)),
                (new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)),
            };

            var read = PurgeRepairs.ParseKeyRanges(GcapManifestPurger.FormatKeyRanges(windows));

            Assert.Equal(windows.OrderBy(window => window.Min).Select(window => ((DateTime?)window.Min, (DateTime?)window.Max)), read);
            Assert.All(read, window => Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (window.Min.Value.Kind, window.Max.Value.Kind)));
        }

        [Theory]
        [InlineData("not json", typeof(JsonException))]
        [InlineData("{}", typeof(InvalidDataException))]
        [InlineData("[1]", typeof(InvalidDataException))]
        [InlineData("[{\"KeyMax\":\"2026-09-02T00:00:00.0000000Z\"}]", typeof(InvalidDataException))]
        [InlineData("[{\"KeyMin\":\"2026-09-02T00:00:00.0000000Z\",\"KeyMax\":null}]", typeof(InvalidDataException))]
        [InlineData("[{\"KeyMin\":\"2026-09-02T00:00:00.0000000Z\",\"KeyMax\":2}]", typeof(InvalidDataException))]
        [InlineData("[{\"KeyMin\":\"2026-09-02T00:00:00Z\",\"KeyMax\":\"2026-09-02T00:00:00.0000000Z\"}]", typeof(FormatException))]
        [InlineData("[{\"KeyMin\":\"2026-09-02T00:00:00.0000001Z\",\"KeyMax\":\"2026-09-02T00:00:00.0000000Z\"}]", typeof(InvalidDataException))]
        public void KeyRangesThatCantBeRead_AreRefused_AsTheFallbackExpects(string keyRanges, Type expected)
        {
            Assert.IsAssignableFrom(expected, Record.Exception(() => PurgeRepairs.ParseKeyRanges(keyRanges)));
        }
    }
}
