using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The stop-and-ask findings, each with its canonical values: uuids lowercase, times in the marker's format, numbers
    /// invariant, free text escaped. A finding's values hold the marker's side, <c>gcap</c>'s and what a name holds, never
    /// a value the adapter moves on its own, such as the manifest identity or a manifest row; those go in the sentence.
    /// </summary>
    public static class GenerationFindings
    {
        /// <summary>No marker, but <c>gcap</c> recorded a destination.</summary>
        public const string NoMarker = "no-marker";

        /// <summary>A marker of this database, which <c>gcap</c> doesn't remember publishing to.</summary>
        public const string RestoredBeforeFirstPublish = "restored-before-first-publish";

        /// <summary>The marker's destination id isn't <c>gcap</c>'s.</summary>
        public const string DestinationDiffers = "destination-differs";

        /// <summary>The marker's instance id isn't <c>gcap</c>'s.</summary>
        public const string InstanceDiffers = "instance-differs";

        /// <summary>The marker's source isn't today's.</summary>
        public const string SourceDiffers = "source-differs";

        /// <summary>The oldest version row isn't the recorded clear fingerprint.</summary>
        public const string ClearFingerprintDiffers = "clear-fingerprint-differs";

        /// <summary>The marker announces a cycle <c>gcap</c> has no pending record of.</summary>
        public const string AnnouncedUnknownCycle = "announced-unknown-cycle";

        /// <summary>The marker's log number is below <c>LastAppliedLogNumber</c>.</summary>
        public const string MarkerBehindAppliedLog = "marker-behind-applied-log";

        /// <summary>Another cycle took the pending cycle's log number.</summary>
        public const string LogNumberTaken = "log-number-taken";

        /// <summary>The marker changed after the pending cycle was recorded, without announcing it.</summary>
        public const string MarkerChangedUnderCycle = "marker-changed-under-cycle";

        /// <summary>The marker is more than one log behind the pending cycle.</summary>
        public const string MarkerBehindPendingCycle = "marker-behind-pending-cycle";

        /// <summary>A pending cycle's name holds a file other than the recorded one.</summary>
        public const string NameHoldsOtherContent = "name-holds-other-content";

        /// <summary>A stream's marker position is ahead of its cursor, and the database doesn't hold that entry.</summary>
        public const string StreamAheadMismatch = "stream-ahead-mismatch";

        /// <summary>The marker's highest position is one the manifest identity hasn't issued.</summary>
        public const string MaxPositionNotIssued = "max-position-not-issued";

        /// <summary>A run's highest tag names a manifest row that isn't the one it was fixed from.</summary>
        public const string RunTagMismatch = "run-tag-mismatch";

        internal static GenerationFinding NoMarkerFinding(Guid recordedDestinationId) => new(
            NoMarker,
            $"gcap-destination={Uuid(recordedDestinationId)}",
            $"There's no marker at the destination, but gcap recorded publishing to destination {Uuid(recordedDestinationId)}: this is a new or wiped destination, or the wrong one.");

        internal static GenerationFinding RestoredBeforeFirstPublishFinding(MarkerContent marker) => new(
            RestoredBeforeFirstPublish,
            $"marker-destination={Uuid(marker.DestinationId)}|marker-generation={Number(marker.Generation)}",
            $"The marker (destination {Uuid(marker.DestinationId)}, generation {Number(marker.Generation)}) was written for this database, but gcap records no publishing at all: gcap was restored from before the first publish.");

        internal static GenerationFinding DestinationDiffersFinding(Guid recorded, MarkerContent marker) => new(
            DestinationDiffers,
            $"gcap={Uuid(recorded)}|marker={Uuid(marker.DestinationId)}",
            $"The marker's destination id is {Uuid(marker.DestinationId)}, but gcap recorded publishing to destination {Uuid(recorded)}: this is another destination than the one this database published to.");

        internal static GenerationFinding InstanceDiffersFinding(Guid recorded, MarkerContent marker) => new(
            InstanceDiffers,
            $"gcap={Uuid(recorded)}|marker={Uuid(marker.InstanceId)}",
            $"The marker was written for gcap instance {Uuid(marker.InstanceId)}, and this database's is {Uuid(recorded)}: a new database, or two databases pointed at one destination.");

        internal static GenerationFinding SourceDiffersFinding(MarkerContent marker, string source) => new(
            SourceDiffers,
            $"marker={Text(marker.Source)}|today={Text(source)}",
            $"The marker's source is '{marker.Source}', and today's _publisher_source is '{source}': the adapter now reads another MyGeotab database.");

        internal static GenerationFinding ClearFingerprintDiffersFinding(DateTime recorded, DateTime? oldest) => new(
            ClearFingerprintDiffers,
            $"recorded={Time(recorded)}|oldest={(oldest is DateTime value ? Time(value) : "none")}",
            $"The oldest MyGeotabVersionInfo2 row is {(oldest is DateTime value2 ? $"from {Time(value2)}" : "gone")}, and gcap recorded {Time(recorded)}: the adapter database was cleared without the reset, by an old copy of the clear script.");

        internal static GenerationFinding AnnouncedUnknownCycleFinding(MarkerContent marker) => new(
            AnnouncedUnknownCycle,
            $"cycle={Uuid(marker.AnnouncedCycleId!.Value)}|log={Number(marker.AnnouncedLogNumber!.Value)}",
            $"The marker announces cycle {Uuid(marker.AnnouncedCycleId!.Value)} (log {Number(marker.AnnouncedLogNumber!.Value)}), which gcap has no record of: this database was restored from before that cycle, whose files may already be at the destination, or another database publishes here.");

        internal static GenerationFinding MarkerBehindAppliedLogFinding(MarkerContent marker, long applied) => new(
            MarkerBehindAppliedLog,
            $"marker-log={Number(marker.LogNumber)}|applied-log={Number(applied)}",
            $"The marker's log number is {Number(marker.LogNumber)}, below the {Number(applied)} this database applied: the destination went back in time (a folder or account restored), so its next names would repeat ones consumers have seen. Never restore a destination in place.");

        internal static GenerationFinding LogNumberTakenFinding(PendingCycleRow cycle, MarkerContent marker) => new(
            LogNumberTaken,
            $"log={Number(cycle.LogNumber)}|ours={Uuid(cycle.CycleId)}|marker={(marker.CycleId is Guid id ? Uuid(id) : "none")}",
            $"The pending cycle {Number(cycle.CycleNumber)} has log number {Number(cycle.LogNumber)}, which the marker gives to {(marker.CycleId is Guid id2 ? $"cycle {Uuid(id2)}" : "no cycle of its generation")}: another writer took that number.");

        internal static GenerationFinding MarkerChangedUnderCycleFinding(PendingCycleRow cycle, string storeVersion) => new(
            MarkerChangedUnderCycle,
            $"cycle={Uuid(cycle.CycleId)}|expected={Text(cycle.ExpectedMarkerVersion)}|found={Text(storeVersion)}",
            $"The marker changed after pending cycle {Number(cycle.CycleNumber)} was recorded (it expected version '{cycle.ExpectedMarkerVersion}' and found '{storeVersion}') without announcing it: another writer changed it.");

        internal static GenerationFinding MarkerBehindPendingCycleFinding(PendingCycleRow cycle, MarkerContent marker) => new(
            MarkerBehindPendingCycle,
            $"cycle-log={Number(cycle.LogNumber)}|marker-log={Number(marker.LogNumber)}",
            $"The pending cycle {Number(cycle.CycleNumber)} has log number {Number(cycle.LogNumber)}, and the marker's is only {Number(marker.LogNumber)}: the destination went back in time.");

        internal static GenerationFinding NameHoldsOtherContentFinding(PendingFileRow file, DestinationFileState found) => new(
            NameHoldsOtherContent,
            $"path={Text(file.FilePath)}|recorded={Number(file.ByteSize)}/{file.Sha256}/{file.Md5}|found={(found.SizeBytes is long size ? Number(size) : "none")}/{(found.Checksum is StoredChecksum checksum ? $"{checksum.Algorithm}:{checksum.Value}" : "none")}",
            $"{file.FilePath} at the destination holds {(found.SizeBytes is long size2 ? $"{Number(size2)} bytes" : "a file")} with {(found.Checksum is StoredChecksum checksum2 ? checksum2.ToString() : "no stored checksum")}, not the {Number(file.ByteSize)} bytes recorded for pending cycle {Number(file.CycleNumber)} (SHA-256 {file.Sha256}): a restore to within an unfinished cycle, or a second database publishing here.");

        internal static GenerationFinding StreamAheadMismatchFinding(string table, MarkerStream stream, long cursor, ManifestEntry? found) => new(
            StreamAheadMismatch,
            $"table={table}|cursor={Number(cursor)}|marker={Fingerprint(stream.LastConsumed)}",
            $"The marker has {table} consumed through entry {Number(stream.LastConsumed.Id)} and this database's cursor is {Number(cursor)}, but the manifest row with id {Number(stream.LastConsumed.Id)} is {(found == null ? "gone" : $"{found.TableName}/{found.ServiceId} {Fingerprint(found.Fingerprint)}")}, not {Fingerprint(stream.LastConsumed)}: the database was restored, and the lake has outrun it.");

        internal static GenerationFinding MaxPositionNotIssuedFinding(long maxPosition, long? issued) => new(
            MaxPositionNotIssued,
            $"max-position={Number(maxPosition)}",
            $"The marker's highest published position is {Number(maxPosition)}, and the manifest identity has issued {(issued is long value ? $"only {Number(value)}" : "nothing")}: the database is older than the lake.");

        internal static GenerationFinding RunTagMismatchFinding(string table, long tag, long cursor, ManifestFingerprint recorded, ManifestEntry found) => new(
            RunTagMismatch,
            $"table={table}|tag={Number(tag)}|cursor={Number(cursor)}|marker={Fingerprint(recorded)}",
            $"{table}'s runs published tag {Number(tag)}, fixed from manifest row {Fingerprint(recorded)}, and the row with that id is now {found.TableName}/{found.ServiceId} {Fingerprint(found.Fingerprint)}: a restore whose rewound sequence reused the id.");

        static string Uuid(Guid value) => value.ToString("D");

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

        static string Time(DateTime value) => MarkerContent.FormatTime(value);

        static string Text(string value) => Uri.EscapeDataString(value);

        static string Fingerprint(ManifestFingerprint fingerprint) => $"{Number(fingerprint.Id)}/{Time(fingerprint.StampMin)}/{Time(fingerprint.StampMax)}/{Number(fingerprint.RecordCount)}";
    }
}
