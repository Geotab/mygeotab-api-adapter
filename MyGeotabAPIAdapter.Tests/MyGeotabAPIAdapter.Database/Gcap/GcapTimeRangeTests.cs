using MyGeotabAPIAdapter.Database;
using System;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    public class GcapTimeRangeTests
    {
        static readonly DateTime Base = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);

        [Fact]
        public void Of_NoItems_IsNull()
        {
            Assert.Null(GcapTimeRange.Of(Array.Empty<DateTime>(), time => time));
            Assert.Null(GcapTimeRange.Of(Array.Empty<DateTime?>(), time => time));
        }

        [Fact]
        public void Of_OneItem_IsThatItemTwice()
        {
            Assert.Equal(new GcapTimeRange(Base, Base), GcapTimeRange.Of(new[] { Base }, time => time));
        }

        /// <summary>
        /// The lowest and highest values whatever their order, ticks included: the range is exact, and only the manifest
        /// entry widens it.
        /// </summary>
        [Fact]
        public void Of_Items_IsTheirExactLowestAndHighest()
        {
            var times = new[] { Base.AddTicks(5), Base.AddTicks(-3), Base.AddDays(2).AddTicks(1), Base, Base.AddDays(-1) };

            Assert.Equal(new GcapTimeRange(Base.AddDays(-1), Base.AddDays(2).AddTicks(1)), GcapTimeRange.Of(times, time => time));
            Assert.Equal(new GcapTimeRange(Base.AddDays(-1), Base.AddDays(2).AddTicks(1)), GcapTimeRange.Of(times.Reverse(), time => time));
        }

        [Fact]
        public void Of_NullableValues_SkipsTheNulls()
        {
            var times = new DateTime?[] { null, Base.AddTicks(9), null, Base.AddTicks(-9) };

            Assert.Equal(new GcapTimeRange(Base.AddTicks(-9), Base.AddTicks(9)), GcapTimeRange.Of(times, time => time));
        }

        [Fact]
        public void Of_OnlyNullValues_IsNull()
        {
            Assert.Null(GcapTimeRange.Of(new DateTime?[] { null, null }, time => time));
        }

        [Fact]
        public void Union_CoversEveryNonNullRange()
        {
            var early = new GcapTimeRange(Base.AddHours(-2), Base.AddHours(-1));
            var late = new GcapTimeRange(Base.AddHours(3), Base.AddHours(4));
            var inside = new GcapTimeRange(Base, Base.AddTicks(1));

            Assert.Equal(new GcapTimeRange(early.Min, late.Max), GcapTimeRange.Union(inside, null, late, early));
            Assert.Equal(late, GcapTimeRange.Union(null, late));
        }

        [Fact]
        public void Union_NoNonNullRange_IsNull()
        {
            Assert.Null(GcapTimeRange.Union());
            Assert.Null(GcapTimeRange.Union(null, null));
        }
    }
}
