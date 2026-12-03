using MyGeotabAPIAdapter.Configuration;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration
{
    /// <summary>
    /// The database settings, in the form the shared database library takes them.
    /// </summary>
    public sealed class PublisherDatabaseConfiguration : IDatabaseConfiguration
    {
        /// <summary>
        /// The longest a statement may run, in seconds: a constant, not a setting.
        /// </summary>
        public const int StatementTimeoutSeconds = 300;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherDatabaseConfiguration"/> class.
        /// </summary>
        public PublisherDatabaseConfiguration(PublisherSettings settings)
        {
            DatabaseConnectionString = settings.DatabaseConnectionString;
            DatabaseProviderType = settings.DatabaseProviderType.ToString();
        }

        /// <inheritdoc/>
        public string DatabaseConnectionString { get; }

        /// <inheritdoc/>
        public string DatabaseProviderType { get; }

        /// <inheritdoc/>
        public int TimeoutSecondsForDatabaseTasks => StatementTimeoutSeconds;
    }
}
