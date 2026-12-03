using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// Start-up step 2: the adapter database's version, through the adapter's own validator, then gcap's, each an exact
    /// match with this release's.
    /// </summary>
    public static class DatabaseVersionCheck
    {
        /// <summary>
        /// Runs both validators.
        /// </summary>
        /// <exception cref="StartupRefusedException">A version doesn't match, or couldn't be read.</exception>
        public static void Check(IDatabaseValidator adapterDatabaseValidator, IGcapDatabaseValidator gcapDatabaseValidator)
        {
            try
            {
                adapterDatabaseValidator.ValidateDatabaseVersion();
            }
            catch (Exception ex)
            {
                throw new StartupRefusedException($"The adapter database's version couldn't be confirmed: {DescribeWithCause(ex)}", ex);
            }
            try
            {
                gcapDatabaseValidator.ValidateDatabaseVersion();
            }
            catch (Exception ex)
            {
                throw new StartupRefusedException($"The gcap schema's version couldn't be confirmed: {DescribeWithCause(ex)}", ex);
            }
        }

        /// <summary>
        /// Returns the validator's message, which says what to do, followed by the root cause's when it's another.
        /// </summary>
        internal static string DescribeWithCause(Exception exception)
        {
            var rootCause = exception;
            while (rootCause.InnerException != null)
            {
                rootCause = rootCause.InnerException;
            }
            return rootCause == exception ? exception.Message : $"{exception.Message} (cause: {rootCause.Message})";
        }
    }
}
