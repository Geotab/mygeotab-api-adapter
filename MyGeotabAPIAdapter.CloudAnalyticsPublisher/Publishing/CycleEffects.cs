using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// A stream a cycle consumed: its cursor moves to the last entry consumed, whose fingerprint the marker records.
    /// </summary>
    /// <param name="TableName">The stream's table.</param>
    /// <param name="ServiceId">The stream's writing service.</param>
    /// <param name="LastConsumed">The last entry consumed; its id becomes the cursor.</param>
    public sealed record StreamEffect(string TableName, string ServiceId, ManifestFingerprint LastConsumed);

    /// <summary>
    /// A switched-off table whose entries a cycle consumed unread: the lowest partition key among them, which its export
    /// starts from once it's switched back on.
    /// </summary>
    /// <param name="TableName">The table.</param>
    /// <param name="SkippedKeyMin">The lowest key consumed unread in the cycle.</param>
    public sealed record TableEffect(string TableName, DateTime SkippedKeyMin);

    /// <summary>
    /// A run a cycle read from: where it stands once the cycle is applied, and the tag its files carry.
    /// </summary>
    /// <param name="TableName">The run's table.</param>
    /// <param name="RunNumber">Its number.</param>
    /// <param name="State">Running, or done when the cycle read it to its end.</param>
    /// <param name="ResumeAfter">The last key of its last chunk, as JSON; the next cycle reads after it.</param>
    /// <param name="NextChunkNumber">The number its next chunk or part takes.</param>
    /// <param name="NextPeriodStart">An export's next period's start.</param>
    /// <param name="RecordsWritten">The rows its files hold, this cycle's included.</param>
    /// <param name="PositionTag">The tag its files carry: the stored one, or a writer-gap repair's, fixed by this cycle.</param>
    /// <param name="TagFingerprint">The manifest row with the tag's id when the files were built, if the tag is one and
    /// the row was there; the marker records it.</param>
    /// <param name="SnapshotStartedUtc">When this cycle began reading the snapshot, by the publisher's clock, if it was its
    /// first read; its table's last snapshot start rises to it. Null for any other run or read.</param>
    public sealed record RunEffect(string TableName, int RunNumber, RunState State, string? ResumeAfter, int NextChunkNumber, DateTime? NextPeriodStart, long RecordsWritten, long PositionTag, ManifestFingerprint? TagFingerprint, DateTime? SnapshotStartedUtc = null);

    /// <summary>
    /// What applying a cycle changes in <c>gcap</c>, recorded with the cycle before any of its files is written and applied
    /// once the marker holds them: each stream's new cursor, each switched-off table's skipped keys, each run's progress,
    /// and each snapshot's first read. A cursor and a run only move forward.
    /// </summary>
    /// <param name="Streams">The streams the cycle consumed.</param>
    /// <param name="Tables">The switched-off tables whose entries it consumed unread.</param>
    /// <param name="Runs">The runs it read from.</param>
    public sealed record CycleEffects(IReadOnlyList<StreamEffect> Streams, IReadOnlyList<TableEffect> Tables, IReadOnlyList<RunEffect> Runs)
    {
        const string Subject = "A pending cycle's effects";
        static readonly string[] Fields = ["streams", "tables", "runs"];
        static readonly string[] StreamFields = ["table", "service", "fingerprint"];
        static readonly string[] TableFields = ["table", "skipped_key_min"];
        static readonly string[] RunFields = ["table", "run", "state", "resume_after", "next_chunk", "next_period_start", "records_written", "tag", "tag_fingerprint", "snapshot_started"];

        /// <summary>
        /// Effects with no runs.
        /// </summary>
        public CycleEffects(IReadOnlyList<StreamEffect> streams, IReadOnlyList<TableEffect> tables)
            : this(streams, tables, [])
        {
        }

        /// <summary>
        /// No effects.
        /// </summary>
        public static CycleEffects None { get; } = new([], [], []);

        /// <summary>
        /// Whether applying them changes nothing.
        /// </summary>
        public bool IsEmpty => Streams.Count == 0 && Tables.Count == 0 && Runs.Count == 0;

        /// <summary>
        /// The effects as stored in <c>gcap.PendingCycle.Effects</c>.
        /// </summary>
        public string ToJson()
        {
            Validate();
            return StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("streams");
                foreach (var stream in Streams)
                {
                    writer.WriteStartObject();
                    writer.WriteString("table", stream.TableName);
                    writer.WriteString("service", stream.ServiceId);
                    StoredJson.WriteFingerprint(writer, "fingerprint", stream.LastConsumed);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("tables");
                foreach (var table in Tables)
                {
                    writer.WriteStartObject();
                    writer.WriteString("table", table.TableName);
                    StoredJson.WriteTime(writer, "skipped_key_min", table.SkippedKeyMin);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteStartArray("runs");
                foreach (var run in Runs)
                {
                    writer.WriteStartObject();
                    writer.WriteString("table", run.TableName);
                    writer.WriteNumber("run", run.RunNumber);
                    writer.WriteString("state", StateName(run.State));
                    StoredJson.WriteString(writer, "resume_after", run.ResumeAfter);
                    writer.WriteNumber("next_chunk", run.NextChunkNumber);
                    StoredJson.WriteTime(writer, "next_period_start", run.NextPeriodStart);
                    writer.WriteNumber("records_written", run.RecordsWritten);
                    writer.WriteNumber("tag", run.PositionTag);
                    if (run.TagFingerprint is ManifestFingerprint fingerprint)
                    {
                        StoredJson.WriteFingerprint(writer, "tag_fingerprint", fingerprint);
                    }
                    else
                    {
                        writer.WriteNull("tag_fingerprint");
                    }
                    StoredJson.WriteTime(writer, "snapshot_started", run.SnapshotStartedUtc);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }

        /// <summary>
        /// Reads effects as stored.
        /// </summary>
        /// <exception cref="InvalidDataException">They aren't effects this release wrote.</exception>
        public static CycleEffects Parse(string json)
        {
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            var streams = StoredJson.Array(root, "streams", Subject).Select(element =>
            {
                StoredJson.RequireFields(element, StreamFields, $"{Subject}' stream");
                return new StreamEffect(
                    StoredJson.String(element, "table", Subject),
                    StoredJson.String(element, "service", Subject),
                    StoredJson.Fingerprint(element.GetProperty("fingerprint"), $"{Subject}' fingerprint"));
            }).ToList();
            var tables = StoredJson.Array(root, "tables", Subject).Select(element =>
            {
                StoredJson.RequireFields(element, TableFields, $"{Subject}' table");
                return new TableEffect(StoredJson.String(element, "table", Subject), StoredJson.Time(element, "skipped_key_min", Subject));
            }).ToList();
            var runs = StoredJson.Array(root, "runs", Subject).Select(element =>
            {
                var subject = $"{Subject}' run";
                StoredJson.RequireFields(element, RunFields, subject);
                var state = StoredJson.String(element, "state", subject);
                var fingerprint = element.GetProperty("tag_fingerprint");
                return new RunEffect(
                    StoredJson.String(element, "table", subject),
                    StoredJson.Int32(element, "run", subject),
                    state == StateName(RunState.Running) ? RunState.Running : state == StateName(RunState.Done) ? RunState.Done : throw new InvalidDataException($"{subject}'s state {state} isn't one a cycle sets."),
                    StoredJson.NullableString(element, "resume_after", subject),
                    StoredJson.Int32(element, "next_chunk", subject),
                    StoredJson.NullableTime(element, "next_period_start", subject),
                    StoredJson.Int64(element, "records_written", subject),
                    StoredJson.Int64(element, "tag", subject),
                    fingerprint.ValueKind == JsonValueKind.Null ? null : StoredJson.Fingerprint(fingerprint, $"{subject}'s tag fingerprint"),
                    StoredJson.NullableTime(element, "snapshot_started", subject));
            }).ToList();
            var effects = new CycleEffects(streams, tables, runs);
            try
            {
                effects.Validate();
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"{Subject} are inconsistent: {exception.Message}", exception);
            }
            return effects;
        }

        /// <summary>
        /// Checks that no stream, table or run appears twice, that every cursor is a real entry, and that every run moves
        /// to running or done with numbers a run can have.
        /// </summary>
        /// <exception cref="ArgumentException">They aren't.</exception>
        public void Validate()
        {
            ArgumentNullException.ThrowIfNull(Streams);
            ArgumentNullException.ThrowIfNull(Tables);
            ArgumentNullException.ThrowIfNull(Runs);
            if (Streams.Select(stream => (stream.TableName, stream.ServiceId)).Distinct().Count() != Streams.Count)
            {
                throw new ArgumentException("A stream appears twice.");
            }
            if (Streams.Any(stream => stream.LastConsumed == null || stream.LastConsumed.Id < 1))
            {
                throw new ArgumentException("A stream's cursor isn't a manifest id.");
            }
            if (Tables.Select(table => table.TableName).Distinct(StringComparer.Ordinal).Count() != Tables.Count)
            {
                throw new ArgumentException("A table appears twice.");
            }
            if (Runs.Any(run => run == null || string.IsNullOrEmpty(run.TableName) || run.RunNumber < 1))
            {
                throw new ArgumentException("A run effect names no run.");
            }
            if (Runs.Select(run => (run.TableName, run.RunNumber)).Distinct().Count() != Runs.Count)
            {
                throw new ArgumentException("A run appears twice.");
            }
            foreach (var run in Runs)
            {
                if (run.State != RunState.Running && run.State != RunState.Done)
                {
                    throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} can only become running or done, not {run.State}.");
                }
                if (run.NextChunkNumber < 1 || run.RecordsWritten < 0 || run.PositionTag < 0)
                {
                    throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} has a chunk number below 1, or a row count or tag below 0.");
                }
                if (run.TagFingerprint is ManifestFingerprint fingerprint && fingerprint.Id != run.PositionTag)
                {
                    throw new ArgumentException($"Run {run.RunNumber} of {run.TableName}'s tag fingerprint is manifest row {fingerprint.Id}'s, not its tag's.");
                }
            }
        }

        static string StateName(RunState state) => state switch
        {
            RunState.Running => "running",
            RunState.Done => "done",
            _ => throw new ArgumentException($"A cycle never sets a run {state}."),
        };
    }
}
