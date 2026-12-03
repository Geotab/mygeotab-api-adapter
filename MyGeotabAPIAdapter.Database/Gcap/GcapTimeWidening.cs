#nullable enable
using System;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Widens the time bounds of a gcap.BatchManifest row outward, so that a range read finds every row of the batch
    /// however an engine or a driver treats the digits beyond what the column stores: lower bounds are floored and upper
    /// bounds ceilinged. Stamps are widened to whole microseconds; partition keys to their column's
    /// <see cref="GcapKeyPrecision"/>. Every method keeps the value's <see cref="DateTimeKind"/>.
    /// </summary>
    public static class GcapTimeWidening
    {
        /// <summary>
        /// Returns the latest whole multiple of <paramref name="precision"/> at or before <paramref name="value"/>.
        /// </summary>
        public static DateTime Floor(DateTime value, GcapKeyPrecision precision)
        {
            return Floor(value, (long)precision);
        }

        /// <summary>
        /// Returns the earliest whole multiple of <paramref name="precision"/> at or after <paramref name="value"/>, or
        /// <see cref="DateTime.MaxValue"/> when that multiple is beyond it. <see cref="DateTime.MaxValue"/> still covers the
        /// value: SQL Server stores it exactly, and Npgsql writes it as PostgreSQL's <c>infinity</c>.
        /// </summary>
        public static DateTime Ceiling(DateTime value, GcapKeyPrecision precision)
        {
            return Ceiling(value, (long)precision);
        }

        /// <summary>
        /// Returns <paramref name="value"/> floored to a whole microsecond.
        /// </summary>
        public static DateTime FloorToMicrosecond(DateTime value)
        {
            return Floor(value, TimeSpan.TicksPerMicrosecond);
        }

        /// <summary>
        /// Returns <paramref name="value"/> ceilinged to a whole microsecond, as <see cref="Ceiling"/> does.
        /// </summary>
        public static DateTime CeilingToMicrosecond(DateTime value)
        {
            return Ceiling(value, TimeSpan.TicksPerMicrosecond);
        }

        static DateTime Floor(DateTime value, long precisionTicks)
        {
            return new DateTime(value.Ticks - value.Ticks % precisionTicks, value.Kind);
        }

        static DateTime Ceiling(DateTime value, long precisionTicks)
        {
            var remainder = value.Ticks % precisionTicks;
            if (remainder == 0)
            {
                return value;
            }
            var ceilingTicks = value.Ticks - remainder + precisionTicks;
            return ceilingTicks > DateTime.MaxValue.Ticks
                ? DateTime.SpecifyKind(DateTime.MaxValue, value.Kind)
                : new DateTime(ceilingTicks, value.Kind);
        }
    }
}
