using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.Database;
using System.Globalization;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// A manifest row's identity: its id, stamp range and row count. The marker keeps one for the last entry each stream
    /// consumed, and one for the row a run's highest tag came from, so a database restored from a backup, whose rewound
    /// sequence may have reused an id for another batch, is told from one that still holds what the lake has.
    /// </summary>
    /// <param name="Id">The manifest row's id.</param>
    /// <param name="StampMin">Its <c>StampMin</c>.</param>
    /// <param name="StampMax">Its <c>StampMax</c>.</param>
    /// <param name="RecordCount">Its <c>RecordCount</c>.</param>
    public sealed record ManifestFingerprint(long Id, DateTime StampMin, DateTime StampMax, int RecordCount);

    /// <summary>
    /// A stream's entry in the marker: the service that writes it, and the last manifest entry the lake has from it.
    /// </summary>
    /// <param name="ServiceId">The stream's writing service, as the catalog names it.</param>
    /// <param name="LastConsumed">The last entry consumed.</param>
    public sealed record MarkerStream(string ServiceId, ManifestFingerprint LastConsumed);

    /// <summary>
    /// A table's runs in the marker: the last run number reserved, and for a streamed table the highest position tag its
    /// runs have published, with the fingerprint of the manifest row that had that id (null if the row was gone).
    /// </summary>
    /// <param name="LastRunNumber">The last run number reserved, from 1.</param>
    /// <param name="MaxTag">The highest tag a published run file of the table carries, if any.</param>
    /// <param name="MaxTagFingerprint">The manifest row with that id, when it was still there.</param>
    public sealed record MarkerRuns(int LastRunNumber, long? MaxTag, ManifestFingerprint? MaxTagFingerprint);

    /// <summary>
    /// The content of the destination's marker, <c>_publisher/marker.json</c>: what the lake holds, so the publisher can
    /// tell a crash from a restore, a new destination or another database at every start. It's one compact JSON object
    /// in UTF-8, its fields in a fixed order and its maps sorted by key, so the same content always
    /// gives the same bytes. Reading is strict: an unknown layout, a missing or unknown field, or a value of the wrong
    /// kind is refused, naming the field, so a damaged marker never passes for a good one.
    /// </summary>
    /// <param name="DestinationId">The destination's id, set when the marker was created.</param>
    /// <param name="InstanceId">The <c>gcap</c> instance that last started a generation here.</param>
    /// <param name="Source">The source, <c>_publisher_source</c>, as of that generation.</param>
    /// <param name="Generation">The generation number.</param>
    /// <param name="GenerationToken">The generation's token, in every file name.</param>
    /// <param name="GenerationReason">Why the generation started.</param>
    /// <param name="GenerationStartedUtc">When it was reserved, by the publisher's clock.</param>
    /// <param name="LogNumber">The last applied cycle's log number; 0 before the first.</param>
    /// <param name="CycleNumber">The last applied cycle's number; 0 before the first.</param>
    /// <param name="CycleId">The last applied cycle's id within this generation: null before the first, and from a
    /// generation's reservation until that generation's first marker swap, so the cycle that swaps it logs
    /// <c>generation_started</c> (<see cref="OwesGenerationStarted"/>).</param>
    /// <param name="AnnouncedCycleId">The cycle in progress, from its announcement to its marker swap.</param>
    /// <param name="AnnouncedLogNumber">That cycle's log number.</param>
    /// <param name="Streams">Each stream's last consumed entry, by table name.</param>
    /// <param name="Runs">Each table's runs, by table name.</param>
    /// <param name="MaxPosition">The highest manifest id any published file carries, if any.</param>
    /// <param name="PublisherVersion">The version of the publisher that wrote this content.</param>
    /// <param name="UpdatedUtc">When it was written, by that publisher's clock.</param>
    /// <param name="WriteId">Set anew by every write, so a write can recognise its own content after a retry.</param>
    /// <param name="Version">Raised by every write, from 1.</param>
    public sealed record MarkerContent(
        Guid DestinationId,
        Guid InstanceId,
        string Source,
        long Generation,
        string GenerationToken,
        string GenerationReason,
        DateTime GenerationStartedUtc,
        long LogNumber,
        long CycleNumber,
        Guid? CycleId,
        Guid? AnnouncedCycleId,
        long? AnnouncedLogNumber,
        IReadOnlyDictionary<string, MarkerStream> Streams,
        IReadOnlyDictionary<string, MarkerRuns> Runs,
        long? MaxPosition,
        string PublisherVersion,
        DateTime UpdatedUtc,
        string WriteId,
        long Version)
    {
        /// <summary>
        /// The layout this release reads and writes, the marker's <c>layout_version</c>.
        /// </summary>
        public const int LayoutVersion = 1;

        /// <summary>
        /// The longest generation reason (<c>gcap.PublisherInstance.PendingGenerationReason</c>).
        /// </summary>
        public const int MaxReasonLength = 30;

        /// <summary>
        /// The format of every time in the marker: UTC, with all seven decimals, so a value read back is the value written.
        /// </summary>
        public const string TimeFormat = "yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fffffff'Z'";

        static readonly string[] FieldOrder =
        [
            "layout_version", "destination_id", "instance_id", "source", "generation", "generation_token", "generation_reason",
            "generation_started_utc", "log_number", "cycle_number", "cycle_id", "announced_cycle_id", "announced_log_number",
            "runs", "streams", "max_position", "publisher_version", "updated_utc", "write_id", "version",
        ];

        static readonly string[] StreamFields = ["service", "id", "stamp_min", "stamp_max", "record_count"];
        static readonly string[] FingerprintFields = ["id", "stamp_min", "stamp_max", "record_count"];
        static readonly string[] RunsFields = ["last_run_number", "max_tag", "max_tag_fingerprint"];

        /// <summary>
        /// A new write id: 32 lowercase hexadecimal characters.
        /// </summary>
        public static string NewWriteId() => Guid.NewGuid().ToString("N");

        /// <summary>
        /// Whether the next cycle's log carries <c>generation_started</c>: no cycle has swapped the marker since the
        /// generation was reserved. It's read from the marker, not remembered, so a crash between a generation's start and
        /// its first cycle doesn't lose the event.
        /// </summary>
        public bool OwesGenerationStarted => CycleId == null;

        /// <summary>
        /// The content as the marker's bytes. Every field is checked first, so content that couldn't be read back is never
        /// written.
        /// </summary>
        public byte[] ToBytes()
        {
            Validate();
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("layout_version", LayoutVersion);
                writer.WriteString("destination_id", FormatUuid(DestinationId));
                writer.WriteString("instance_id", FormatUuid(InstanceId));
                writer.WriteString("source", Source);
                writer.WriteNumber("generation", Generation);
                writer.WriteString("generation_token", GenerationToken);
                writer.WriteString("generation_reason", GenerationReason);
                writer.WriteString("generation_started_utc", FormatTime(GenerationStartedUtc));
                writer.WriteNumber("log_number", LogNumber);
                writer.WriteNumber("cycle_number", CycleNumber);
                WriteNullableUuid(writer, "cycle_id", CycleId);
                WriteNullableUuid(writer, "announced_cycle_id", AnnouncedCycleId);
                WriteNullableNumber(writer, "announced_log_number", AnnouncedLogNumber);
                writer.WriteStartObject("runs");
                foreach (var (table, runs) in Runs.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject(table);
                    writer.WriteNumber("last_run_number", runs.LastRunNumber);
                    WriteNullableNumber(writer, "max_tag", runs.MaxTag);
                    if (runs.MaxTagFingerprint == null)
                    {
                        writer.WriteNull("max_tag_fingerprint");
                    }
                    else
                    {
                        writer.WriteStartObject("max_tag_fingerprint");
                        WriteFingerprintFields(writer, runs.MaxTagFingerprint);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                writer.WriteStartObject("streams");
                foreach (var (table, entry) in Streams.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject(table);
                    writer.WriteString("service", entry.ServiceId);
                    WriteFingerprintFields(writer, entry.LastConsumed);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
                WriteNullableNumber(writer, "max_position", MaxPosition);
                writer.WriteString("publisher_version", PublisherVersion);
                writer.WriteString("updated_utc", FormatTime(UpdatedUtc));
                writer.WriteString("write_id", WriteId);
                writer.WriteNumber("version", Version);
                writer.WriteEndObject();
            }
            return stream.ToArray();
        }

        /// <summary>
        /// Reads a marker's bytes.
        /// </summary>
        /// <exception cref="MarkerFormatException">The bytes aren't a marker this release can read; the message names the
        /// field.</exception>
        public static MarkerContent Parse(ReadOnlySpan<byte> bytes)
        {
            JsonDocument document;
            try
            {
                // A duplicate property would let two values pass for one, so the reader refuses it.
                document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            }
            catch (JsonException exception)
            {
                throw new MarkerFormatException($"The marker isn't valid JSON: {exception.Message}", exception);
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new MarkerFormatException("The marker isn't a JSON object.");
                }
                // The layout first: a later release's marker is named as such, whatever else it holds.
                if (root.TryGetProperty("layout_version", out var layout) == false)
                {
                    throw new MarkerFormatException("The marker has no layout_version.");
                }
                if (layout.ValueKind != JsonValueKind.Number || layout.TryGetInt32(out var layoutVersion) == false || layoutVersion != LayoutVersion)
                {
                    throw new MarkerFormatException($"The marker's layout_version is {layout.GetRawText()}; this release reads layout {LayoutVersion.ToString(CultureInfo.InvariantCulture)} only. A later release wrote it, or it was edited.");
                }
                RequireExactFields(root, FieldOrder, "The marker");
                var content = new MarkerContent(
                    DestinationId: ReadUuid(root, "destination_id"),
                    InstanceId: ReadUuid(root, "instance_id"),
                    Source: ReadString(root, "source"),
                    Generation: ReadInt64(root, "generation"),
                    GenerationToken: ReadString(root, "generation_token"),
                    GenerationReason: ReadString(root, "generation_reason"),
                    GenerationStartedUtc: ReadTime(root, "generation_started_utc"),
                    LogNumber: ReadInt64(root, "log_number"),
                    CycleNumber: ReadInt64(root, "cycle_number"),
                    CycleId: ReadNullableUuid(root, "cycle_id"),
                    AnnouncedCycleId: ReadNullableUuid(root, "announced_cycle_id"),
                    AnnouncedLogNumber: ReadNullableInt64(root, "announced_log_number"),
                    Streams: ReadStreams(root.GetProperty("streams")),
                    Runs: ReadRuns(root.GetProperty("runs")),
                    MaxPosition: ReadNullableInt64(root, "max_position"),
                    PublisherVersion: ReadString(root, "publisher_version"),
                    UpdatedUtc: ReadTime(root, "updated_utc"),
                    WriteId: ReadString(root, "write_id"),
                    Version: ReadInt64(root, "version"));
                try
                {
                    content.Validate();
                }
                catch (ArgumentException exception)
                {
                    throw new MarkerFormatException($"The marker's content is inconsistent: {exception.Message}", exception);
                }
                return content;
            }
        }

        /// <summary>
        /// Checks every field against what a marker may hold.
        /// </summary>
        /// <exception cref="ArgumentException">A field holds what no marker may; the message names it.</exception>
        public void Validate()
        {
            Require(DestinationId != Guid.Empty, "destination_id", "is empty");
            Require(InstanceId != Guid.Empty, "instance_id", "is empty");
            Require(string.IsNullOrEmpty(Source) == false && Source.Length <= 58, "source", "must hold 1 to 58 characters");
            Require(Generation >= 1, "generation", "must be at least 1");
            Require(GenerationTokens.IsValid(GenerationToken), "generation_token", $"must be {GenerationTokens.Length.ToString(CultureInfo.InvariantCulture)} lowercase hexadecimal characters");
            Require(string.IsNullOrEmpty(GenerationReason) == false && GenerationReason.Length <= MaxReasonLength, "generation_reason", $"must hold 1 to {MaxReasonLength.ToString(CultureInfo.InvariantCulture)} characters");
            RequireUtc(GenerationStartedUtc, "generation_started_utc");
            Require(LogNumber >= 0, "log_number", "can't be negative");
            Require(CycleNumber >= 0, "cycle_number", "can't be negative");
            Require(CycleNumber > 0 || CycleId == null, "cycle_id", "must be null while cycle_number is 0");
            Require(CycleId != Guid.Empty, "cycle_id", "is empty");
            Require((AnnouncedCycleId == null) == (AnnouncedLogNumber == null), "announced_cycle_id", "and announced_log_number must be set together");
            Require(AnnouncedCycleId != Guid.Empty, "announced_cycle_id", "is empty");
            Require(AnnouncedLogNumber == null || AnnouncedLogNumber == LogNumber + 1, "announced_log_number", "must be one above log_number");
            Require(Streams != null, "streams", "is missing");
            foreach (var (table, entry) in Streams!)
            {
                var stream = GcapStreamCatalog.Streams.FirstOrDefault(candidate => string.Equals(candidate.TableName, table, StringComparison.Ordinal));
                Require(stream != null, $"streams.{table}", "isn't a stream of the catalog");
                Require(entry != null && string.Equals(entry.ServiceId, stream!.ServiceId, StringComparison.Ordinal), $"streams.{table}.service", $"must be {stream!.ServiceId}");
                RequireFingerprint(entry!.LastConsumed, $"streams.{table}");
            }
            Require(Runs != null, "runs", "is missing");
            foreach (var (table, runs) in Runs!)
            {
                var published = PublishedTables.All.FirstOrDefault(candidate => string.Equals(candidate.TableName, table, StringComparison.Ordinal));
                Require(published != null, $"runs.{table}", "isn't a published table");
                Require(runs != null && runs.LastRunNumber >= 1, $"runs.{table}.last_run_number", "must be at least 1");
                Require(runs!.MaxTag == null || runs.MaxTag >= 0, $"runs.{table}.max_tag", "can't be negative");
                // A snapshot table's tags are its run numbers, not manifest ids, so it has none to check.
                Require(runs.MaxTag == null || GcapStreamCatalog.Streams.Any(stream => string.Equals(stream.TableName, table, StringComparison.Ordinal)), $"runs.{table}.max_tag", "must be null: the table isn't streamed");
                Require(runs.MaxTag != null || runs.MaxTagFingerprint == null, $"runs.{table}.max_tag_fingerprint", "needs a max_tag");
                if (runs.MaxTagFingerprint != null)
                {
                    RequireFingerprint(runs.MaxTagFingerprint, $"runs.{table}.max_tag_fingerprint");
                    Require(runs.MaxTagFingerprint.Id == runs.MaxTag, $"runs.{table}.max_tag_fingerprint.id", "must equal max_tag");
                }
            }
            Require(MaxPosition == null || MaxPosition >= 1, "max_position", "must be at least 1");
            Require(string.IsNullOrEmpty(PublisherVersion) == false && PublisherVersion.Length <= 50, "publisher_version", "must hold 1 to 50 characters");
            RequireUtc(UpdatedUtc, "updated_utc");
            Require(WriteId != null && WriteId.Length == 32 && WriteId.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f')), "write_id", "must be 32 lowercase hexadecimal characters");
            Require(Version >= 1, "version", "must be at least 1");
        }

        static void RequireFingerprint(ManifestFingerprint? fingerprint, string field)
        {
            Require(fingerprint != null, field, "has no fingerprint");
            Require(fingerprint!.Id >= 1, $"{field}.id", "must be at least 1");
            RequireUtc(fingerprint.StampMin, $"{field}.stamp_min");
            RequireUtc(fingerprint.StampMax, $"{field}.stamp_max");
            Require(fingerprint.StampMin <= fingerprint.StampMax, $"{field}.stamp_min", "can't be after stamp_max");
            Require(fingerprint.RecordCount >= 0, $"{field}.record_count", "can't be negative");
        }

        static void RequireUtc(DateTime value, string field)
        {
            // Database times come back Unspecified and are UTC; only a local time would be wrong here.
            Require(value.Kind != DateTimeKind.Local, field, "is a local time");
        }

        static void Require(bool condition, string field, string problem)
        {
            if (condition == false)
            {
                throw new ArgumentException($"{field} {problem}.");
            }
        }

        static void RequireExactFields(JsonElement element, IReadOnlyList<string> fields, string what)
        {
            foreach (var field in fields)
            {
                if (element.TryGetProperty(field, out _) == false)
                {
                    throw new MarkerFormatException($"{what} has no {field}.");
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                if (fields.Contains(property.Name, StringComparer.Ordinal) == false)
                {
                    throw new MarkerFormatException($"{what} has a field this release doesn't know: {property.Name}.");
                }
            }
        }

        static IReadOnlyDictionary<string, MarkerStream> ReadStreams(JsonElement element)
        {
            RequireKind(element, JsonValueKind.Object, "streams");
            var streams = new Dictionary<string, MarkerStream>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var field = $"streams.{property.Name}";
                RequireKind(property.Value, JsonValueKind.Object, field);
                RequireExactFields(property.Value, StreamFields, $"The marker's {field}");
                streams.Add(property.Name, new MarkerStream(ReadString(property.Value, "service", field), ReadFingerprintFields(property.Value, field)));
            }
            return streams;
        }

        static IReadOnlyDictionary<string, MarkerRuns> ReadRuns(JsonElement element)
        {
            RequireKind(element, JsonValueKind.Object, "runs");
            var runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var field = $"runs.{property.Name}";
                RequireKind(property.Value, JsonValueKind.Object, field);
                RequireExactFields(property.Value, RunsFields, $"The marker's {field}");
                ManifestFingerprint? fingerprint = null;
                var fingerprintElement = property.Value.GetProperty("max_tag_fingerprint");
                if (fingerprintElement.ValueKind != JsonValueKind.Null)
                {
                    var fingerprintField = $"{field}.max_tag_fingerprint";
                    RequireKind(fingerprintElement, JsonValueKind.Object, fingerprintField);
                    RequireExactFields(fingerprintElement, FingerprintFields, $"The marker's {fingerprintField}");
                    fingerprint = ReadFingerprintFields(fingerprintElement, fingerprintField);
                }
                var lastRunNumber = ReadInt64(property.Value, "last_run_number", field);
                if (lastRunNumber > int.MaxValue)
                {
                    throw new MarkerFormatException($"The marker's {field}.last_run_number is too large.");
                }
                runs.Add(property.Name, new MarkerRuns((int)lastRunNumber, ReadNullableInt64(property.Value, "max_tag", field), fingerprint));
            }
            return runs;
        }

        static ManifestFingerprint ReadFingerprintFields(JsonElement element, string field)
        {
            var recordCount = ReadInt64(element, "record_count", field);
            if (recordCount > int.MaxValue)
            {
                throw new MarkerFormatException($"The marker's {field}.record_count is too large.");
            }
            return new ManifestFingerprint(ReadInt64(element, "id", field), ReadTime(element, "stamp_min", field), ReadTime(element, "stamp_max", field), (int)recordCount);
        }

        static void WriteFingerprintFields(Utf8JsonWriter writer, ManifestFingerprint fingerprint)
        {
            writer.WriteNumber("id", fingerprint.Id);
            writer.WriteString("stamp_min", FormatTime(fingerprint.StampMin));
            writer.WriteString("stamp_max", FormatTime(fingerprint.StampMax));
            writer.WriteNumber("record_count", fingerprint.RecordCount);
        }

        static void WriteNullableUuid(Utf8JsonWriter writer, string name, Guid? value)
        {
            if (value is Guid uuid)
            {
                writer.WriteString(name, FormatUuid(uuid));
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        static void WriteNullableNumber(Utf8JsonWriter writer, string name, long? value)
        {
            if (value is long number)
            {
                writer.WriteNumber(name, number);
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        static string FormatUuid(Guid value) => value.ToString("D");

        /// <summary>
        /// A time as the marker holds it: UTC, seven decimals, invariant culture.
        /// </summary>
        public static string FormatTime(DateTime value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);

        static void RequireKind(JsonElement element, JsonValueKind kind, string field)
        {
            if (element.ValueKind != kind)
            {
                throw new MarkerFormatException($"The marker's {field} must be {Describe(kind)}, not {Describe(element.ValueKind)}.");
            }
        }

        static string Describe(JsonValueKind kind) => kind switch
        {
            JsonValueKind.Object => "an object",
            JsonValueKind.Array => "an array",
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            JsonValueKind.Null => "null",
            _ => kind.ToString(),
        };

        static string ReadString(JsonElement element, string name, string? parent = null)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.String, Qualify(parent, name));
            return value.GetString()!;
        }

        static long ReadInt64(JsonElement element, string name, string? parent = null)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.Number, Qualify(parent, name));
            if (value.TryGetInt64(out var number) == false)
            {
                throw new MarkerFormatException($"The marker's {Qualify(parent, name)} isn't a whole number in range: {value.GetRawText()}.");
            }
            return number;
        }

        static long? ReadNullableInt64(JsonElement element, string name, string? parent = null)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : ReadInt64(element, name, parent);
        }

        static Guid ReadUuid(JsonElement element, string name)
        {
            var text = ReadString(element, name);
            if (Guid.TryParseExact(text, "D", out var uuid) == false || string.Equals(text, FormatUuid(uuid), StringComparison.Ordinal) == false)
            {
                throw new MarkerFormatException($"The marker's {name} isn't a lowercase uuid: {text}.");
            }
            return uuid;
        }

        static Guid? ReadNullableUuid(JsonElement element, string name)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : ReadUuid(element, name);
        }

        static DateTime ReadTime(JsonElement element, string name, string? parent = null)
        {
            var text = ReadString(element, name, parent);
            if (DateTime.TryParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) == false)
            {
                throw new MarkerFormatException($"The marker's {Qualify(parent, name)} isn't a time in the form {TimeFormat.Replace("'", string.Empty, StringComparison.Ordinal)}: {text}.");
            }
            return time;
        }

        static string Qualify(string? parent, string name) => parent == null ? name : $"{parent}.{name}";
    }
}
