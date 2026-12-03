using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// A run as the scheduler sees it in a cycle: its row as the cycle read it, whether the cycle finished it, and its
    /// export's current period.
    /// </summary>
    /// <param name="Run">The run's row.</param>
    /// <param name="Done">Whether this cycle read it to its end.</param>
    /// <param name="NextPeriodStart">Its export's current period's start, or its repair's once past its first; null for a
    /// snapshot.</param>
    public sealed record ScheduledRun(ExportRunRow Run, bool Done, DateTime? NextPeriodStart);

    /// <summary>
    /// The order runs share the budget in. Repairs come first, by their current period, a repair in its first at its lowest
    /// key, so the oldest key they hold from retirement goes first; then class S's interval snapshots, then the other
    /// snapshots, so a first start's land before its exports, then the exports by their current period and a fixed table
    /// order, so every export finishes a period before any starts the next. A table's snapshots run one at a time, in
    /// run-number order, so the higher number always carries the newer content.
    /// </summary>
    public static class RunOrder
    {
        static readonly Dictionary<string, int> tableOrder = TableDeclarations.All.Select((table, index) => (table.TableName, index)).ToDictionary(entry => entry.TableName, entry => entry.index, StringComparer.Ordinal);

        /// <summary>
        /// The run to serve next, or null when none may read: the first by the order of those not done, leaving out
        /// exports while the window is shut, and every snapshot of a table but its lowest-numbered one.
        /// </summary>
        /// <param name="runs">The cycle's runs.</param>
        /// <param name="exportsMayRead">Whether the export window is open.</param>
        public static ScheduledRun? Next(IReadOnlyList<ScheduledRun> runs, bool exportsMayRead)
        {
            ArgumentNullException.ThrowIfNull(runs);
            var firstSnapshots = runs
                .Where(run => run.Done == false && run.Run.Kind == RunKind.Snapshot)
                .GroupBy(run => run.Run.TableName, StringComparer.Ordinal)
                .Select(table => table.MinBy(run => run.Run.RunNumber)!)
                .ToHashSet();
            return runs
                .Where(run => run.Done == false)
                .Where(run => run.Run.Kind switch
                {
                    RunKind.Export => exportsMayRead,
                    RunKind.Snapshot => firstSnapshots.Contains(run),
                    _ => true,
                })
                .OrderBy(Rank)
                .ThenBy(run => run.NextPeriodStart ?? run.Run.KeyMin ?? DateTime.MinValue)
                .ThenBy(run => tableOrder.TryGetValue(run.Run.TableName, out var index) ? index : int.MaxValue)
                .ThenBy(run => run.Run.TableName, StringComparer.Ordinal)
                .ThenBy(run => run.Run.RunNumber)
                .FirstOrDefault();
        }

        static int Rank(ScheduledRun run) => run.Run.Kind switch
        {
            RunKind.Repair => 0,
            RunKind.Snapshot when string.Equals(run.Run.Reason, RunReasons.Interval, StringComparison.Ordinal) => 1,
            RunKind.Snapshot => 2,
            _ => 3,
        };
    }

    /// <summary>
    /// A run's publication log events: <c>export_started</c> in the cycle that first reads an export, and
    /// <c>export_completed</c> or <c>snapshot_completed</c> in the one that reads an export or a snapshot to its end. Each
    /// carries the table, the kind and the run's tag twice, a completion its rows, and <c>detail</c> the run's number,
    /// reason and request. A purge summary's first repair logs the summary's <c>gap</c> in the cycle that first reads it,
    /// and a writer gap's repair its gap the same way.
    /// </summary>
    public static class RunEvents
    {
        /// <summary>
        /// The <c>gap</c> event's reason for batches the adapter purged before the publisher consumed them.
        /// </summary>
        public const string PurgeGapReason = "purged before publication";

        /// <summary>
        /// The <c>gap</c> event's reason for rows a copy of the adapter wrote without announcing them.
        /// </summary>
        public const string WriterGapReason = "written without announcement";

        const string PurgeGapSubject = "A purge summary's gap";
        static readonly string[] PurgeGapFields = ["source", "summary", "first_manifest_id", "last_manifest_id", "batches", "rows", "stamp_min", "stamp_max", "key_min", "key_max", "windows"];

        /// <summary>
        /// A purge summary's <c>gap</c>, from the details its first repair carries: the table, the batches' first and last
        /// manifest ids, their rows and their keys, and <c>detail</c> the details as stored.
        /// </summary>
        /// <exception cref="ArgumentException">The run isn't a purge summary's repair carrying its details.</exception>
        /// <exception cref="InvalidDataException">The details aren't a purge summary's.</exception>
        public static PublicationLogEvent PurgeGap(ExportRunRow run, DateTime recordedUtc)
        {
            ArgumentNullException.ThrowIfNull(run);
            if (run.Kind != RunKind.Repair || string.Equals(run.Reason, RunReasons.PurgeSummary, StringComparison.Ordinal) == false || run.GapDetail is not string detail)
            {
                throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} isn't a purge summary's repair carrying the summary's details.", nameof(run));
            }
            using var document = StoredJson.Parse(detail, PurgeGapSubject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, PurgeGapFields, PurgeGapSubject);
            if (string.Equals(StoredJson.String(root, "source", PurgeGapSubject), RunReasons.PurgeSummary, StringComparison.Ordinal) == false)
            {
                throw new InvalidDataException($"{PurgeGapSubject} on run {run.RunNumber} of {run.TableName} isn't from a purge summary.");
            }
            var first = StoredJson.Int64(root, "first_manifest_id", PurgeGapSubject);
            var last = StoredJson.Int64(root, "last_manifest_id", PurgeGapSubject);
            var rows = StoredJson.Int64(root, "rows", PurgeGapSubject);
            var keyFrom = StoredJson.NullableTime(root, "key_min", PurgeGapSubject);
            var keyTo = StoredJson.NullableTime(root, "key_max", PurgeGapSubject);
            // The publication log refuses these, so they're refused before the cycle is recorded.
            if (last < first || rows < 0 || (keyFrom == null) != (keyTo == null) || keyTo < keyFrom)
            {
                throw new InvalidDataException($"{PurgeGapSubject} on run {run.RunNumber} of {run.TableName} has its manifest ids, its rows or its keys out of order.");
            }
            return new PublicationLogEvent(PublicationLogEventType.Gap, recordedUtc, TableName: run.TableName, PositionFirst: first, PositionLast: last, RowCount: rows, KeyFrom: keyFrom, KeyTo: keyTo, Reason: PurgeGapReason, Detail: detail);
        }

        /// <summary>
        /// A writer gap's <c>gap</c>, from its repair as it starts reading: the table, the repair's keys, and <c>detail</c>
        /// the gap's details, the repair's stamps, and what it can't guarantee. The writes carry no manifest ids, and no
        /// one counted them.
        /// </summary>
        /// <exception cref="ArgumentException">The run isn't an ended writer-gap repair carrying its gap's
        /// details.</exception>
        /// <exception cref="InvalidDataException">The details aren't a writer gap's, or the gap hasn't ended by them, or the
        /// repair's keys are out of order.</exception>
        public static PublicationLogEvent WriterGap(ExportRunRow run, DateTime recordedUtc)
        {
            ArgumentNullException.ThrowIfNull(run);
            if (run.Kind != RunKind.Repair || string.Equals(run.Reason, RunReasons.WriterGap, StringComparison.Ordinal) == false || run.GapDetail is not string stored || run.StampMin is not DateTime stampMin || run.StampMax is not DateTime stampMax)
            {
                throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} isn't an ended writer-gap repair carrying its gap's details.", nameof(run));
            }
            var gap = WriterGapDetail.Parse(stored);
            // The publication log refuses keys out of order, so they're refused before the cycle is recorded.
            if (gap.EndedBy == null || (run.KeyMin == null) != (run.KeyMax == null) || run.KeyMax < run.KeyMin)
            {
                throw new InvalidDataException($"Writer-gap repair {run.RunNumber} of {run.TableName} has details whose gap hasn't ended, or its keys out of order.");
            }
            var detail = StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("source", RunReasons.WriterGap);
                writer.WriteNumber("run", run.RunNumber);
                writer.WriteString("service", gap.ServiceId);
                writer.WriteString("machine", gap.MachineName);
                writer.WriteString("found", gap.Found);
                StoredJson.WriteTime(writer, "announced", gap.AnnouncedUtc);
                StoredJson.WriteTime(writer, "unannounced", gap.UnannouncedUtc);
                writer.WriteString("ended_by", gap.EndedBy);
                writer.WriteNumber("lookback_days", gap.LookbackDays);
                StoredJson.WriteTime(writer, "stamp_min", stampMin);
                StoredJson.WriteTime(writer, "stamp_max", stampMax);
                writer.WriteStartArray("not_guaranteed");
                if (run.KeyMin is DateTime keyMin)
                {
                    writer.WriteStringValue($"rows keyed before {MarkerContent.FormatTime(keyMin)}");
                }
                if (run.KeyMax is DateTime keyMax)
                {
                    writer.WriteStringValue($"rows keyed after {MarkerContent.FormatTime(keyMax)}");
                }
                writer.WriteStringValue($"stamps more than {WriterGaps.StampMargin.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes from the database's clock");
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
            return new PublicationLogEvent(PublicationLogEventType.Gap, recordedUtc, TableName: run.TableName, KeyFrom: run.KeyMin, KeyTo: run.KeyMax, Reason: WriterGapReason, Detail: detail);
        }

        /// <summary>
        /// An export's <c>export_started</c>.
        /// </summary>
        public static PublicationLogEvent Started(ExportRunRow run, DateTime recordedUtc)
        {
            ArgumentNullException.ThrowIfNull(run);
            if (run.Kind != RunKind.Export)
            {
                throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} isn't an export; only exports log their start.", nameof(run));
            }
            return new PublicationLogEvent(PublicationLogEventType.ExportStarted, recordedUtc, TableName: run.TableName, Kind: OutputKind.Export, PositionFirst: run.PositionTag, PositionLast: run.PositionTag, Detail: Detail(run));
        }

        /// <summary>
        /// An export's <c>export_completed</c> or a snapshot's <c>snapshot_completed</c>.
        /// </summary>
        /// <param name="run">The run.</param>
        /// <param name="rows">Every row it wrote, over all its cycles.</param>
        /// <param name="recordedUtc">When, by the publisher's clock.</param>
        public static PublicationLogEvent Completed(ExportRunRow run, long rows, DateTime recordedUtc)
        {
            ArgumentNullException.ThrowIfNull(run);
            ArgumentOutOfRangeException.ThrowIfNegative(rows);
            var type = run.Kind switch
            {
                RunKind.Export => PublicationLogEventType.ExportCompleted,
                RunKind.Snapshot => PublicationLogEventType.SnapshotCompleted,
                _ => throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} is a {run.Kind.ToString().ToLowerInvariant()}, which has no completion event.", nameof(run)),
            };
            return new PublicationLogEvent(type, recordedUtc, TableName: run.TableName, Kind: run.Kind.ToOutputKind(), PositionFirst: run.PositionTag, PositionLast: run.PositionTag, RowCount: rows, Detail: Detail(run));
        }

        static string Detail(ExportRunRow run) => StoredJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("run", run.RunNumber);
            writer.WriteString("reason", run.Reason);
            if (run.RequestId == null)
            {
                writer.WriteNull("request_id");
            }
            else
            {
                writer.WriteString("request_id", run.RequestId);
            }
            writer.WriteEndObject();
        });
    }
}
