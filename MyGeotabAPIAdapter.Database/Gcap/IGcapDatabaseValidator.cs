namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Interface for a class that validates the Cloud Analytics Publisher's schema, gcap, in the adapter database: its
    /// version must be exactly the one this release requires.
    /// </summary>
    public interface IGcapDatabaseValidator
    {
        /// <summary>
        /// Validates the gcap version and throws an exception, naming the table and the versions, if gcap is missing or
        /// isn't at the required version.
        /// </summary>
        void ValidateDatabaseVersion();
    }
}
