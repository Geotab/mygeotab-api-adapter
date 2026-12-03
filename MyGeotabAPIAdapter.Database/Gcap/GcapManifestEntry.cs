#nullable enable
using System;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// One gcap.BatchManifest row, as <see cref="IGcapManifestWriter"/> writes it: everything but the id, the end of a
    /// refresh's bracket (which the insert reads from the database's clock) and RecordCreationTimeUtc. Each factory checks
    /// the stream's class and widens the bounds as the Cloud Analytics Publisher reads them: stamps to whole microseconds,
    /// keys to the stream's <see cref="GcapKeyPrecision"/>.
    /// </summary>
    public sealed class GcapManifestEntry
    {
        /// <summary>
        /// <see cref="EntryKind"/> of a batch.
        /// </summary>
        public const short BatchEntryKind = 1;

        /// <summary>
        /// <see cref="EntryKind"/> of a location service's intent.
        /// </summary>
        public const short LocationIntentEntryKind = 2;

        /// <summary>
        /// How far before the refresh's start <see cref="BracketMin"/> lies, and after the insert BracketMax lies.
        /// </summary>
        public static readonly TimeSpan BracketMargin = TimeSpan.FromSeconds(1);

        GcapManifestEntry(GcapStream stream, long? feedVersion, int recordCount, DateTime stampMin, DateTime stampMax, DateTime? keyMin, DateTime? keyMax, GcapLocator locator, DateTime? bracketMin)
        {
            if (recordCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(recordCount), recordCount, "A record count can't be negative.");
            }
            if (stampMin > stampMax)
            {
                throw new ArgumentException($"The stamp range of {stream.TableName} ends ({stampMax:O}) before it starts ({stampMin:O}).", nameof(stampMax));
            }
            if (keyMin > keyMax)
            {
                throw new ArgumentException($"The key range of {stream.TableName} ends ({keyMax:O}) before it starts ({keyMin:O}).", nameof(keyMax));
            }

            Stream = stream;
            FeedVersion = feedVersion;
            RecordCount = recordCount;
            StampMin = GcapTimeWidening.FloorToMicrosecond(stampMin);
            StampMax = GcapTimeWidening.CeilingToMicrosecond(stampMax);
            if (stream.KeyPrecision is GcapKeyPrecision precision && keyMin is DateTime min && keyMax is DateTime max)
            {
                KeyMin = GcapTimeWidening.Floor(min, precision);
                KeyMax = GcapTimeWidening.Ceiling(max, precision);
            }
            Locator = locator;
            LocatorBytes = GcapLocatorCodec.Encode(locator);
            BracketMin = bracketMin;
        }

        /// <summary>
        /// The stream the batch belongs to.
        /// </summary>
        public GcapStream Stream { get; }

        /// <summary>
        /// <see cref="LocationIntentEntryKind"/> for a location stream, otherwise <see cref="BatchEntryKind"/>.
        /// </summary>
        public short EntryKind => Stream.TableClass == GcapTableClass.Location ? LocationIntentEntryKind : BatchEntryKind;

        /// <summary>
        /// The feed version the batch's tracking row records, where there is one.
        /// </summary>
        public long? FeedVersion { get; }

        /// <summary>
        /// The rows the batch persisted, staged or targeted.
        /// </summary>
        public int RecordCount { get; }

        /// <summary>
        /// The batch's lowest stamp, floored to a whole microsecond.
        /// </summary>
        public DateTime StampMin { get; }

        /// <summary>
        /// The batch's highest stamp, ceilinged to a whole microsecond.
        /// </summary>
        public DateTime StampMax { get; }

        /// <summary>
        /// The batch's lowest partition key, floored to the stream's precision; null for a reference stream.
        /// </summary>
        public DateTime? KeyMin { get; }

        /// <summary>
        /// The batch's highest partition key, ceilinged to the stream's precision; null for a reference stream.
        /// </summary>
        public DateTime? KeyMax { get; }

        /// <summary>
        /// The batch's locator.
        /// </summary>
        public GcapLocator Locator { get; }

        /// <summary>
        /// <see cref="Locator"/>'s bytes (<see cref="GcapLocatorCodec"/>); null for the kinds that need none.
        /// </summary>
        public byte[]? LocatorBytes { get; }

        /// <summary>
        /// For a reference table's refresh, the database's clock before the merge less <see cref="BracketMargin"/>,
        /// floored to a whole microsecond; otherwise null.
        /// </summary>
        public DateTime? BracketMin { get; }

        /// <summary>
        /// Returns the entry of an insert-only feed's batch.
        /// </summary>
        /// <param name="stream">An <see cref="GcapTableClass.InsertOnlyFeed"/> stream.</param>
        /// <param name="feedVersion">The feed version the batch's tracking row records.</param>
        /// <param name="recordCount">The rows the batch persisted.</param>
        /// <param name="stampMin">The lowest RecordCreationTimeUtc among the batch's rows.</param>
        /// <param name="stampMax">The highest RecordCreationTimeUtc among the batch's rows.</param>
        /// <param name="choice">What <see cref="GcapLocatorChooser"/> chose for the batch.</param>
        public static GcapManifestEntry ForInsertOnlyFeed(GcapStream stream, long? feedVersion, int recordCount, DateTime stampMin, DateTime stampMax, GcapLocatorChoice choice)
        {
            RequireClass(stream, GcapTableClass.InsertOnlyFeed);
            ArgumentNullException.ThrowIfNull(choice);
            if (!IsAllowed(stream.LocatorPolicy, choice.Locator.Kind))
            {
                throw new ArgumentException($"The stream of {stream.TableName} has the {stream.LocatorPolicy} locator policy, which doesn't allow the {choice.Locator.Kind} locator kind.", nameof(choice));
            }
            return new GcapManifestEntry(stream, feedVersion, recordCount, stampMin, stampMax, choice.KeyMin, choice.KeyMax, choice.Locator, null);
        }

        /// <summary>
        /// Returns the intent a location service records before it updates a batch of rows.
        /// </summary>
        /// <param name="stream">A <see cref="GcapTableClass.Location"/> stream.</param>
        /// <param name="recordCount">The rows the update targets.</param>
        /// <param name="updateDateTime">The RecordLastChangedUtc the update writes to every row, already truncated to a
        /// whole microsecond: the publisher finds the rows by this exact value.</param>
        /// <param name="keyMin">The targeted rows' earliest DateTime.</param>
        /// <param name="keyMax">The targeted rows' latest DateTime.</param>
        /// <exception cref="ArgumentException"><paramref name="updateDateTime"/> isn't a whole microsecond.</exception>
        public static GcapManifestEntry ForLocationIntent(GcapStream stream, int recordCount, DateTime updateDateTime, DateTime keyMin, DateTime keyMax)
        {
            RequireClass(stream, GcapTableClass.Location);
            if (updateDateTime.Ticks % TimeSpan.TicksPerMicrosecond != 0)
            {
                throw new ArgumentException($"The update time {updateDateTime:O} isn't a whole microsecond. Truncate it where the update gets it, so that the rows and the intent hold the identical value.", nameof(updateDateTime));
            }
            return new GcapManifestEntry(stream, null, recordCount, updateDateTime, updateDateTime, keyMin, keyMax, GcapLocator.None, null);
        }

        /// <summary>
        /// Returns the entry of a partitioned upsert's merge.
        /// </summary>
        /// <param name="stream">A <see cref="GcapTableClass.PartitionedUpsert"/> stream.</param>
        /// <param name="feedVersion">The feed version the batch's tracking row records.</param>
        /// <param name="recordCount">The rows staged for the merge.</param>
        /// <param name="stampMin">The lowest stamp among the staged rows (and, for a DVIR child, its re-attached rows).</param>
        /// <param name="stampMax">The highest stamp among them.</param>
        /// <param name="keyMin">The lowest partition key among them.</param>
        /// <param name="keyMax">The highest partition key among them.</param>
        public static GcapManifestEntry ForPartitionedUpsert(GcapStream stream, long? feedVersion, int recordCount, DateTime stampMin, DateTime stampMax, DateTime keyMin, DateTime keyMax)
        {
            RequireClass(stream, GcapTableClass.PartitionedUpsert);
            return new GcapManifestEntry(stream, feedVersion, recordCount, stampMin, stampMax, keyMin, keyMax, GcapLocator.None, null);
        }

        /// <summary>
        /// Returns the entry of a reference table's merge.
        /// </summary>
        /// <param name="stream">A <see cref="GcapTableClass.Reference"/> stream.</param>
        /// <param name="recordCount">The rows staged for the merge.</param>
        /// <param name="stampMin">The lowest RecordLastChangedUtc among the staged rows.</param>
        /// <param name="stampMax">The highest RecordLastChangedUtc among the staged rows.</param>
        /// <param name="refreshStartedDbUtc">On a refresh (the merge marks missing rows deleted, stamping them with the
        /// database's clock), the database's clock read just before the merge
        /// (<see cref="IGcapManifestWriter.ReadDatabaseUtcNowAsync"/>); otherwise null.</param>
        public static GcapManifestEntry ForReference(GcapStream stream, int recordCount, DateTime stampMin, DateTime stampMax, DateTime? refreshStartedDbUtc)
        {
            RequireClass(stream, GcapTableClass.Reference);
            DateTime? bracketMin = null;
            if (refreshStartedDbUtc is DateTime refreshStarted)
            {
                bracketMin = GcapTimeWidening.FloorToMicrosecond(refreshStarted.Ticks < BracketMargin.Ticks
                    ? DateTime.SpecifyKind(DateTime.MinValue, refreshStarted.Kind)
                    : refreshStarted - BracketMargin);
            }
            return new GcapManifestEntry(stream, null, recordCount, stampMin, stampMax, null, null, GcapLocator.None, bracketMin);
        }

        /// <summary>
        /// Whether a stream with <paramref name="policy"/> writes locators of <paramref name="kind"/>: the publisher
        /// refuses to read any other.
        /// </summary>
        public static bool IsAllowed(GcapLocatorPolicy policy, GcapLocatorKind kind)
        {
            return policy switch
            {
                GcapLocatorPolicy.DeviceFeed => kind is GcapLocatorKind.Window or GcapLocatorKind.WindowAndDeviceRanges or GcapLocatorKind.MergedWindows,
                GcapLocatorPolicy.WindowsOnly => kind is GcapLocatorKind.Window or GcapLocatorKind.MergedWindows,
                GcapLocatorPolicy.KeyList => kind is GcapLocatorKind.KeyList or GcapLocatorKind.Window or GcapLocatorKind.MergedWindows,
                _ => kind == GcapLocatorKind.None
            };
        }

        static void RequireClass(GcapStream stream, GcapTableClass tableClass)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (stream.TableClass != tableClass)
            {
                throw new ArgumentException($"{stream.TableName} is a {stream.TableClass} stream, not a {tableClass} stream.", nameof(stream));
            }
        }
    }
}
