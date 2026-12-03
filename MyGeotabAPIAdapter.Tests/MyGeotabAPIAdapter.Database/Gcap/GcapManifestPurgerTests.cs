using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapManifestPurger"/>'s summaries and <see cref="GcapManifestPurgeSchedule"/>. A summary
    /// must cover everything its purged batches did, or the publisher's repair would miss rows.
    /// </summary>
    public class GcapManifestPurgerTests
    {
        static readonly DateTime T = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Unspecified);

        static GcapManifestPurger.ManifestRow Row(long id, string tableName, int recordCount, DateTime stamp, DateTime? keyMin = null, DateTime? keyMax = null, DateTime? bracketMin = null, DateTime? bracketMax = null)
        {
            return new GcapManifestPurger.ManifestRow
            {
                id = id,
                TableName = tableName,
                ServiceId = tableName == "Trips2" ? "TripProcessor2" : "DeviceProcessor2",
                RecordCount = recordCount,
                StampMin = stamp,
                StampMax = stamp.AddSeconds(5),
                BracketMin = bracketMin,
                BracketMax = bracketMax,
                KeyMin = keyMin,
                KeyMax = keyMax,
                IsExpired = true
            };
        }

        [Fact]
        public void Summarize_GivesOneSummaryPerStream_CoveringItsIdsCountsAndStampsWithBrackets()
        {
            var rows = new[]
            {
                Row(10, "Devices2", 3, T.AddMinutes(1), bracketMin: T.AddMinutes(-1)),
                Row(11, "Trips2", 5, T.AddMinutes(2), T.AddDays(-3), T.AddDays(-3).AddHours(1)),
                Row(12, "Devices2", 4, T.AddMinutes(3), bracketMax: T.AddHours(2)),
                Row(14, "Trips2", 6, T.AddMinutes(4), T.AddDays(-2), T.AddDays(-2).AddHours(1)),
            };

            var summaries = GcapManifestPurger.Summarize(rows);

            Assert.Equal(2, summaries.Count);
            var devices = summaries[0];
            Assert.Equal(("Devices2", "DeviceProcessor2", 10L, 12L, 2, 7L), (devices.TableName, devices.ServiceId, devices.FirstManifestId, devices.LastManifestId, devices.BatchCount, devices.RecordCountTotal));
            Assert.Equal(T.AddMinutes(-1), devices.StampMin);
            Assert.Equal(T.AddHours(2), devices.StampMax);
            Assert.Null(devices.KeyMin);
            Assert.Null(devices.KeyMax);
            Assert.Null(devices.KeyRanges);

            var trips = summaries[1];
            Assert.Equal(("Trips2", 11L, 14L, 2, 11L), (trips.TableName, trips.FirstManifestId, trips.LastManifestId, trips.BatchCount, trips.RecordCountTotal));
            Assert.Equal(T.AddMinutes(2), trips.StampMin);
            Assert.Equal(T.AddMinutes(4).AddSeconds(5), trips.StampMax);
            Assert.Equal(T.AddDays(-3), trips.KeyMin);
            Assert.Equal(T.AddDays(-2).AddHours(1), trips.KeyMax);
            Assert.Equal("[{\"KeyMin\":\"2026-09-28T00:00:00.0000000Z\",\"KeyMax\":\"2026-09-29T01:00:00.0000000Z\"}]", trips.KeyRanges);
        }

        [Fact]
        public void MergeKeyWindows_MergesWindowsThatOverlapOrLieWithinADay_AndKeepsTheRestApart()
        {
            var windows = new List<(DateTime, DateTime)>
            {
                (T.AddDays(10), T.AddDays(10).AddHours(1)),
                (T, T.AddHours(6)),
                (T.AddHours(5), T.AddHours(8)),
                (T.AddHours(8).AddDays(1), T.AddHours(9).AddDays(1)),
                (T.AddHours(1), T.AddHours(2)),
            };

            var merged = GcapManifestPurger.MergeKeyWindows(windows);

            Assert.Equal(new[] { (T, T.AddHours(9).AddDays(1)), (T.AddDays(10), T.AddDays(10).AddHours(1)) }, merged);
            Assert.Equal("[{\"KeyMin\":\"2026-10-01T00:00:00.0000000Z\",\"KeyMax\":\"2026-10-02T09:00:00.0000000Z\"},{\"KeyMin\":\"2026-10-11T00:00:00.0000000Z\",\"KeyMax\":\"2026-10-11T01:00:00.0000000Z\"}]",
                GcapManifestPurger.FormatKeyRanges(merged));
        }

        [Fact]
        public void MergeKeyWindows_AWindowInsideTheOneBeforeIt_KeepsTheLargerEnd()
        {
            // The contained window is the last of its group, so no later window extends the merged one again.
            var merged = GcapManifestPurger.MergeKeyWindows([(T, T.AddHours(6)), (T.AddHours(1), T.AddHours(2))]);

            Assert.Equal(new[] { (T, T.AddHours(6)) }, merged);
        }

        [Fact]
        public void MergeKeyWindows_AtTheEndOfTheRange_DoesNotOverflow()
        {
            var merged = GcapManifestPurger.MergeKeyWindows(new[] { (T, DateTime.MaxValue), (DateTime.MaxValue.AddDays(-1), DateTime.MaxValue) });

            Assert.Equal(new[] { (T, DateTime.MaxValue) }, merged);
            Assert.Equal("[{\"KeyMin\":\"2026-10-01T00:00:00.0000000Z\",\"KeyMax\":\"9999-12-31T23:59:59.9999999Z\"}]", GcapManifestPurger.FormatKeyRanges(merged));
        }

        [Fact]
        public void Schedule_IsDueAtFirstAndThenHourly()
        {
            var now = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);

            Assert.True(GcapManifestPurgeSchedule.IsDue(null, now));
            Assert.False(GcapManifestPurgeSchedule.IsDue(now.AddMinutes(-59), now));
            Assert.True(GcapManifestPurgeSchedule.IsDue(now.AddMinutes(-60), now));
        }

        [Fact]
        public void TheStatements_RefuseAnUnsupportedProvider()
        {
            Assert.Throws<NotSupportedException>(() => GcapManifestPurger.GetReadChunkSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapManifestPurger.GetDeleteSql(DataAccessProviderType.NullValue));
        }

        [Fact]
        public async Task PurgeExpiredAsync_RefusesAnAgeBelowOneDayBeforeTouchingTheDatabase()
        {
            var purger = new GcapManifestPurger(new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(MockBehavior.Strict).Object);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => purger.PurgeExpiredAsync(0, TestContext.Current.CancellationToken));
        }
    }
}
