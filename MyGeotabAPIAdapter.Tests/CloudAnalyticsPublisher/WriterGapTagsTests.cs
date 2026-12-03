using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A writer-gap repair's tag: the highest position its stream used before the cycle is the highest of its cursor, the
    /// marker's last consumed entry of it, its table's highest published run tag, and its table's unfinished runs' tags,
    /// each counting alone, another table's none; and the tag is the stream's highest id once it's above that, else none.
    /// </summary>
    public class WriterGapTagsTests
    {
        static readonly GcapStream LogRecords = GcapStreamCatalog.GetByTableName("LogRecords2");

        static ExportRunRow Run(string table, long tag) =>
            new(table, 4, RunKind.Export, RunReasons.FirstStart, null, 20261022091500, tag, null, null, null, null, null, null, null, 1, 0, RunState.Running, new DateTime(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc), null);

        [Fact]
        public void TheUsedPosition_IsTheHighestOfTheCursor_TheMarkersEntry_ThePublishedTag_AndTheRunsTags_OfItsTableAlone()
        {
            // The sample marker: LogRecords2's last consumed entry 811 and published tag 790; StatusData2's entry 812.
            var marker = MarkerContentTests.Sample();
            var noEntry = MarkerContentTests.Sample((streams, _) => streams.Remove("LogRecords2"));
            var neither = MarkerContentTests.Sample((streams, runs) => { streams.Remove("LogRecords2"); runs.Remove("LogRecords2"); });
            var untagged = MarkerContentTests.Sample((streams, runs) => { streams.Remove("LogRecords2"); runs["LogRecords2"] = runs["LogRecords2"] with { MaxTag = null, MaxTagFingerprint = null }; });
            IReadOnlyList<ExportRunRow> others = [Run("StatusData2", 999), Run("LogRecords2", 0)];

            Assert.Equal(900, WriterGapTags.UsedPosition(LogRecords, marker, 900, others));
            Assert.Equal(811, WriterGapTags.UsedPosition(LogRecords, marker, 100, others));
            Assert.Equal(790, WriterGapTags.UsedPosition(LogRecords, noEntry, 100, others));
            Assert.Equal(950, WriterGapTags.UsedPosition(LogRecords, marker, 100, [.. others, Run("LogRecords2", 950)]));
            Assert.Equal(100, WriterGapTags.UsedPosition(LogRecords, untagged, 100, others));
            Assert.Equal(0, WriterGapTags.UsedPosition(LogRecords, neither, 0, others));
            Assert.Equal(0, WriterGapTags.UsedPosition(LogRecords, neither, 0, []));
        }

        [Fact]
        public void TheTag_IsTheStreamsHighestId_OnceAboveTheUsedPosition()
        {
            Assert.Equal(101, WriterGapTags.Release(101, 100));
            Assert.Null(WriterGapTags.Release(100, 100));
            Assert.Null(WriterGapTags.Release(99, 100));
            Assert.Null(WriterGapTags.Release(null, 0));
            Assert.Equal(1, WriterGapTags.Release(1, 0));
        }
    }
}
