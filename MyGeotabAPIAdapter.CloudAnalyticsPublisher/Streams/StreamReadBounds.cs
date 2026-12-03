using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.Database;
using System.Globalization;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// A place in a group's read order: a statement of the group's plan, by its index, and a row's order key in it.
    /// </summary>
    public sealed record ReadPosition(int Statement, OrderKey Key);

    /// <summary>
    /// A part's slice of its group's read: after the previous part's last row, or from the start for the first part,
    /// through its own last row.
    /// </summary>
    /// <param name="Number">The part's number, from 1.</param>
    /// <param name="After">The previous part's last row; null for the first part.</param>
    /// <param name="Through">The part's own last row.</param>
    public sealed record PartBounds(int Number, ReadPosition? After, ReadPosition Through);

    /// <summary>
    /// What a stream file's rows are read from, kept in its pending file row so a rebuild needs nothing else: the manifest
    /// rows it read may be purged by then. The read planner is a pure function of a group's entries, so a rebuild plans
    /// the same statements, and a part's bounds in their order hold however a statement is resumed or split.
    /// </summary>
    /// <param name="TableName">The stream's table.</param>
    /// <param name="ServiceId">The stream's writing service.</param>
    /// <param name="Groups">The file's groups, in id order: one for a part.</param>
    /// <param name="Part">The part's slice; null for a file of whole groups.</param>
    public sealed record StreamReadBounds(string TableName, string ServiceId, IReadOnlyList<EntryGroup> Groups, PartBounds? Part)
    {
        /// <summary>
        /// The layout this release writes and reads.
        /// </summary>
        public const int LayoutVersion = 1;

        const string Subject = "A stream file's read bounds";
        static readonly string[] Fields = ["version", "plan", "table", "service", "groups", "part"];
        static readonly string[] GroupFields = ["position", "entries"];
        static readonly string[] EntryFields = ["id", "entry_kind", "feed_version", "record_count", "stamp_min", "stamp_max", "bracket_min", "bracket_max", "key_min", "key_max", "locator_kind", "locator", "recorded_utc"];
        static readonly string[] PartFields = ["number", "after", "through"];
        static readonly string[] PositionFields = ["statement", "key"];

        /// <summary>
        /// The bounds as compact JSON. Times keep all seven digits, so an order key bounds its own row exactly.
        /// </summary>
        public string ToJson()
        {
            Validate();
            return StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", LayoutVersion);
                writer.WriteNumber("plan", ReadPlanner.Version);
                writer.WriteString("table", TableName);
                writer.WriteString("service", ServiceId);
                writer.WriteStartArray("groups");
                foreach (var group in Groups)
                {
                    WriteGroup(writer, group);
                }
                writer.WriteEndArray();
                if (Part is PartBounds part)
                {
                    writer.WriteStartObject("part");
                    writer.WriteNumber("number", part.Number);
                    WritePosition(writer, "after", part.After);
                    WritePosition(writer, "through", part.Through);
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNull("part");
                }
                writer.WriteEndObject();
            });
        }

        /// <summary>
        /// The size of a group in a file's bounds, in UTF-8 bytes: a file's groups are chosen so their bounds stay within
        /// a cap.
        /// </summary>
        public static long MeasureGroup(EntryGroup group) => StoredJson.Write(writer => WriteGroup(writer, group)).Length + 1;

        /// <summary>
        /// Reads bounds this release wrote, refusing anything else and naming what's wrong.
        /// </summary>
        /// <exception cref="InvalidDataException">The JSON isn't bounds of this layout.</exception>
        public static StreamReadBounds Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            var version = StoredJson.Int32(root, "version", Subject);
            if (version != LayoutVersion)
            {
                throw new InvalidDataException($"{Subject} have layout version {version.ToString(CultureInfo.InvariantCulture)}, which this release doesn't read.");
            }
            var plan = StoredJson.Int32(root, "plan", Subject);
            if (plan != ReadPlanner.Version)
            {
                throw new InvalidDataException($"{Subject} name statements of plan version {plan.ToString(CultureInfo.InvariantCulture)}, which this release doesn't plan.");
            }
            var table = StoredJson.String(root, "table", Subject);
            var service = StoredJson.String(root, "service", Subject);
            var groups = StoredJson.Array(root, "groups", Subject).Select(element => ReadGroup(element, table, service)).ToList();
            var partElement = root.GetProperty("part");
            PartBounds? part = null;
            if (partElement.ValueKind != JsonValueKind.Null)
            {
                var subject = $"{Subject}' part";
                StoredJson.RequireFields(partElement, PartFields, subject);
                part = new PartBounds(
                    StoredJson.Int32(partElement, "number", subject),
                    partElement.GetProperty("after").ValueKind == JsonValueKind.Null ? null : ReadPosition(partElement.GetProperty("after"), $"{subject}'s after"),
                    ReadPosition(partElement.GetProperty("through"), $"{subject}'s through"));
            }
            var bounds = new StreamReadBounds(table, service, groups, part);
            try
            {
                bounds.Validate();
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"{Subject} don't hold: {exception.Message}", exception);
            }
            return bounds;
        }

        /// <summary>
        /// Throws an <see cref="ArgumentException"/> unless the groups run in id order, each of the stream's entries,
        /// each group's position its last entry's id, and a part has one group, a number and a slice in order.
        /// </summary>
        public void Validate()
        {
            if (Groups.Count == 0)
            {
                throw new ArgumentException("A stream file's bounds hold at least one group.");
            }
            long lastId = 0;
            foreach (var group in Groups)
            {
                if (group.Entries.Count == 0)
                {
                    throw new ArgumentException("A group holds at least one entry.");
                }
                foreach (var entry in group.Entries)
                {
                    if (entry.Id <= lastId)
                    {
                        throw new ArgumentException($"Entry {entry.Id.ToString(CultureInfo.InvariantCulture)} doesn't follow entry {lastId.ToString(CultureInfo.InvariantCulture)}.");
                    }
                    if (string.Equals(entry.TableName, TableName, StringComparison.Ordinal) == false || string.Equals(entry.ServiceId, ServiceId, StringComparison.Ordinal) == false)
                    {
                        throw new ArgumentException($"Entry {entry.Id.ToString(CultureInfo.InvariantCulture)} is {entry.TableName}'s by {entry.ServiceId}, not {TableName}'s by {ServiceId}.");
                    }
                    lastId = entry.Id;
                }
            }
            if (Part is PartBounds part)
            {
                if (Groups.Count != 1 || part.Number < 1)
                {
                    throw new ArgumentException("A part is numbered from 1 and slices one group.");
                }
                if (part.Through.Statement < 0 || part.After is { Statement: < 0 } || part.After?.Statement > part.Through.Statement)
                {
                    throw new ArgumentException("A part's slice runs forward through its group's statements.");
                }
                if ((part.Number == 1) != (part.After == null))
                {
                    throw new ArgumentException("The first part, and only the first, reads from its group's start.");
                }
            }
        }

        static void WriteGroup(Utf8JsonWriter writer, EntryGroup group)
        {
            writer.WriteStartObject();
            writer.WriteNumber("position", group.Position);
            writer.WriteStartArray("entries");
            foreach (var entry in group.Entries)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", entry.Id);
                writer.WriteNumber("entry_kind", entry.EntryKind);
                StoredJson.WriteNumber(writer, "feed_version", entry.FeedVersion);
                writer.WriteNumber("record_count", entry.RecordCount);
                StoredJson.WriteTime(writer, "stamp_min", entry.StampMin);
                StoredJson.WriteTime(writer, "stamp_max", entry.StampMax);
                StoredJson.WriteTime(writer, "bracket_min", entry.BracketMin);
                StoredJson.WriteTime(writer, "bracket_max", entry.BracketMax);
                StoredJson.WriteTime(writer, "key_min", entry.KeyMin);
                StoredJson.WriteTime(writer, "key_max", entry.KeyMax);
                writer.WriteNumber("locator_kind", (short)entry.LocatorKind);
                StoredJson.WriteString(writer, "locator", entry.Locator == null ? null : Convert.ToBase64String(entry.Locator));
                StoredJson.WriteTime(writer, "recorded_utc", entry.RecordCreationTimeUtc);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        static EntryGroup ReadGroup(JsonElement element, string table, string service)
        {
            var subject = $"{Subject}' group";
            StoredJson.RequireFields(element, GroupFields, subject);
            var position = StoredJson.Int64(element, "position", subject);
            var entries = StoredJson.Array(element, "entries", subject).Select(entry => ReadEntry(entry, table, service)).ToList();
            var group = new EntryGroup(entries);
            if (entries.Count == 0 || group.Position != position)
            {
                throw new InvalidDataException($"{subject} at position {position.ToString(CultureInfo.InvariantCulture)} doesn't end with that entry.");
            }
            return group;
        }

        static ManifestEntry ReadEntry(JsonElement element, string table, string service)
        {
            var subject = $"{Subject}' entry";
            StoredJson.RequireFields(element, EntryFields, subject);
            var kind = StoredJson.Int32(element, "locator_kind", subject);
            if (Enum.IsDefined(typeof(GcapLocatorKind), (short)kind) == false || kind != (short)kind)
            {
                throw new InvalidDataException($"{subject}'s locator_kind {kind.ToString(CultureInfo.InvariantCulture)} isn't a locator kind.");
            }
            var entryKind = StoredJson.Int32(element, "entry_kind", subject);
            var locator = StoredJson.NullableString(element, "locator", subject);
            byte[]? bytes = null;
            if (locator != null)
            {
                try
                {
                    bytes = Convert.FromBase64String(locator);
                }
                catch (FormatException exception)
                {
                    throw new InvalidDataException($"{subject}'s locator isn't base64.", exception);
                }
            }
            return new ManifestEntry(
                StoredJson.Int64(element, "id", subject),
                table,
                service,
                checked((short)entryKind),
                StoredJson.NullableInt64(element, "feed_version", subject),
                StoredJson.Int32(element, "record_count", subject),
                StoredJson.Time(element, "stamp_min", subject),
                StoredJson.Time(element, "stamp_max", subject),
                StoredJson.NullableTime(element, "bracket_min", subject),
                StoredJson.NullableTime(element, "bracket_max", subject),
                StoredJson.NullableTime(element, "key_min", subject),
                StoredJson.NullableTime(element, "key_max", subject),
                (GcapLocatorKind)kind,
                bytes,
                StoredJson.Time(element, "recorded_utc", subject));
        }

        static void WritePosition(Utf8JsonWriter writer, string name, ReadPosition? position)
        {
            if (position == null)
            {
                writer.WriteNull(name);
                return;
            }
            writer.WriteStartObject(name);
            writer.WriteNumber("statement", position.Statement);
            StoredJson.WriteOrderKey(writer, "key", position.Key);
            writer.WriteEndObject();
        }

        static ReadPosition ReadPosition(JsonElement element, string subject)
        {
            StoredJson.RequireFields(element, PositionFields, subject);
            return new ReadPosition(StoredJson.Int32(element, "statement", subject), StoredJson.ReadOrderKey(element, "key", subject));
        }
    }
}
