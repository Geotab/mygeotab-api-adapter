using MyGeotabAPIAdapter.Database;
using System;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapTimeWidening"/>. A manifest row's bounds must contain every stored value of its
    /// batch, and PostgreSQL rounds a .NET time's seventh digit (or, on a timestamp(4) column, everything past the fourth)
    /// either way on input. So a lower bound may only move down and an upper bound only up, each to a whole multiple of
    /// the precision.
    /// </summary>
    public class GcapTimeWideningTests
    {
        static readonly DateTime SevenDigits = new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);

        [Fact]
        public void ToMicrosecond_WithASeventhDigit_FloorsDownAndCeilingsUp()
        {
            Assert.Equal(SevenDigits.AddTicks(-7), GcapTimeWidening.FloorToMicrosecond(SevenDigits));
            Assert.Equal(SevenDigits.AddTicks(3), GcapTimeWidening.CeilingToMicrosecond(SevenDigits));
        }

        [Fact]
        public void ToHundredMicroseconds_WithDigitsPastTheFourth_FloorsDownAndCeilingsUp()
        {
            Assert.Equal(SevenDigits.AddTicks(-567), GcapTimeWidening.Floor(SevenDigits, GcapKeyPrecision.HundredMicroseconds));
            Assert.Equal(SevenDigits.AddTicks(433), GcapTimeWidening.Ceiling(SevenDigits, GcapKeyPrecision.HundredMicroseconds));
        }

        [Theory]
        [InlineData(GcapKeyPrecision.OneMicrosecond)]
        [InlineData(GcapKeyPrecision.HundredMicroseconds)]
        public void FloorAndCeiling_WithAnAlignedValue_ReturnIt(GcapKeyPrecision precision)
        {
            var aligned = GcapTimeWidening.Floor(SevenDigits, precision);

            Assert.Equal(aligned, GcapTimeWidening.Floor(aligned, precision));
            Assert.Equal(aligned, GcapTimeWidening.Ceiling(aligned, precision));
        }

        [Theory]
        [InlineData(DateTimeKind.Utc)]
        [InlineData(DateTimeKind.Unspecified)]
        [InlineData(DateTimeKind.Local)]
        public void FloorAndCeiling_KeepTheValuesKind(DateTimeKind kind)
        {
            var value = DateTime.SpecifyKind(SevenDigits, kind);

            Assert.Equal(kind, GcapTimeWidening.FloorToMicrosecond(value).Kind);
            Assert.Equal(kind, GcapTimeWidening.CeilingToMicrosecond(value).Kind);
            Assert.Equal(kind, GcapTimeWidening.Ceiling(DateTime.SpecifyKind(DateTime.MaxValue, kind), GcapKeyPrecision.HundredMicroseconds).Kind);
        }

        [Theory]
        [InlineData(GcapKeyPrecision.OneMicrosecond)]
        [InlineData(GcapKeyPrecision.HundredMicroseconds)]
        public void Ceiling_WithNoRepresentableMultiple_ReturnsMaxValue(GcapKeyPrecision precision)
        {
            // DateTime.MaxValue is 23:59:59.9999999 on 9999-12-31: no whole microsecond at or after it is a DateTime.
            // MaxValue itself still covers it (SQL Server stores it exactly; Npgsql writes it as infinity).
            Assert.Equal(DateTime.MaxValue, GcapTimeWidening.Ceiling(DateTime.MaxValue, precision));
            Assert.Equal(DateTime.MaxValue, GcapTimeWidening.Ceiling(DateTime.MaxValue.AddTicks(-8), precision));
        }

        [Fact]
        public void Floor_WithMinValue_ReturnsMinValue()
        {
            Assert.Equal(DateTime.MinValue, GcapTimeWidening.Floor(DateTime.MinValue, GcapKeyPrecision.HundredMicroseconds));
            Assert.Equal(DateTime.MinValue, GcapTimeWidening.FloorToMicrosecond(DateTime.MinValue.AddTicks(9)));
        }

        [Theory]
        [InlineData(GcapKeyPrecision.OneMicrosecond)]
        [InlineData(GcapKeyPrecision.HundredMicroseconds)]
        public void FloorAndCeiling_ForAnyValue_BracketItWithinOnePrecisionStep(GcapKeyPrecision precision)
        {
            var random = new Random(39357);
            var step = (long)precision;
            for (var i = 0; i < 10_000; i++)
            {
                var value = new DateTime(random.NextInt64(DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks - step));

                var floor = GcapTimeWidening.Floor(value, precision);
                var ceiling = GcapTimeWidening.Ceiling(value, precision);

                Assert.True(floor <= value && value <= ceiling, $"{value:O}: [{floor:O}, {ceiling:O}]");
                Assert.Equal(0, floor.Ticks % step);
                Assert.Equal(0, ceiling.Ticks % step);
                Assert.True(ceiling.Ticks - floor.Ticks == (value.Ticks % step == 0 ? 0 : step), $"{value:O}");
            }
        }
    }
}
