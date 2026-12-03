namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher
{
    /// <summary>
    /// The Cloud Analytics Publisher's process exit codes. A service manager restarts the process after a non-zero code.
    /// </summary>
    public static class PublisherExitCodes
    {
        /// <summary>
        /// A clean stop: a service stop, SIGTERM or Ctrl+C.
        /// </summary>
        public const int Success = 0;

        /// <summary>
        /// The start was refused: a setting, a database version, a right or another start-up check failed. The log names
        /// the problem.
        /// </summary>
        public const int StartupRefused = 1;

        /// <summary>
        /// Stopped at once while running, because carrying on could publish something wrong: for example, another
        /// publisher took the lease. The log names the reason.
        /// </summary>
        public const int StoppedAtOnce = 2;
    }
}
