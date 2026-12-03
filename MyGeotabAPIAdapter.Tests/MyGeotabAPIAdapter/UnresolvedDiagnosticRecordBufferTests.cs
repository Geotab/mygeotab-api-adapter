using Microsoft.Extensions.Time.Testing;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The <see cref="UnresolvedDiagnosticRecordBuffer{TItem}"/> that StatusDataProcessor2 and FaultDataProcessor2 hold their
    /// records in while their diagnostics aren't in the adapter database: its active clock, its age and capacity bounds, the
    /// diagnostics it gives up on, what a feed rollback drops, and the forced cache refresh throttle.
    /// </summary>
    public class UnresolvedDiagnosticRecordBufferTests
    {
        const string DiagnosticX = "diagnostic-x";
        const string DiagnosticY = "diagnostic-y";
        const string DiagnosticZ = "diagnostic-z";

        readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero));
        readonly UnresolvedDiagnosticRecordBuffer<string> buffer;

        public UnresolvedDiagnosticRecordBufferTests()
        {
            buffer = new UnresolvedDiagnosticRecordBuffer<string>(time);
            // The first call only starts the active clock.
            buffer.Advance();
        }

        /// <summary>
        /// Runs <paramref name="minutes"/> of active time through the buffer, two minutes (the most one iteration counts) at a
        /// time.
        /// </summary>
        void AdvanceActiveMinutes(int minutes)
        {
            for (var step = 0; step < minutes / 2; step++)
            {
                time.Advance(TimeSpan.FromMinutes(2));
                buffer.Advance();
            }
        }

        void AddRecords(string diagnosticIdString, int count, long feedVersion = 100, string prefix = null)
        {
            for (var index = 0; index < count; index++)
            {
                var recordId = $"{prefix ?? diagnosticIdString}-{index}";
                buffer.Add(recordId, diagnosticIdString, recordId, feedVersion);
            }
        }

        [Fact]
        public void Advance_AddsTheTimeBetweenCalls_CappedAtTwoMinutesEach()
        {
            Assert.Equal(TimeSpan.Zero, buffer.ActiveTime);

            time.Advance(TimeSpan.FromMinutes(1));
            buffer.Advance();
            Assert.Equal(TimeSpan.FromMinutes(1), buffer.ActiveTime);

            // A maintenance pause or an outage counts as at most two minutes.
            time.Advance(TimeSpan.FromHours(5));
            buffer.Advance();
            Assert.Equal(TimeSpan.FromMinutes(3), buffer.ActiveTime);

            time.Advance(TimeSpan.FromSeconds(30));
            buffer.Advance();
            Assert.Equal(TimeSpan.FromMinutes(3.5), buffer.ActiveTime);
        }

        [Fact]
        public void Supersede_ReturnsTheDeferralTimes_AndAddingWithThemKeepsTheAge()
        {
            buffer.Add("r1", DiagnosticX, "first copy", 100);
            AdvanceActiveMinutes(30);
            buffer.Add("r2", DiagnosticX, "other", 100);

            var superseded = buffer.Supersede(["r1", "not held"]);

            Assert.Equal(new[] { "r1" }, superseded.Keys);
            Assert.Equal(TimeSpan.Zero, superseded["r1"]);
            Assert.Equal(new[] { "r2" }, buffer.Entries.Select(entry => entry.RecordId));

            // Delivered again, still unresolved: held again with its first copy's age, so it expires 60 active minutes after
            // the first copy was deferred, not after the second.
            buffer.Add("r1", DiagnosticX, "second copy", 200, superseded["r1"]);
            Assert.Equal(new[] { "r1", "r2" }, buffer.Entries.Select(entry => entry.RecordId));
            Assert.Equal("second copy", buffer.Entries[0].Item);
            Assert.Equal(200, buffer.Entries[0].BatchFeedVersion);

            AdvanceActiveMinutes(30);
            Assert.Equal(new[] { "r1" }, buffer.RemoveExpired([]).Select(entry => entry.RecordId));
        }

        [Fact]
        public void RemoveExpired_AtExactlySixtyActiveMinutes_LeavesOutTheExcluded_AndGivesUpTheDiagnostics()
        {
            buffer.Add("a", DiagnosticX, "a", 100);
            buffer.Add("b", DiagnosticY, "b", 100);

            AdvanceActiveMinutes(58);
            Assert.Empty(buffer.RemoveExpired([]));

            AdvanceActiveMinutes(2);
            Assert.Equal(TimeSpan.FromMinutes(60), buffer.ActiveTime);
            var expired = buffer.RemoveExpired(["b"]);

            Assert.Equal(new[] { "a" }, expired.Select(entry => entry.RecordId));
            Assert.Equal(new[] { "b" }, buffer.Entries.Select(entry => entry.RecordId));
            Assert.True(buffer.IsGivenUp(DiagnosticX));
            Assert.False(buffer.IsGivenUp(DiagnosticY));
        }

        [Fact]
        public void TrimToCapacity_GivesUpTheDiagnosticWithTheMostRecords()
        {
            AddRecords(DiagnosticX, 30_000);
            AddRecords(DiagnosticY, 20_000);
            AddRecords(DiagnosticZ, 1);

            var trimmed = buffer.TrimToCapacity([]);

            Assert.Equal(new[] { (DiagnosticX, 30_000) }, trimmed.Select(group => (group.DiagnosticIdString, group.Removed.Count)));
            Assert.Equal(20_001, buffer.Count);
            Assert.True(buffer.IsGivenUp(DiagnosticX));
            Assert.False(buffer.IsGivenUp(DiagnosticY));
            Assert.False(buffer.IsGivenUp(DiagnosticZ));
        }

        [Fact]
        public void TrimToCapacity_GivesUpAnotherDiagnosticOnlyIfTheFirstIsNotEnough()
        {
            AddRecords(DiagnosticX, 30_000);
            AddRecords(DiagnosticY, 30_000);
            AddRecords(DiagnosticZ, 30_000);

            var trimmed = buffer.TrimToCapacity([]);

            // Equal counts: the diagnostics are taken in ordinal order.
            Assert.Equal(new[] { (DiagnosticX, 30_000), (DiagnosticY, 30_000) }, trimmed.Select(group => (group.DiagnosticIdString, group.Removed.Count)));
            Assert.Equal(30_000, buffer.Count);
            Assert.All(buffer.Entries, entry => Assert.Equal(DiagnosticZ, entry.DiagnosticIdString));
        }

        [Fact]
        public void TrimToCapacity_DoesNotCountTheRecordsBeingWritten()
        {
            AddRecords(DiagnosticX, 30_000);
            AddRecords(DiagnosticY, 20_001);
            AddRecords(DiagnosticZ, 1);
            var beingWritten = buffer.Entries.Where(entry => entry.DiagnosticIdString == DiagnosticX).Select(entry => entry.RecordId).ToList();

            var trimmed = buffer.TrimToCapacity(beingWritten);

            Assert.Empty(trimmed);
            Assert.Equal(50_002, buffer.Count);
            Assert.False(buffer.IsGivenUp(DiagnosticX));
        }

        /// <summary>
        /// The diagnostic with the most records has only records being written: the trim gives up the diagnostic with the
        /// most records not being written, and leaves the others alone. Choosing among all records instead would remove
        /// nothing and never end, so the trim runs on another thread, under the test's timeout.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task TrimToCapacity_TheLargestDiagnosticIsAllBeingWritten_GivesUpTheLargestOfTheRest()
        {
            AddRecords(DiagnosticX, 40_000);
            AddRecords(DiagnosticY, 30_000);
            AddRecords(DiagnosticZ, 20_001);
            var beingWritten = buffer.Entries.Where(entry => entry.DiagnosticIdString == DiagnosticX).Select(entry => entry.RecordId).ToList();

            var trimmed = await Task.Run(() => buffer.TrimToCapacity(beingWritten), TestContext.Current.CancellationToken);

            Assert.Equal(new[] { (DiagnosticY, 30_000) }, trimmed.Select(group => (group.DiagnosticIdString, group.Removed.Count)));
            Assert.Equal(40_000, buffer.Entries.Count(entry => entry.DiagnosticIdString == DiagnosticX));
            Assert.Equal(20_001, buffer.Entries.Count(entry => entry.DiagnosticIdString == DiagnosticZ));
            Assert.False(buffer.IsGivenUp(DiagnosticX));
        }

        [Theory]
        [InlineData(99L, true)]
        [InlineData(100L, false)]
        [InlineData(101L, false)]
        [InlineData(null, true)]
        [InlineData(0L, true)]
        [InlineData(-1L, true)]
        public void DropFromBatchesAfter_DropsTheRecordsFromLaterBatches_OrAllWithNoSavedVersion(long? savedFeedVersion, bool dropped)
        {
            buffer.Add("r", DiagnosticX, "r", 100);

            var droppedCount = buffer.DropFromBatchesAfter(savedFeedVersion);

            Assert.Equal(dropped ? 1 : 0, droppedCount);
            Assert.Equal(dropped ? 0 : 1, buffer.Count);
        }

        [Fact]
        public void DropFromBatchesAfter_KeepsTheRecordsFromBatchesAtOrBeforeTheSavedVersion()
        {
            AddRecords(DiagnosticX, 1, feedVersion: 100, prefix: "v100");
            AddRecords(DiagnosticX, 1, feedVersion: 200, prefix: "v200");
            AddRecords(DiagnosticX, 1, feedVersion: 300, prefix: "v300");

            Assert.Equal(1, buffer.DropFromBatchesAfter(200));
            Assert.Equal(new[] { "v100-0", "v200-0" }, buffer.Entries.Select(entry => entry.RecordId));
        }

        [Fact]
        public void CountFromBatchesAtOrBefore_CountsTheRecordsTheFeedWontFetchAgain_AndNoneWithNothingSaved()
        {
            AddRecords(DiagnosticX, 1, feedVersion: 100, prefix: "v100");
            AddRecords(DiagnosticX, 1, feedVersion: 200, prefix: "v200");
            AddRecords(DiagnosticX, 1, feedVersion: 300, prefix: "v300");

            Assert.Equal(2, buffer.CountFromBatchesAtOrBefore(200));
            Assert.Equal(3, buffer.CountFromBatchesAtOrBefore(300));
            Assert.Equal(0, buffer.CountFromBatchesAtOrBefore(50));
            // Nothing saved yet in this process: after a restart, the feed fetches every held record again.
            Assert.Equal(0, buffer.CountFromBatchesAtOrBefore(null));
            Assert.Equal(3, buffer.Count);
        }

        [Fact]
        public void IsGivenUp_EachCheckRenewsTheMemory_WhichEndsAnActiveHourAfterTheLast()
        {
            buffer.Add("a", DiagnosticX, "a", 100);
            AdvanceActiveMinutes(60);
            buffer.RemoveExpired([]);

            // 58 minutes after it was given up, then 58 after that check: 116 after it was given up, still remembered.
            AdvanceActiveMinutes(58);
            Assert.True(buffer.IsGivenUp(DiagnosticX));
            AdvanceActiveMinutes(58);
            Assert.True(buffer.IsGivenUp(DiagnosticX));

            // An active hour after the last check: forgotten.
            AdvanceActiveMinutes(60);
            Assert.False(buffer.IsGivenUp(DiagnosticX));
            Assert.False(buffer.IsGivenUp(DiagnosticX));
        }

        [Fact]
        public void IsGivenUp_ADiagnosticNeverGivenUp_IsNot()
        {
            Assert.False(buffer.IsGivenUp(DiagnosticX));
        }

        [Fact]
        public void IsForcedCacheRefreshDue_AtMostOnceAMinute_OnTheRealClock()
        {
            Assert.True(buffer.IsForcedCacheRefreshDue());
            buffer.RecordForcedCacheRefresh();
            Assert.False(buffer.IsForcedCacheRefreshDue());

            // The real clock, not the active one: no iteration runs meanwhile.
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.False(buffer.IsForcedCacheRefreshDue());
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(buffer.IsForcedCacheRefreshDue());
        }
    }
}
