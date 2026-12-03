using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// A writer-gap repair's gap, as its run's <c>GapDetail</c> holds it, for the gap event its first read logs: the
    /// service that wrote unannounced, where, how the gap was found and ended, and the stamps its bounds came from.
    /// </summary>
    /// <param name="ServiceId">The service.</param>
    /// <param name="MachineName">The machine its tracking row or its writer gap named; empty when neither did.</param>
    /// <param name="Found">How the gap was found: <see cref="Observed"/> or <see cref="FromRow"/>.</param>
    /// <param name="AnnouncedUtc">The last stamp the service's copies announced, which the repair's stamps start from,
    /// less the margin; null when none was, and they start the lookback before <paramref name="UnannouncedUtc"/>.</param>
    /// <param name="UnannouncedUtc">The latest stamp known to be unannounced.</param>
    /// <param name="EndedBy">What ended the gap, so its repair can be read; null while it's open.</param>
    /// <param name="LookbackDays">How many days before the stamps the repair's keys reach.</param>
    public sealed record WriterGapDetail(string ServiceId, string MachineName, string Found, DateTime? AnnouncedUtc, DateTime UnannouncedUtc, string? EndedBy, int LookbackDays)
    {
        /// <summary>Found by the publisher: the service's write unannounced at two cycles running.</summary>
        public const string Observed = "observed";

        /// <summary>Found by a copy of the adapter that started with the switch on, and recorded a writer gap.</summary>
        public const string FromRow = "writer gap row";

        /// <summary>Ended by a writer gap's unannounced stamp.</summary>
        public const string EndedByRow = "writer gap row";

        /// <summary>Ended by the service's write announced again.</summary>
        public const string EndedByAnnouncement = "announced write";

        /// <summary>Ended by the service's tracking stamp unchanged for an hour.</summary>
        public const string EndedByQuiet = "no change for 60 minutes";

        const string Subject = "A writer-gap repair's gap";
        static readonly string[] Fields = ["source", "service", "machine", "found", "announced", "unannounced", "ended_by", "lookback_days"];

        /// <summary>
        /// The detail as stored JSON.
        /// </summary>
        public string ToJson() => StoredJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("source", RunReasons.WriterGap);
            writer.WriteString("service", ServiceId);
            writer.WriteString("machine", MachineName);
            writer.WriteString("found", Found);
            StoredJson.WriteTime(writer, "announced", AnnouncedUtc);
            StoredJson.WriteTime(writer, "unannounced", UnannouncedUtc);
            StoredJson.WriteString(writer, "ended_by", EndedBy);
            writer.WriteNumber("lookback_days", LookbackDays);
            writer.WriteEndObject();
        });

        /// <summary>
        /// Reads a detail <see cref="ToJson"/> wrote.
        /// </summary>
        /// <exception cref="InvalidDataException">It isn't one: the publisher alone writes it, so it's refused rather than
        /// guessed at.</exception>
        public static WriterGapDetail Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            var source = StoredJson.String(root, "source", Subject);
            if (string.Equals(source, RunReasons.WriterGap, StringComparison.Ordinal) == false)
            {
                throw new InvalidDataException($"{Subject} has the source '{source}', not '{RunReasons.WriterGap}'.");
            }
            return new WriterGapDetail(
                StoredJson.String(root, "service", Subject),
                StoredJson.String(root, "machine", Subject),
                StoredJson.String(root, "found", Subject),
                StoredJson.NullableTime(root, "announced", Subject),
                StoredJson.Time(root, "unannounced", Subject),
                StoredJson.NullableString(root, "ended_by", Subject),
                StoredJson.Int32(root, "lookback_days", Subject));
        }
    }
}
