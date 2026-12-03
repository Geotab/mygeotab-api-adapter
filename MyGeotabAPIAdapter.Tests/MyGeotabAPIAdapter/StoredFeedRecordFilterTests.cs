using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="StoredFeedRecordFilter"/>: which rows of a batch the recovery after a duplicate key writes, and what it
    /// logs.
    /// </summary>
    public class StoredFeedRecordFilterTests
    {
        sealed record Row(long Id, string GeotabId);

        sealed record GuidRow(Guid Id, string GeotabId);

        static readonly Logger Logger = LogManager.GetLogger(typeof(StoredFeedRecordFilterTests).FullName);

        static List<Row> Rows(params long[] ids) => ids.Select(id => new Row(id, $"b{id}")).ToList();

        [Fact]
        public void Filter_KeepsTheFirstRowOfEachIdNotStored_InOrder()
        {
            var rows = Rows(3, 1, 2);

            var result = StoredFeedRecordFilter.Filter(rows, row => row.Id, new HashSet<long>());

            Assert.Equal(rows, result.KeptRows);
            Assert.Equal(new long[] { 1, 2, 3 }, result.KeptIds.Order());
            Assert.Empty(result.SkippedRows);
            Assert.Equal((0, 0, 3), (result.StoredCount, result.RepeatedCount, result.TotalCount));
        }

        [Fact]
        public void Filter_SkipsStoredIds_AndCountsThem()
        {
            var rows = Rows(1, 2, 3, 4);

            var result = StoredFeedRecordFilter.Filter(rows, row => row.Id, new HashSet<long> { 2, 4, 99 });

            Assert.Equal(new long[] { 1, 3 }, result.KeptRows.Select(row => row.Id));
            Assert.Equal(new long[] { 1, 3 }, result.KeptIds.Order());
            Assert.Equal(new long[] { 2, 4 }, result.SkippedRows.Select(row => row.Id));
            Assert.Equal((2, 0, 4), (result.StoredCount, result.RepeatedCount, result.TotalCount));
        }

        /// <summary>
        /// One Id twice in a batch can't come from the feed, which keys a batch by Id; if it did, the first copy is the one
        /// written, as the first written would have been, and the later one is skipped.
        /// </summary>
        [Fact]
        public void Filter_SkipsALaterRowWithAnIdAlreadySeen_AsRepeated()
        {
            var first = new Row(1, "first");
            var later = new Row(1, "later");
            var storedFirst = new Row(2, "stored first");
            var storedLater = new Row(2, "stored later");

            var result = StoredFeedRecordFilter.Filter(new List<Row> { first, storedFirst, later, storedLater }, row => row.Id, new HashSet<long> { 2 });

            Assert.Same(first, Assert.Single(result.KeptRows));
            Assert.Equal(new[] { storedFirst, later, storedLater }, result.SkippedRows);
            Assert.Equal((1, 2, 4), (result.StoredCount, result.RepeatedCount, result.TotalCount));
        }

        [Fact]
        public void Filter_WorksOnGuidIds()
        {
            var stored = Guid.NewGuid();
            var kept = Guid.NewGuid();
            var rows = new List<GuidRow> { new(stored, "a1"), new(kept, "a2") };

            var result = StoredFeedRecordFilter.Filter(rows, row => row.Id, new HashSet<Guid> { stored });

            Assert.Equal(new[] { "a2" }, result.KeptRows.Select(row => row.GeotabId));
            Assert.Equal(new[] { kept }, result.KeptIds);
            Assert.Equal(1, result.StoredCount);
        }

        [Fact]
        public void KeepFirstOfKeptIds_KeepsOneCompanionPerKeptId_InOrder()
        {
            var companions = new List<Row> { new(3, "c3"), new(1, "c1"), new(3, "c3 again"), new(2, "c2") };

            var kept = StoredFeedRecordFilter.KeepFirstOfKeptIds(companions, companion => companion.Id, new HashSet<long> { 1, 3 });

            Assert.Equal(new[] { "c3", "c1" }, kept.Select(companion => companion.GeotabId));
        }

        [Fact]
        public void CheckingMessage_SaysWhatFailedAndWhatIsChecked()
        {
            Assert.Equal("The write of a batch of 5 FaultData record(s) failed on a duplicate key. Checking which of them are already in the adapter database's FaultData2 table, to write the others.",
                StoredFeedRecordFilter.CheckingMessage("FaultData", "FaultData2", 5));
        }

        [Fact]
        public void LogSkipped_ListsTenIdsAndCountsTheRest()
        {
            using var log = new LogLineCapture(typeof(StoredFeedRecordFilterTests));
            var rows = Rows(Enumerable.Range(1, 15).Select(id => (long)id).ToArray());
            var result = StoredFeedRecordFilter.Filter(rows, row => row.Id, new HashSet<long>(Enumerable.Range(1, 12).Select(id => (long)id)));

            StoredFeedRecordFilter.LogSkipped(Logger, "LogRecord", result, row => row.GeotabId);

            Assert.Equal(new[] { "WARN|12 of 15 LogRecord records were already in the database and were skipped (MyGeotab sent them again); the others were written. Skipped: b1, b2, b3, b4, b5, b6, b7, b8, b9, b10 and 2 more." }, log.Lines);
        }

        [Fact]
        public void LogSkipped_CountsRecordsRepeatedInTheBatch()
        {
            using var log = new LogLineCapture(typeof(StoredFeedRecordFilterTests));
            var result = StoredFeedRecordFilter.Filter(Rows(1, 2, 2, 3), row => row.Id, new HashSet<long> { 1 });

            StoredFeedRecordFilter.LogSkipped(Logger, "StatusData", result, row => row.GeotabId);

            Assert.Equal(new[] { "WARN|2 of 4 StatusData records were already in the database or appeared more than once in the batch (1) and were skipped (MyGeotab sent them again); the others were written. Skipped: b1, b2." }, log.Lines);
        }

        [Fact]
        public void LogSkipped_WhenEveryRecordWasStored_SaysSoWithBothCauses_AndNamesThem()
        {
            using var log = new LogLineCapture(typeof(StoredFeedRecordFilterTests));
            var result = StoredFeedRecordFilter.Filter(Rows(1, 2), row => row.Id, new HashSet<long> { 1, 2 });

            StoredFeedRecordFilter.LogSkipped(Logger, "FaultData", result, row => row.GeotabId);

            Assert.Equal(new[] { "WARN|All 2 FaultData records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: b1, b2." }, log.Lines);
        }

        [Fact]
        public void LogSkipped_WhenEveryRecordWasStored_ListsTenIdsAndCountsTheRest()
        {
            using var log = new LogLineCapture(typeof(StoredFeedRecordFilterTests));
            var ids = Enumerable.Range(1, 12).Select(id => (long)id).ToArray();
            var result = StoredFeedRecordFilter.Filter(Rows(ids), row => row.Id, new HashSet<long>(ids));

            StoredFeedRecordFilter.LogSkipped(Logger, "FaultData", result, row => row.GeotabId);

            Assert.Equal(new[] { "WARN|All 12 FaultData records in this batch were already in the database (MyGeotab sent them again, or an earlier attempt was committed although it was reported as failed) and were skipped. Skipped: b1, b2, b3, b4, b5, b6, b7, b8, b9, b10 and 2 more." }, log.Lines);
        }

        /// <summary>
        /// With Debug on, one more line names the skipped records, at most 1,000 of them, however large the batch.
        /// </summary>
        [Fact]
        public void LogSkipped_WithDebugOn_NamesAThousandIdsAndCountsTheRest()
        {
            using var log = new LogLineCapture(LogLevel.Debug, typeof(StoredFeedRecordFilterTests));
            var rows = Rows(Enumerable.Range(1, 1_250).Select(id => (long)id).ToArray());
            var result = StoredFeedRecordFilter.Filter(rows, row => row.Id, new HashSet<long>(Enumerable.Range(1, 1_200).Select(id => (long)id)));

            StoredFeedRecordFilter.LogSkipped(Logger, "LogRecord", result, row => row.GeotabId);

            const string prefix = "DEBUG|LogRecord record(s) skipped because they were already stored: ";
            const string suffix = " and 200 more.";
            var debugLine = Assert.Single(log.Lines, line => line.StartsWith("DEBUG|"));
            Assert.StartsWith(prefix, debugLine);
            Assert.EndsWith(suffix, debugLine);
            var named = debugLine[prefix.Length..^suffix.Length].Split(", ");
            Assert.Equal(Enumerable.Range(1, 1_000).Select(id => $"b{id}"), named);
        }

        /// <summary>
        /// The conflicting row was gone by the time of the lookup: nothing is skipped, and the line says the error didn't recur.
        /// </summary>
        [Fact]
        public void LogSkipped_WhenNothingWasSkipped_SaysTheErrorDidNotRecur()
        {
            using var log = new LogLineCapture(typeof(StoredFeedRecordFilterTests));
            var result = StoredFeedRecordFilter.Filter(Rows(1, 2, 3), row => row.Id, new HashSet<long>());

            StoredFeedRecordFilter.LogSkipped(Logger, "LogRecord", result, row => row.GeotabId);

            Assert.Equal(new[] { "WARN|The LogRecord batch's duplicate key error did not recur; all 3 records were written." }, log.Lines);
        }
    }
}
