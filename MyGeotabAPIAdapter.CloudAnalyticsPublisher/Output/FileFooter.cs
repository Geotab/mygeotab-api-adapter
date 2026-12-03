using System.Globalization;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// The key-value metadata in every file's footer, so a file copied away from its folder and its log can still be
    /// identified. It holds no connection details. Numbers are written in the invariant culture.
    /// </summary>
    public static class FileFooter
    {
        /// <summary>
        /// The destination layout's version: the tree, the names and the footer as this release writes them.
        /// </summary>
        public const int LayoutVersion = 1;

        /// <summary>
        /// Returns a data file's footer: who wrote it and from which database, its table and schema version, its kind,
        /// generation and token, its first and last position, and its run for an export, snapshot or repair.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ForDataFile(TableDeclaration declaration, OutputFileIdentity identity)
        {
            identity.Validate();
            var footer = new Dictionary<string, string>
            {
                ["publisher.version"] = identity.PublisherVersion,
                ["publisher.layout_version"] = Format(LayoutVersion),
                ["adapter.database_version"] = identity.AdapterDatabaseVersion,
                ["source.engine"] = EngineName(identity.SourceEngine),
                ["source.name"] = identity.SourceName,
                ["table"] = declaration.TableName,
                ["table.schema_version"] = Format(declaration.SchemaVersion),
                ["kind"] = identity.Kind.ToOutputName(),
                ["generation"] = Format(identity.Generation),
                ["generation_token"] = identity.GenerationToken,
                ["position_first"] = Format(identity.PositionFirst),
                ["position_last"] = Format(identity.PositionLast),
            };
            if (identity.Run is int run)
            {
                footer["run"] = Format(run);
            }
            return footer;
        }

        /// <summary>
        /// Returns a publication log file's footer: the identification keys of a data file (its table being
        /// <c>publication_log</c>) and its log number, so a log file copied away can be identified too.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ForLogFile(PublicationLogIdentity identity, long logNumber)
        {
            if (string.IsNullOrWhiteSpace(identity.PublisherVersion) || string.IsNullOrWhiteSpace(identity.AdapterDatabaseVersion) || string.IsNullOrWhiteSpace(identity.SourceName))
            {
                throw new ArgumentException("A log file's publisher version, adapter database version and source name must not be empty.");
            }
            if (identity.Generation < 1)
            {
                throw new ArgumentException($"A log file's generation must be at least 1, not {identity.Generation}.");
            }
            if (GenerationTokens.IsValid(identity.GenerationToken) == false)
            {
                throw new ArgumentException($"'{identity.GenerationToken}' is not a generation token: it must be {GenerationTokens.Length} lowercase hexadecimal characters.");
            }
            if (logNumber < 1)
            {
                throw new ArgumentException($"A log number must be at least 1, not {logNumber}.");
            }
            return new Dictionary<string, string>
            {
                ["publisher.version"] = identity.PublisherVersion,
                ["publisher.layout_version"] = Format(LayoutVersion),
                ["adapter.database_version"] = identity.AdapterDatabaseVersion,
                ["source.engine"] = EngineName(identity.SourceEngine),
                ["source.name"] = identity.SourceName,
                ["table"] = PublicationLog.TableName,
                ["table.schema_version"] = Format(PublicationLog.SchemaVersion),
                ["generation"] = Format(identity.Generation),
                ["generation_token"] = identity.GenerationToken,
                ["log_number"] = Format(logNumber),
            };
        }

        /// <summary>
        /// Returns the name the footer gives <paramref name="engine"/>: <c>PostgreSQL</c> or <c>SQLServer</c>.
        /// </summary>
        public static string EngineName(DataAccessProviderType engine)
        {
            return engine switch
            {
                DataAccessProviderType.PostgreSQL => "PostgreSQL",
                DataAccessProviderType.SQLServer => "SQLServer",
                _ => throw new NotSupportedException($"The '{engine}' DataAccessProviderType is not supported.")
            };
        }

        static string Format(long value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
