namespace MyGeotabAPIAdapter.Database.Enums
{
    /// <summary>
    /// Enumeration of SQL Server error codes. Expand this as needed.
    /// </summary>
    /// <remarks>
    /// See: <see href="https://learn.microsoft.com/en-us/sql/relational-databases/errors-events/database-engine-events-and-errors?view=sql-server-ver16">SQL Server Error Codes</see>
    /// </remarks>
    public static class SqlServerErrorCodes
    {
        public const int ForeignKeyViolation = 547;
        /// <summary>
        /// A violation of a PRIMARY KEY or UNIQUE constraint ("Violation of PRIMARY KEY constraint ...").
        /// </summary>
        public const int UniqueConstraintViolation = 2627;
        /// <summary>
        /// A duplicate key in a unique index ("Cannot insert duplicate key row in object ... with unique index ...").
        /// </summary>
        public const int UniqueIndexViolation = 2601;
    }
}
