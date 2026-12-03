using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// What a run reads, as <c>gcap.ExportRun.Kind</c> stores it.
    /// </summary>
    public enum RunKind : short
    {
        /// <summary>A partitioned table's history, period by period.</summary>
        Export = 1,

        /// <summary>A whole unpartitioned table.</summary>
        Snapshot = 2,

        /// <summary>A bounded re-read that fills a known gap.</summary>
        Repair = 3,
    }

    /// <summary>
    /// Where a run stands, as <c>gcap.ExportRun.State</c> stores it.
    /// </summary>
    public enum RunState : short
    {
        /// <summary>Registered, and not yet read from.</summary>
        Registered = 0,

        /// <summary>Read from by a cycle that was applied.</summary>
        Running = 1,

        /// <summary>Read to its end.</summary>
        Done = 2,

        /// <summary>Given up: its table was switched off, or a new generation or a restore replaced it.</summary>
        Abandoned = 3,
    }

    /// <summary>
    /// Why a run was registered, as <c>gcap.ExportRun.Reason</c> stores it: at most 30 characters.
    /// </summary>
    public static class RunReasons
    {
        /// <summary>A first start: the first publish to a destination, or a new generation.</summary>
        public const string FirstStart = "first start";

        /// <summary>A class S table's interval passed, or a reference table's optional one.</summary>
        public const string Interval = "interval";

        /// <summary>A table switched back on.</summary>
        public const string SwitchedOn = "switched on";

        /// <summary>A re-export request.</summary>
        public const string Reexport = "re-export";

        /// <summary>A purge of batches the publisher hadn't consumed.</summary>
        public const string PurgeSummary = "purge summary";

        /// <summary>Writes the adapter didn't announce. Such a repair's tag is fixed when it starts reading.</summary>
        public const string WriterGap = "writer gap";

        /// <summary>The longest reason the column holds.</summary>
        public const int MaxLength = 30;
    }

    /// <summary>
    /// A run to register: its table, kind and reason, the request it answers, and its bounds. Its number and its tag are
    /// the registration's to fix.
    /// </summary>
    /// <param name="TableName">The table, as the database spells it.</param>
    /// <param name="Kind">What it reads.</param>
    /// <param name="Reason">Why, one of <see cref="RunReasons"/>.</param>
    /// <param name="RequestId">The re-export request it answers, if any.</param>
    /// <param name="CutoffFrom">An export's cutoff: it reads rows whose partition key is on or after it.</param>
    /// <param name="KeyMin">A repair's lowest partition key.</param>
    /// <param name="KeyMax">A repair's highest partition key.</param>
    /// <param name="StampMin">A repair's lowest stamp.</param>
    /// <param name="StampMax">A repair's highest stamp.</param>
    /// <param name="NextPeriodStart">An export's first period's start, which holds retirement from registration.</param>
    /// <param name="GapDetail">A repair's gap, as JSON, for the gap event its first read logs.</param>
    public sealed record RunRequest(
        string TableName,
        RunKind Kind,
        string Reason,
        string? RequestId = null,
        DateTime? CutoffFrom = null,
        DateTime? KeyMin = null,
        DateTime? KeyMax = null,
        DateTime? StampMin = null,
        DateTime? StampMax = null,
        DateTime? NextPeriodStart = null,
        string? GapDetail = null)
    {
        /// <summary>
        /// The longest request id the column holds.
        /// </summary>
        public const int MaxRequestIdLength = 100;

        /// <summary>
        /// The table's declaration.
        /// </summary>
        public TableDeclaration Table => TableDeclarations.All.FirstOrDefault(table => string.Equals(table.TableName, TableName, StringComparison.Ordinal))
            ?? throw new ArgumentException($"{TableName} isn't a published table.");

        /// <summary>
        /// Whether its tag is fixed when it starts reading rather than at registration: a writer-gap repair's.
        /// </summary>
        public bool TagFixedWhenReading => Kind == RunKind.Repair && string.Equals(Reason, RunReasons.WriterGap, StringComparison.Ordinal);

        /// <summary>
        /// Checks that a run of this kind can read this table with these bounds: an export reads a partitioned table and
        /// starts at a period, a snapshot reads an unpartitioned table whole, and a repair reads a streamed table within
        /// its bounds.
        /// </summary>
        /// <exception cref="ArgumentException">It can't.</exception>
        public void Validate()
        {
            var table = Table;
            if (string.IsNullOrEmpty(Reason) || Reason.Length > RunReasons.MaxLength)
            {
                throw new ArgumentException($"A run's reason must be 1 to {RunReasons.MaxLength} characters, not '{Reason}'.");
            }
            if (RequestId != null && (RequestId.Length == 0 || RequestId.Length > MaxRequestIdLength))
            {
                throw new ArgumentException($"A run's request id must be 1 to {MaxRequestIdLength} characters.");
            }
            if (GapDetail != null && Kind != RunKind.Repair)
            {
                throw new ArgumentException($"Only a repair carries a gap, and this {Kind.ToString().ToLowerInvariant()} of {TableName} isn't one.");
            }
            switch (Kind)
            {
                case RunKind.Export:
                    if (table.PartitionKey == null)
                    {
                        throw new ArgumentException($"{TableName} isn't partitioned, so it's snapshotted, not exported.");
                    }
                    if (NextPeriodStart == null)
                    {
                        throw new ArgumentException($"An export of {TableName} must name its first period's start.");
                    }
                    if (KeyMin != null || KeyMax != null || StampMin != null || StampMax != null)
                    {
                        throw new ArgumentException($"An export of {TableName} has no repair bounds.");
                    }
                    break;
                case RunKind.Snapshot:
                    if (table.PartitionKey != null)
                    {
                        throw new ArgumentException($"{TableName} is partitioned, so it's exported, not snapshotted.");
                    }
                    if (CutoffFrom != null || NextPeriodStart != null || KeyMin != null || KeyMax != null || StampMin != null || StampMax != null)
                    {
                        throw new ArgumentException($"A snapshot of {TableName} reads it whole, with no bounds.");
                    }
                    break;
                case RunKind.Repair:
                    if (table.TableClass == PublishedTableClass.FullExport)
                    {
                        throw new ArgumentException($"{TableName} has no stream, so there's nothing to repair.");
                    }
                    if (CutoffFrom != null || NextPeriodStart != null)
                    {
                        throw new ArgumentException($"A repair of {TableName} reads within its bounds, not from a cutoff.");
                    }
                    if ((KeyMin is DateTime keyMin && KeyMax is DateTime keyMax && keyMax < keyMin) || (StampMin is DateTime stampMin && StampMax is DateTime stampMax && stampMax < stampMin))
                    {
                        throw new ArgumentException($"A repair of {TableName} has a bound above its other end.");
                    }
                    break;
                default:
                    throw new ArgumentException($"{(short)Kind} isn't a run kind.");
            }
        }
    }

    /// <summary>
    /// What unfinished runs hadn't read yet, for a table switched off or a generation's start, which abandon them.
    /// </summary>
    internal static class RunHolds
    {
        /// <summary>
        /// The lowest key a run hadn't read, as the hold view takes it: its next period's start, else its lowest key,
        /// else the lowest there is, so a run with no bound fails closed.
        /// </summary>
        internal static DateTime KeyNotRead(ExportRunRow run) => run.NextPeriodStart ?? run.KeyMin ?? DateTime.MinValue;

        /// <summary>
        /// The lowest key a partitioned table's runs hadn't read, so its next export reads them; null when it has no
        /// run. An unpartitioned table, the only kind with snapshots, is snapshotted whole, so it keeps none.
        /// </summary>
        internal static DateTime? KeyNotRead(TableDeclaration table, IReadOnlyList<ExportRunRow> runs) => table.PartitionKey == null
            ? null
            : runs.Select(run => (DateTime?)KeyNotRead(run)).Min();
    }

    /// <summary>
    /// What each <see cref="RunKind"/> is called in files and events.
    /// </summary>
    public static class RunKinds
    {
        /// <summary>
        /// The output kind of a run's files.
        /// </summary>
        public static OutputKind ToOutputKind(this RunKind kind) => kind switch
        {
            RunKind.Export => OutputKind.Export,
            RunKind.Snapshot => OutputKind.Snapshot,
            RunKind.Repair => OutputKind.Repair,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a run kind."),
        };
    }
}
