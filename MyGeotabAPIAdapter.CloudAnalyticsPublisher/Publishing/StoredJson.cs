using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Strict reading and writing of the JSON the publisher keeps in its own <c>gcap</c> rows: a pending cycle's effects
    /// and events, and each pending file's read bounds. The publisher alone writes them, so anything unexpected is a fault
    /// or a hand edit, and it's refused, naming the field, rather than guessed at.
    /// </summary>
    internal static class StoredJson
    {
        /// <summary>
        /// Writes an object with the writer the caller fills, compact, in UTF-8.
        /// </summary>
        public static string Write(Action<Utf8JsonWriter> write)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                write(writer);
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        /// <summary>
        /// Parses stored JSON whose root must be an object; duplicate fields are refused.
        /// </summary>
        public static JsonDocument Parse(string json, string subject)
        {
            try
            {
                var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    document.Dispose();
                    throw new InvalidDataException($"{subject} isn't a JSON object.");
                }
                return document;
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException($"{subject} isn't valid JSON: {exception.Message}", exception);
            }
        }

        /// <summary>
        /// Requires an object to have exactly these fields.
        /// </summary>
        public static void RequireFields(JsonElement element, IReadOnlyList<string> fields, string subject)
        {
            RequireKind(element, JsonValueKind.Object, subject);
            foreach (var field in fields)
            {
                if (element.TryGetProperty(field, out _) == false)
                {
                    throw new InvalidDataException($"{subject} has no {field}.");
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                if (fields.Contains(property.Name, StringComparer.Ordinal) == false)
                {
                    throw new InvalidDataException($"{subject} has a field this release doesn't know: {property.Name}.");
                }
            }
        }

        public static void RequireKind(JsonElement element, JsonValueKind kind, string subject)
        {
            if (element.ValueKind != kind)
            {
                throw new InvalidDataException($"{subject} must be {kind.ToString().ToLowerInvariant()}, not {element.ValueKind.ToString().ToLowerInvariant()}.");
            }
        }

        public static IEnumerable<JsonElement> Array(JsonElement element, string name, string subject)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.Array, $"{subject}'s {name}");
            return value.EnumerateArray();
        }

        public static string String(JsonElement element, string name, string subject)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.String, $"{subject}'s {name}");
            return value.GetString()!;
        }

        public static string? NullableString(JsonElement element, string name, string subject)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : String(element, name, subject);
        }

        public static long Int64(JsonElement element, string name, string subject)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.Number, $"{subject}'s {name}");
            return value.TryGetInt64(out var number) ? number : throw new InvalidDataException($"{subject}'s {name} isn't a whole number in range: {value.GetRawText()}.");
        }

        public static long? NullableInt64(JsonElement element, string name, string subject)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Int64(element, name, subject);
        }

        public static int Int32(JsonElement element, string name, string subject)
        {
            var value = element.GetProperty(name);
            RequireKind(value, JsonValueKind.Number, $"{subject}'s {name}");
            return value.TryGetInt32(out var number) ? number : throw new InvalidDataException($"{subject}'s {name} isn't a whole number in range: {value.GetRawText()}.");
        }

        public static int? NullableInt32(JsonElement element, string name, string subject)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Int32(element, name, subject);
        }

        public static DateTime Time(JsonElement element, string name, string subject)
        {
            var text = String(element, name, subject);
            return DateTime.TryParseExact(text, MarkerContent.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
                ? time
                : throw new InvalidDataException($"{subject}'s {name} isn't a time in the stored form: {text}.");
        }

        public static DateTime? NullableTime(JsonElement element, string name, string subject)
        {
            return element.GetProperty(name).ValueKind == JsonValueKind.Null ? null : Time(element, name, subject);
        }

        public static ManifestFingerprint Fingerprint(JsonElement element, string subject)
        {
            RequireFields(element, FingerprintFields, subject);
            return new ManifestFingerprint(Int64(element, "id", subject), Time(element, "stamp_min", subject), Time(element, "stamp_max", subject), Int32(element, "record_count", subject));
        }

        public static readonly string[] FingerprintFields = ["id", "stamp_min", "stamp_max", "record_count"];

        public static void WriteFingerprint(Utf8JsonWriter writer, string name, ManifestFingerprint fingerprint)
        {
            writer.WriteStartObject(name);
            writer.WriteNumber("id", fingerprint.Id);
            WriteTime(writer, "stamp_min", fingerprint.StampMin);
            WriteTime(writer, "stamp_max", fingerprint.StampMax);
            writer.WriteNumber("record_count", fingerprint.RecordCount);
            writer.WriteEndObject();
        }

        public static void WriteTime(Utf8JsonWriter writer, string name, DateTime? value)
        {
            if (value is DateTime time)
            {
                writer.WriteString(name, MarkerContent.FormatTime(time));
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        public static void WriteNumber(Utf8JsonWriter writer, string name, long? value)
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

        /// <summary>
        /// Writes an order key as an array of one-field objects, each a <c>time</c> with all seven digits, a <c>long</c> or a
        /// <c>uuid</c>, so it reads back as the key that bounds its own row exactly.
        /// </summary>
        public static void WriteOrderKey(Utf8JsonWriter writer, string name, OrderKey key)
        {
            writer.WriteStartArray(name);
            foreach (var value in key.Values)
            {
                writer.WriteStartObject();
                switch (value)
                {
                    case DateTime time:
                        WriteTime(writer, "time", time);
                        break;
                    case long number:
                        writer.WriteNumber("long", number);
                        break;
                    case Guid id:
                        writer.WriteString("uuid", id.ToString("D"));
                        break;
                    default:
                        throw new ArgumentException($"An order key value of type {value?.GetType().Name ?? "null"} isn't a time, a long or a uuid.");
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        /// <summary>
        /// Reads an order key <see cref="WriteOrderKey"/> wrote.
        /// </summary>
        public static OrderKey ReadOrderKey(JsonElement element, string name, string subject)
        {
            var values = new List<object>();
            foreach (var value in Array(element, name, subject))
            {
                RequireKind(value, JsonValueKind.Object, $"{subject}'s key value");
                var property = value.EnumerateObject().ToList();
                if (property.Count != 1)
                {
                    throw new InvalidDataException($"{subject}'s key value has {property.Count.ToString(CultureInfo.InvariantCulture)} fields, not one.");
                }
                values.Add(property[0].Name switch
                {
                    "time" => Time(value, "time", subject),
                    "long" => Int64(value, "long", subject),
                    "uuid" => Guid.TryParseExact(String(value, "uuid", subject), "D", out var id) ? id : throw new InvalidDataException($"{subject}'s uuid isn't one."),
                    _ => throw new InvalidDataException($"{subject}'s key value is a {property[0].Name}, which this release doesn't know."),
                });
            }
            if (values.Count == 0)
            {
                throw new InvalidDataException($"{subject}'s key is empty.");
            }
            return new OrderKey(values);
        }

        public static void WriteString(Utf8JsonWriter writer, string name, string? value)
        {
            if (value == null)
            {
                writer.WriteNull(name);
            }
            else
            {
                writer.WriteString(name, value);
            }
        }
    }
}
