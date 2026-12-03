namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The output files' rule for time: a database time is the UTC instant it holds, never converted, in whole
    /// microseconds.
    /// </summary>
    public static class OutputTimes
    {
        /// <summary>
        /// Returns <paramref name="value"/>'s instant floored to a whole microsecond and marked UTC, whatever its
        /// <see cref="DateTime.Kind"/>: SQL Server's seventh digit is truncated, never rounded past a boundary. Ticks are
        /// never negative, so the remainder makes a floor on both sides of 1970.
        /// </summary>
        public static DateTime ToWholeMicroseconds(DateTime value)
        {
            return new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
        }
    }
}
