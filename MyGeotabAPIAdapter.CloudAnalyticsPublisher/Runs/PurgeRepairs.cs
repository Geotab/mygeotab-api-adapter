using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// What a cycle's start makes of the purge summaries.
    /// </summary>
    /// <param name="Requests">The repairs, in catalog order, then by summary and by window.</param>
    /// <param name="ConsumedSummaryIds">Every summary the repairs read again, and every one that needs no repair: each is
    /// deleted in the repairs' insert transaction.</param>
    /// <param name="Dropped">The summaries deleted without a repair, and why, for the log.</param>
    /// <param name="SkippedKeys">The switched-off tables' skipped keys, lowered in the same transaction: each the lowest
    /// key among the table's summaries, for its export once it's switched back on.</param>
    public sealed record PurgeRepairPlan(IReadOnlyList<RunRequest> Requests, IReadOnlyList<long> ConsumedSummaryIds, IReadOnlyList<(PurgeSummaryRow Summary, string Why)> Dropped, IReadOnlyList<TableEffect> SkippedKeys)
    {
        /// <summary>
        /// No summary, nothing to do.
        /// </summary>
        public static PurgeRepairPlan None { get; } = new([], [], [], []);
    }

    /// <summary>
    /// Purge summaries into repairs. Each summary of a switched-on table becomes one repair per window of its key ranges,
    /// each over the summary's stamps, the batches' brackets included, so one outlier batch doesn't widen the whole read;
    /// a reference table's becomes one over its stamps alone. The first of a summary's repairs carries the summary's
    /// details, for the one gap event its first read logs. A summary whose manifest ids are all at or below its stream's
    /// cursor before the summary was written covered rows already published, and a partitioned table's with no keys
    /// covered batches that wrote no keyed row: each is deleted without a repair. A switched-off table's summaries are
    /// deleted without a repair too, a partitioned table's lowest key becoming its skipped key, so its export starts
    /// there once it's switched back on; a reference table's is snapshotted whole then. The skip may have taken those
    /// keys already, and the lower one stands, so the cursor doesn't matter.
    /// </summary>
    public static class PurgeRepairs
    {
        const string KeyTimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// The repairs <paramref name="summaries"/> need, and the summaries to delete.
        /// </summary>
        /// <param name="summaries">Every purge summary.</param>
        /// <param name="cursors">Each stream's last consumed manifest id, as it was before any of the summaries was
        /// written; a stream it leaves out is taken at 0.</param>
        /// <param name="switchedOn">The switched-on tables.</param>
        public static PurgeRepairPlan Plan(IReadOnlyList<PurgeSummaryRow> summaries, IReadOnlyDictionary<(string TableName, string ServiceId), long> cursors, IReadOnlyCollection<string> switchedOn)
        {
            ArgumentNullException.ThrowIfNull(summaries);
            ArgumentNullException.ThrowIfNull(cursors);
            ArgumentNullException.ThrowIfNull(switchedOn);
            var on = switchedOn.ToHashSet(StringComparer.Ordinal);
            var requests = new List<RunRequest>();
            var consumed = new List<long>();
            var dropped = new List<(PurgeSummaryRow Summary, string Why)>();
            var skippedKeys = new List<TableEffect>();
            foreach (var table in TableDeclarations.All)
            {
                if (GcapStreamCatalog.Streams.FirstOrDefault(stream => string.Equals(stream.TableName, table.TableName, StringComparison.Ordinal)) is not GcapStream stream)
                {
                    continue;
                }
                var tableSummaries = summaries.Where(summary => string.Equals(summary.TableName, stream.TableName, StringComparison.Ordinal) && string.Equals(summary.ServiceId, stream.ServiceId, StringComparison.Ordinal)).OrderBy(summary => summary.Id).ToList();
                if (on.Contains(table.TableName) == false)
                {
                    Skip(table, tableSummaries, consumed, dropped, skippedKeys);
                    continue;
                }
                var cursor = cursors.GetValueOrDefault((stream.TableName, stream.ServiceId));
                foreach (var summary in tableSummaries)
                {
                    consumed.Add(summary.Id);
                    if (summary.LastManifestId <= cursor)
                    {
                        dropped.Add((summary, "its batches were all at or below the stream's cursor before it was written, so their rows were published"));
                        continue;
                    }
                    IReadOnlyList<(DateTime? Min, DateTime? Max)> windows = table.PartitionKey == null ? [(null, null)] : Windows(summary);
                    if (windows.Count == 0)
                    {
                        dropped.Add((summary, "its batches wrote no row with a key, so there's nothing to read again"));
                        continue;
                    }
                    for (var index = 0; index < windows.Count; index++)
                    {
                        requests.Add(new RunRequest(table.TableName, RunKind.Repair, RunReasons.PurgeSummary,
                            KeyMin: windows[index].Min, KeyMax: windows[index].Max, StampMin: summary.StampMin, StampMax: summary.StampMax,
                            GapDetail: index == 0 ? Detail(summary, windows.Count) : null));
                    }
                }
            }
            return new PurgeRepairPlan(requests, consumed, dropped, skippedKeys);
        }

        // A switched-off table's summaries: each deleted without a repair, and the lowest key among them, or among their key
        // windows when one has none, kept as the table's skipped key.
        static void Skip(TableDeclaration table, IReadOnlyList<PurgeSummaryRow> summaries, List<long> consumed, List<(PurgeSummaryRow Summary, string Why)> dropped, List<TableEffect> skippedKeys)
        {
            DateTime? lowest = null;
            foreach (var summary in summaries)
            {
                consumed.Add(summary.Id);
                if (table.PartitionKey == null)
                {
                    dropped.Add((summary, "its table is switched off, and is snapshotted whole once it's switched back on"));
                    continue;
                }
                if ((summary.KeyMin ?? Windows(summary).Select(window => window.Min).Min()) is not DateTime start)
                {
                    dropped.Add((summary, "its table is switched off, and its batches wrote no row with a key"));
                    continue;
                }
                dropped.Add((summary, $"its table is switched off, so its export starts at or before {start.ToString(KeyTimeFormat, CultureInfo.InvariantCulture)} once it's switched back on"));
                if (lowest == null || start < lowest)
                {
                    lowest = start;
                }
            }
            if (lowest is DateTime key)
            {
                skippedKeys.Add(new TableEffect(table.TableName, key));
            }
        }

        // A partitioned table's summary's windows: its key ranges, or one over its keys if it has none to read; none when
        // it has no keys.
        static IReadOnlyList<(DateTime? Min, DateTime? Max)> Windows(PurgeSummaryRow summary)
        {
            if (summary.KeyRanges is string ranges)
            {
                try
                {
                    var windows = ParseKeyRanges(ranges);
                    if (windows.Count > 0)
                    {
                        return windows;
                    }
                }
                catch (Exception exception) when (exception is JsonException or FormatException or InvalidDataException)
                {
                    logger.Warn($"Purge summary {summary.Id.ToString(CultureInfo.InvariantCulture)} of {summary.TableName} has key ranges that can't be read, so its repair reads from its lowest key to its highest instead: {exception.Message}");
                }
            }
            return summary.KeyMin is DateTime min && summary.KeyMax is DateTime max ? [(min, max)] : [];
        }

        // The adapter's KeyRanges: a JSON array of {"KeyMin": ..., "KeyMax": ...}, each an inclusive window in UTC.
        internal static IReadOnlyList<(DateTime? Min, DateTime? Max)> ParseKeyRanges(string json)
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The key ranges aren't a list.");
            }
            var windows = new List<(DateTime? Min, DateTime? Max)>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var min = ParseKeyTime(element, "KeyMin");
                var max = ParseKeyTime(element, "KeyMax");
                if (max < min)
                {
                    throw new InvalidDataException($"A key window ends before it starts: {min.ToString(KeyTimeFormat, CultureInfo.InvariantCulture)} to {max.ToString(KeyTimeFormat, CultureInfo.InvariantCulture)}.");
                }
                windows.Add((min, max));
            }
            return windows.OrderBy(window => window.Min).ToList();
        }

        static DateTime ParseKeyTime(JsonElement window, string name) =>
            window.ValueKind == JsonValueKind.Object && window.TryGetProperty(name, out var bound) && bound.ValueKind == JsonValueKind.String
                ? DateTime.ParseExact(bound.GetString()!, KeyTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
                : throw new InvalidDataException($"A key window's {name} is missing, or isn't a time.");

        // The summary, for the gap event of its first repair.
        static string Detail(PurgeSummaryRow summary, int windows) => StoredJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("source", RunReasons.PurgeSummary);
            writer.WriteNumber("summary", summary.Id);
            writer.WriteNumber("first_manifest_id", summary.FirstManifestId);
            writer.WriteNumber("last_manifest_id", summary.LastManifestId);
            writer.WriteNumber("batches", summary.BatchCount);
            writer.WriteNumber("rows", summary.RecordCountTotal);
            StoredJson.WriteTime(writer, "stamp_min", summary.StampMin);
            StoredJson.WriteTime(writer, "stamp_max", summary.StampMax);
            StoredJson.WriteTime(writer, "key_min", summary.KeyMin);
            StoredJson.WriteTime(writer, "key_max", summary.KeyMax);
            writer.WriteNumber("windows", windows);
            writer.WriteEndObject();
        });
    }
}
