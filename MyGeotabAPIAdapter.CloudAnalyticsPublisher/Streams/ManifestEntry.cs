using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// One manifest row as the publisher reads it: a batch that committed rows of a stream, or a location service's intent
    /// to update them. Its times are UTC.
    /// </summary>
    /// <param name="Id">The row's id, the stream's position.</param>
    /// <param name="TableName">The stream's table.</param>
    /// <param name="ServiceId">The stream's writing service.</param>
    /// <param name="EntryKind">A batch (1) or a location intent (2).</param>
    /// <param name="FeedVersion">The feed version the batch's tracking row records, where there's one.</param>
    /// <param name="RecordCount">The rows the batch wrote, staged or targets.</param>
    /// <param name="StampMin">The batch's lowest stamp, floored to a whole microsecond.</param>
    /// <param name="StampMax">Its highest stamp, ceilinged.</param>
    /// <param name="BracketMin">A reference refresh's bracket start, by the database's clock.</param>
    /// <param name="BracketMax">Its end.</param>
    /// <param name="KeyMin">The lowest partition-key value of the batch's rows, widened to the column's precision.</param>
    /// <param name="KeyMax">The highest, widened.</param>
    /// <param name="LocatorKind">How the locator finds the rows.</param>
    /// <param name="Locator">The locator's bytes, for kinds 2 to 4.</param>
    /// <param name="RecordCreationTimeUtc">When the row was inserted, by the database's clock.</param>
    public sealed record ManifestEntry(
        long Id,
        string TableName,
        string ServiceId,
        short EntryKind,
        long? FeedVersion,
        int RecordCount,
        DateTime StampMin,
        DateTime StampMax,
        DateTime? BracketMin,
        DateTime? BracketMax,
        DateTime? KeyMin,
        DateTime? KeyMax,
        GcapLocatorKind LocatorKind,
        byte[]? Locator,
        DateTime RecordCreationTimeUtc)
    {
        /// <summary>
        /// Whether it's a location service's intent rather than a committed batch.
        /// </summary>
        public bool IsLocationIntent => EntryKind == GcapManifestEntry.LocationIntentEntryKind;

        /// <summary>
        /// Its fingerprint, which the marker records for the last entry a stream consumed.
        /// </summary>
        public ManifestFingerprint Fingerprint => new(Id, StampMin, StampMax, RecordCount);

        /// <summary>
        /// Decodes its locator.
        /// </summary>
        /// <exception cref="FormatException">The bytes aren't a locator of its kind.</exception>
        public GcapLocator DecodeLocator() => GcapLocatorCodec.Decode(LocatorKind, Locator);
    }
}
