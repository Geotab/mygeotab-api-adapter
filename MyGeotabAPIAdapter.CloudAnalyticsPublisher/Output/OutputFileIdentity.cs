using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// What identifies a data file beyond its table: the publisher and the database that wrote it, its generation, and
    /// the entries or the run it holds. Its values go into the file's footer, and its generation, kind and source into
    /// every row.
    /// </summary>
    /// <param name="PublisherVersion">The publisher's version.</param>
    /// <param name="AdapterDatabaseVersion">The adapter database's version, as start-up read it.</param>
    /// <param name="SourceEngine">The adapter database's engine.</param>
    /// <param name="SourceName">The MyGeotab database's name, the rows' <c>_publisher_source</c>.</param>
    /// <param name="Generation">The generation the file is written under.</param>
    /// <param name="GenerationToken">The generation's token.</param>
    /// <param name="Kind">What the file holds.</param>
    /// <param name="PositionFirst">A stream file's first manifest entry id, or a run's position tag.</param>
    /// <param name="PositionLast">A stream file's last manifest entry id, or the run's position tag again.</param>
    /// <param name="Run">The run number of an export, snapshot or repair; null for a stream file.</param>
    public sealed record OutputFileIdentity(
        string PublisherVersion,
        string AdapterDatabaseVersion,
        DataAccessProviderType SourceEngine,
        string SourceName,
        long Generation,
        string GenerationToken,
        OutputKind Kind,
        long PositionFirst,
        long PositionLast,
        int? Run)
    {
        /// <summary>
        /// Throws an <see cref="ArgumentException"/> naming the first value that a file can't carry: a stream file covers
        /// entries from 1 up, in order, and has no run; a run's file carries its run number and one position tag.
        /// </summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(PublisherVersion) || string.IsNullOrWhiteSpace(AdapterDatabaseVersion) || string.IsNullOrWhiteSpace(SourceName))
            {
                throw new ArgumentException("A file's publisher version, adapter database version and source name must not be empty.");
            }
            if (SourceEngine != DataAccessProviderType.PostgreSQL && SourceEngine != DataAccessProviderType.SQLServer)
            {
                throw new ArgumentException($"The '{SourceEngine}' DataAccessProviderType is not supported.");
            }
            if (Generation < 1)
            {
                throw new ArgumentException($"A file's generation must be at least 1, not {Generation}.");
            }
            if (GenerationTokens.IsValid(GenerationToken) == false)
            {
                throw new ArgumentException($"'{GenerationToken}' is not a generation token: it must be {GenerationTokens.Length} lowercase hexadecimal characters.");
            }
            if (Kind == OutputKind.Stream)
            {
                if (Run != null)
                {
                    throw new ArgumentException("A stream file has no run number.");
                }
                if (PositionFirst < 1 || PositionLast < PositionFirst)
                {
                    throw new ArgumentException($"A stream file's entries must run from 1 up, first to last, not {PositionFirst} to {PositionLast}.");
                }
            }
            else
            {
                if (Run == null || Run < 1)
                {
                    throw new ArgumentException($"A {Kind.ToOutputName()} file's run number must be at least 1.");
                }
                if (PositionFirst < 0 || PositionLast != PositionFirst)
                {
                    throw new ArgumentException($"A {Kind.ToOutputName()} file carries one position tag, at least 0, as its first and last position, not {PositionFirst} and {PositionLast}.");
                }
            }
        }
    }
}
