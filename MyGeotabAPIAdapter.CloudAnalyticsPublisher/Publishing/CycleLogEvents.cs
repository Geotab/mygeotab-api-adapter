using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// A pending cycle's <c>LogEvents</c>: the time its step 1 recorded it, and its publication log's events other than
    /// files, in order. The <c>file</c> events come from the cycle's pending file rows, so a rebuilt file's event describes
    /// the file that was published. Every event's time comes from what's stored, so the log generated again after a lost
    /// copy has the same events.
    /// </summary>
    /// <param name="RecordedUtc">When step 1 recorded the cycle, the <c>file</c> events' time and the date folder's.</param>
    /// <param name="Events">The other events, in order.</param>
    public sealed record CycleLogEvents(DateTime RecordedUtc, IReadOnlyList<PublicationLogEvent> Events)
    {
        const string Subject = "A pending cycle's log events";
        static readonly string[] Fields = ["recorded_utc", "events"];
        static readonly string[] EventFields = ["event", "recorded_utc", "table", "kind", "schema_version", "path", "position_first", "position_last", "row_count", "key_from", "key_to", "reason", "detail"];

        /// <summary>
        /// The events as compact JSON.
        /// </summary>
        public string ToJson()
        {
            if (Events.Any(logEvent => logEvent.Event == PublicationLogEventType.File))
            {
                throw new ArgumentException("A cycle's file events come from its pending file rows.");
            }
            return StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                StoredJson.WriteTime(writer, "recorded_utc", RecordedUtc);
                writer.WriteStartArray("events");
                foreach (var logEvent in Events)
                {
                    writer.WriteStartObject();
                    writer.WriteString("event", logEvent.Event.ToOutputName());
                    StoredJson.WriteTime(writer, "recorded_utc", logEvent.RecordedUtc);
                    StoredJson.WriteString(writer, "table", logEvent.TableName);
                    StoredJson.WriteString(writer, "kind", logEvent.Kind?.ToOutputName());
                    StoredJson.WriteNumber(writer, "schema_version", logEvent.SchemaVersion);
                    StoredJson.WriteString(writer, "path", logEvent.FilePath);
                    StoredJson.WriteNumber(writer, "position_first", logEvent.PositionFirst);
                    StoredJson.WriteNumber(writer, "position_last", logEvent.PositionLast);
                    StoredJson.WriteNumber(writer, "row_count", logEvent.RowCount);
                    StoredJson.WriteTime(writer, "key_from", logEvent.KeyFrom);
                    StoredJson.WriteTime(writer, "key_to", logEvent.KeyTo);
                    StoredJson.WriteString(writer, "reason", logEvent.Reason);
                    StoredJson.WriteString(writer, "detail", logEvent.Detail);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            });
        }

        /// <summary>
        /// Reads events this release wrote, refusing anything else and naming what's wrong.
        /// </summary>
        /// <exception cref="InvalidDataException">The JSON isn't log events of this layout.</exception>
        public static CycleLogEvents Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            var events = new List<PublicationLogEvent>();
            foreach (var element in StoredJson.Array(root, "events", Subject))
            {
                var subject = $"{Subject}' event";
                StoredJson.RequireFields(element, EventFields, subject);
                var name = StoredJson.String(element, "event", subject);
                var eventType = Enum.GetValues<PublicationLogEventType>().Where(candidate => candidate != PublicationLogEventType.File).FirstOrDefault(candidate => candidate.ToOutputName() == name, (PublicationLogEventType)(-1));
                if ((int)eventType == -1)
                {
                    throw new InvalidDataException($"{subject} is a {name}, which a cycle doesn't store.");
                }
                var kindName = StoredJson.NullableString(element, "kind", subject);
                OutputKind? kind = null;
                if (kindName != null)
                {
                    kind = Enum.GetValues<OutputKind>().FirstOrDefault(candidate => candidate.ToOutputName() == kindName, (OutputKind)(-1));
                    if ((int)kind == -1)
                    {
                        throw new InvalidDataException($"{subject}'s kind {kindName} isn't one.");
                    }
                }
                events.Add(new PublicationLogEvent(
                    eventType,
                    StoredJson.Time(element, "recorded_utc", subject),
                    StoredJson.NullableString(element, "table", subject),
                    kind,
                    StoredJson.NullableInt32(element, "schema_version", subject),
                    StoredJson.NullableString(element, "path", subject),
                    StoredJson.NullableInt64(element, "position_first", subject),
                    StoredJson.NullableInt64(element, "position_last", subject),
                    StoredJson.NullableInt64(element, "row_count", subject),
                    StoredJson.NullableTime(element, "key_from", subject),
                    StoredJson.NullableTime(element, "key_to", subject),
                    StoredJson.NullableString(element, "reason", subject),
                    StoredJson.NullableString(element, "detail", subject)));
            }
            return new CycleLogEvents(StoredJson.Time(root, "recorded_utc", Subject), events);
        }

        /// <summary>
        /// The log's events: a <c>file</c> event per data file, at the time step 1 recorded the cycle, then the others.
        /// </summary>
        public IReadOnlyList<PublicationLogEvent> WithFileEvents(IEnumerable<PublicationLogEvent> fileEvents) => [.. fileEvents, .. Events];

        /// <summary>
        /// A data file's <c>file</c> event.
        /// </summary>
        public static PublicationLogEvent FileEvent(DateTime recordedUtc, string tableName, OutputKind kind, int schemaVersion, string filePath, long? positionFirst, long? positionLast, long rowCount, DateTime? keyFrom, DateTime? keyTo) =>
            new(PublicationLogEventType.File, recordedUtc, tableName, kind, schemaVersion, filePath, positionFirst, positionLast, rowCount, keyFrom, keyTo);
    }
}
