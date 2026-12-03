using Dapper;
using System.Data;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// Parameters whose type is named rather than left to the driver. A date-time left to the driver goes to SQL Server as
    /// the old <c>datetime</c>, rounded to a three-hundredth of a second, which can move a range's end inside or outside a
    /// row; and a UTC-marked value goes to PostgreSQL as <c>timestamptz</c>, compared with a <c>timestamp</c> column
    /// through the session's time zone. So every date-time goes as <c>datetime2</c> on SQL Server and as
    /// <c>timestamp</c> on PostgreSQL, marked Unspecified (never converted), whatever its Kind.
    /// </summary>
    public static class DbParameters
    {
        /// <summary>
        /// Adds a date-time parameter, typed for the adapter's date-time columns on both engines.
        /// </summary>
        /// <param name="parameters">The parameters.</param>
        /// <param name="name">The parameter's name, without its prefix.</param>
        /// <param name="value">The value, a UTC time whatever its Kind; null for a NULL.</param>
        /// <returns>The same parameters, for chaining.</returns>
        public static DynamicParameters AddDateTime(this DynamicParameters parameters, string name, DateTime? value)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            // DateTime2 is datetime2(7) on SQL Server and timestamp without time zone on PostgreSQL; Npgsql refuses a
            // UTC-marked value for that type, so the value is marked Unspecified, never converted.
            parameters.Add(name, value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : null, DbType.DateTime2);
            return parameters;
        }

        /// <summary>
        /// Marks a time read from the database as the UTC time it is: database times come back Unspecified.
        /// </summary>
        public static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

        /// <summary>
        /// Marks a time read from the database as the UTC time it is, keeping a NULL.
        /// </summary>
        public static DateTime? AsUtc(DateTime? value) => value is DateTime time ? AsUtc(time) : null;
    }
}
