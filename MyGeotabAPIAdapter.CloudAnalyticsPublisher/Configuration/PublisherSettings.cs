using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration
{
    /// <summary>
    /// Where the publisher writes.
    /// </summary>
    public enum DestinationType
    {
        /// <summary>An Amazon S3 bucket.</summary>
        S3,

        /// <summary>An Azure Data Lake Storage Gen2 file system (a container with a hierarchical namespace).</summary>
        AdlsGen2,

        /// <summary>A folder on a local disk or a network share.</summary>
        Local
    }

    /// <summary>
    /// The one Entra ID credential the ADLS Gen2 destination authenticates with.
    /// </summary>
    public enum AdlsGen2Credential
    {
        /// <summary>The host's managed identity: system-assigned, or user-assigned by client id.</summary>
        ManagedIdentity,

        /// <summary>Workload identity federation, as on AKS.</summary>
        WorkloadIdentity,

        /// <summary>A service principal from the AZURE_* environment variables.</summary>
        EnvironmentServicePrincipal,

        /// <summary>The signed-in Azure CLI user, for development.</summary>
        AzureCli
    }

    /// <summary>
    /// How far back an export starts.
    /// </summary>
    public enum ExportStartKind
    {
        /// <summary>Everything the database holds.</summary>
        All,

        /// <summary>Nothing: only what's written from now on.</summary>
        None,

        /// <summary>Rows from a date on.</summary>
        Date
    }

    /// <summary>
    /// How far back an export starts.
    /// </summary>
    /// <param name="Kind">All, none, or from a date.</param>
    /// <param name="Date">The date (UTC), when <paramref name="Kind"/> is <see cref="ExportStartKind.Date"/>.</param>
    public sealed record ExportStart(ExportStartKind Kind, DateOnly? Date)
    {
        /// <summary>Everything the database holds.</summary>
        public static ExportStart All { get; } = new(ExportStartKind.All, null);

        /// <summary>Nothing.</summary>
        public static ExportStart None { get; } = new(ExportStartKind.None, null);

        /// <inheritdoc/>
        public override string ToString() => Kind == ExportStartKind.Date ? Date!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : Kind.ToString();
    }

    /// <summary>
    /// An S3 destination. No setting holds a secret: the AWS default chain supplies the identity.
    /// </summary>
    public sealed record S3DestinationSettings(string Bucket, string? Prefix, string Region, string? Profile);

    /// <summary>
    /// An ADLS Gen2 destination. No setting holds a secret: the named credential supplies the identity.
    /// </summary>
    public sealed record AdlsGen2DestinationSettings(
        string AccountName,
        string FileSystem,
        string? Directory,
        AdlsGen2Credential Credential,
        string? ManagedIdentityClientId,
        Uri? DfsEndpoint,
        Uri? BlobEndpoint,
        Uri? AuthorityHost);

    /// <summary>
    /// A local destination: a folder on a local disk or a network share.
    /// </summary>
    public sealed record LocalDestinationSettings(string RootPath);

    /// <summary>
    /// The destination: its type and that type's settings (the others are null).
    /// </summary>
    public sealed record DestinationSettings(DestinationType Type, S3DestinationSettings? S3, AdlsGen2DestinationSettings? AdlsGen2, LocalDestinationSettings? Local);

    /// <summary>
    /// A table's overrides of the file settings; null keeps the global value.
    /// </summary>
    public sealed record TableFileOverrides(int? MaxFileDelaySeconds, int? TargetFileSizeMB);

    /// <summary>
    /// When a table's file is cut: after a delay, or at a size.
    /// </summary>
    /// <param name="MaxFileDelaySeconds">The longest a row waits before its file is written; also the cycle's cadence.</param>
    /// <param name="TargetFileSizeMB">The size at which a file is cut.</param>
    /// <param name="TableOverrides">Per-table overrides, keyed by the database's spelling of the table's name.</param>
    public sealed record FileSettings(int MaxFileDelaySeconds, int TargetFileSizeMB, IReadOnlyDictionary<string, TableFileOverrides> TableOverrides)
    {
        /// <summary>
        /// Returns <paramref name="tableName"/>'s delay: its override, or the global value.
        /// </summary>
        public int GetMaxFileDelaySeconds(string tableName) => TableOverrides.TryGetValue(tableName, out var tableOverrides) && tableOverrides.MaxFileDelaySeconds.HasValue ? tableOverrides.MaxFileDelaySeconds.Value : MaxFileDelaySeconds;

        /// <summary>
        /// Returns <paramref name="tableName"/>'s size: its override, or the global value.
        /// </summary>
        public int GetTargetFileSizeMB(string tableName) => TableOverrides.TryGetValue(tableName, out var tableOverrides) && tableOverrides.TargetFileSizeMB.HasValue ? tableOverrides.TargetFileSizeMB.Value : TargetFileSizeMB;
    }

    /// <summary>
    /// When snapshots run.
    /// </summary>
    /// <param name="IntervalMinutes">Each class S table's interval, keyed by the database's spelling of its name.</param>
    /// <param name="ReferenceSnapshotIntervalMinutes">The class R tables' snapshot interval; 0 is off.</param>
    public sealed record SnapshotSettings(IReadOnlyDictionary<string, int> IntervalMinutes, int ReferenceSnapshotIntervalMinutes);

    /// <summary>
    /// The first start's export of what the database already holds.
    /// </summary>
    /// <param name="From">How far back it starts.</param>
    /// <param name="EnableWindow">Whether exports run only within a daily window.</param>
    /// <param name="WindowStartTimeOfDayUtc">The window's daily start (UTC).</param>
    /// <param name="WindowMaxMinutes">The window's length.</param>
    public sealed record InitialExportSettings(ExportStart From, bool EnableWindow, TimeSpan WindowStartTimeOfDayUtc, int WindowMaxMinutes);

    /// <summary>
    /// An on-demand re-export of named tables, run once per request id.
    /// </summary>
    /// <param name="RequestId">The request's id; null for none.</param>
    /// <param name="Tables">The tables to export again, under the database's spelling of their names.</param>
    /// <param name="From">How far back it starts: everything, or from a date.</param>
    public sealed record ReexportSettings(string? RequestId, IReadOnlyList<string> Tables, ExportStart From)
    {
        /// <summary>
        /// Whether Tables names a table or From a date while RequestId is empty, so they ask for nothing.
        /// </summary>
        public bool IgnoredWithoutRequestId { get; init; }
    }

    /// <summary>
    /// The Cloud Analytics Publisher's settings, validated. A class rather than a record, so that nothing prints the
    /// connection string by accident.
    /// </summary>
    public sealed class PublisherSettings
    {
        /// <summary>The adapter database's engine.</summary>
        public required DataAccessProviderType DatabaseProviderType { get; init; }

        /// <summary>The publisher's own login's connection string. Never logged.</summary>
        public required string DatabaseConnectionString { get; init; }

        /// <summary>Whether a stale lease naming another machine may be taken.</summary>
        public required bool DisableMachineNameValidation { get; init; }

        /// <summary>The code from a stop-and-ask refusal, or null.</summary>
        public required string? ConfirmNewGeneration { get; init; }

        /// <summary>Where the publisher writes.</summary>
        public required DestinationSettings Destination { get; init; }

        /// <summary>Each published table's switch, keyed by the database's spelling of its name: all 29 present.</summary>
        public required IReadOnlyDictionary<string, bool> Tables { get; init; }

        /// <summary>When files are cut.</summary>
        public required FileSettings Files { get; init; }

        /// <summary>When snapshots run.</summary>
        public required SnapshotSettings Snapshots { get; init; }

        /// <summary>The first start's export.</summary>
        public required InitialExportSettings InitialExport { get; init; }

        /// <summary>The rows per second every run shares.</summary>
        public required int MaxRowsPerSecond { get; init; }

        /// <summary>The on-demand re-export.</summary>
        public required ReexportSettings Reexport { get; init; }

        /// <summary>How far back a repair with no lower bound reads.</summary>
        public required int RepairLookbackDays { get; init; }

        /// <summary>Where files are built: a full path.</summary>
        public required string WorkingDirectory { get; init; }
    }
}
