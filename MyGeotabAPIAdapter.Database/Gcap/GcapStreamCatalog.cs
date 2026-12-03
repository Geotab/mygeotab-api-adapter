#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// The class of a streamed adapter table, which decides how the adapter records each batch in gcap.BatchManifest and
    /// how the Cloud Analytics Publisher reads the batch's rows back.
    /// </summary>
    public enum GcapTableClass
    {
        /// <summary>
        /// A partitioned table that a feed only ever inserts into, through the bulk connection.
        /// </summary>
        InsertOnlyFeed,

        /// <summary>
        /// A partitioned table whose rows a location service updates in place, on a standalone connection.
        /// </summary>
        Location,

        /// <summary>
        /// A partitioned table whose rows are inserted or updated through a staging table and a merge.
        /// </summary>
        PartitionedUpsert,

        /// <summary>
        /// An unpartitioned reference table, refreshed through a staging table and a merge.
        /// </summary>
        Reference
    }

    /// <summary>
    /// Which locator kinds (<see cref="GcapLocatorKind"/>) a stream's manifest rows can carry.
    /// </summary>
    public enum GcapLocatorPolicy
    {
        /// <summary>
        /// Always <see cref="GcapLocatorKind.None"/>.
        /// </summary>
        None,

        /// <summary>
        /// <see cref="GcapLocatorKind.Window"/>, <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> or
        /// <see cref="GcapLocatorKind.MergedWindows"/>: tables with a (DeviceId, DateTime) index.
        /// </summary>
        DeviceFeed,

        /// <summary>
        /// <see cref="GcapLocatorKind.Window"/> or <see cref="GcapLocatorKind.MergedWindows"/>: a table whose only
        /// index leads with its partition key, so a device range can't seek.
        /// </summary>
        WindowsOnly,

        /// <summary>
        /// <see cref="GcapLocatorKind.KeyList"/>, <see cref="GcapLocatorKind.Window"/> or
        /// <see cref="GcapLocatorKind.MergedWindows"/>: a table whose only index leads with its id.
        /// </summary>
        KeyList
    }

    /// <summary>
    /// The precision to which a manifest row's partition-key bounds are widened: at least as coarse as the precision the
    /// key column stores on either engine, so the stored values always lie within the bounds. Each value is the precision
    /// in ticks.
    /// </summary>
    public enum GcapKeyPrecision : long
    {
        /// <summary>
        /// One microsecond: PostgreSQL's <c>timestamp</c> (precision 6) and anything finer.
        /// </summary>
        OneMicrosecond = 10,

        /// <summary>
        /// One hundred microseconds: PostgreSQL's <c>timestamp(4)</c>.
        /// </summary>
        HundredMicroseconds = 1_000
    }

    /// <summary>
    /// One stream: an adapter table, the service that writes it, and how its batches are recorded and read.
    /// </summary>
    /// <param name="TableName">The adapter table.</param>
    /// <param name="ServiceId">The name of the adapter service that writes the table: the value it writes to
    /// OServiceTracking2.ServiceId.</param>
    /// <param name="TableClass">The table's class.</param>
    /// <param name="KeyColumn">The table's partition-key column, or null for an unpartitioned table.</param>
    /// <param name="KeyPrecision">The precision to which the key bounds are widened, or null when there's no key
    /// column.</param>
    /// <param name="StampColumn">The column that stamps each row as it's written or changed.</param>
    /// <param name="LocatorPolicy">Which locator kinds the stream's manifest rows can carry.</param>
    public sealed record GcapStream(
        string TableName,
        string ServiceId,
        GcapTableClass TableClass,
        string? KeyColumn,
        GcapKeyPrecision? KeyPrecision,
        string StampColumn,
        GcapLocatorPolicy LocatorPolicy);

    /// <summary>
    /// The 24 streams the adapter records in gcap.BatchManifest and the Cloud Analytics Publisher reads. The adapter's
    /// writers and the publisher share this one list.
    /// </summary>
    public static class GcapStreamCatalog
    {
        const string DateTimeColumn = "DateTime";
        const string RecordCreationTimeUtcColumn = "RecordCreationTimeUtc";
        const string RecordLastChangedUtcColumn = "RecordLastChangedUtc";

        /// <summary>
        /// Every stream, in a fixed order: class by class, as listed in the publisher's documentation.
        /// </summary>
        public static IReadOnlyList<GcapStream> Streams { get; } = new GcapStream[]
        {
            InsertOnlyFeed("LogRecords2", "LogRecordProcessor2", GcapKeyPrecision.OneMicrosecond, GcapLocatorPolicy.DeviceFeed),
            InsertOnlyFeed("StatusData2", "StatusDataProcessor2", GcapKeyPrecision.OneMicrosecond, GcapLocatorPolicy.DeviceFeed),
            InsertOnlyFeed("FaultData2", "FaultDataProcessor2", GcapKeyPrecision.HundredMicroseconds, GcapLocatorPolicy.DeviceFeed),
            InsertOnlyFeed("BinaryData2", "BinaryDataProcessor2", GcapKeyPrecision.OneMicrosecond, GcapLocatorPolicy.WindowsOnly),
            InsertOnlyFeed("AuditLogs2", "AuditLogProcessor2", GcapKeyPrecision.OneMicrosecond, GcapLocatorPolicy.KeyList),

            Location("FaultDataLocations2", "FaultDataLocationService2", GcapKeyPrecision.HundredMicroseconds),
            Location("StatusDataLocations2", "StatusDataLocationService2", GcapKeyPrecision.OneMicrosecond),

            PartitionedUpsert("ChargeEvents2", "ChargeEventProcessor2", "StartTime"),
            PartitionedUpsert("DriverChanges2", "DriverChangeProcessor2", DateTimeColumn),
            PartitionedUpsert("DutyStatusLogs2", "DutyStatusLogProcessor2", DateTimeColumn),
            PartitionedUpsert("DVIRLogs2", "DVIRLogProcessor2", DateTimeColumn),
            PartitionedUpsert("DVIRDefects2", "DVIRLogProcessor2", "DVIRLogDateTime"),
            PartitionedUpsert("DVIRDefectRemarks2", "DVIRLogProcessor2", "DVIRLogDateTime"),
            PartitionedUpsert("ExceptionEvents2", "ExceptionEventProcessor2", "ActiveFrom"),
            PartitionedUpsert("FuelAndEnergyUsed2", "FuelAndEnergyUsedProcessor2", DateTimeColumn),
            PartitionedUpsert("ShipmentLogs2", "ShipmentLogProcessor2", DateTimeColumn),
            PartitionedUpsert("Trips2", "TripProcessor2", "Start"),

            Reference("Devices2", "DeviceProcessor2"),
            Reference("Diagnostics2", "DiagnosticProcessor2"),
            Reference("Groups2", "GroupProcessor2"),
            Reference("Rules2", "RuleProcessor2"),
            Reference("Users2", "UserProcessor2"),
            Reference("Zones2", "ZoneProcessor2"),
            Reference("ZoneTypes2", "ZoneTypeProcessor2"),
        };

        static readonly Dictionary<string, GcapStream> streamsByTableName = Streams.ToDictionary(stream => stream.TableName, StringComparer.Ordinal);

        /// <summary>
        /// Returns the stream of <paramref name="tableName"/>.
        /// </summary>
        /// <param name="tableName">An adapter table name, such as LogRecords2.</param>
        /// <exception cref="ArgumentException">The table isn't streamed.</exception>
        public static GcapStream GetByTableName(string tableName)
        {
            if (tableName != null && streamsByTableName.TryGetValue(tableName, out var stream))
            {
                return stream;
            }
            throw new ArgumentException($"The table '{tableName}' is not one of the Cloud Analytics Publisher's streamed tables.", nameof(tableName));
        }

        /// <summary>
        /// Returns the streams that <paramref name="serviceId"/> writes, in catalog order; empty for a service that writes
        /// none.
        /// </summary>
        /// <param name="serviceId">The name of an adapter service, such as LogRecordProcessor2.</param>
        public static IReadOnlyList<GcapStream> GetByServiceId(string serviceId)
        {
            return Streams.Where(stream => string.Equals(stream.ServiceId, serviceId, StringComparison.Ordinal)).ToArray();
        }

        static GcapStream InsertOnlyFeed(string tableName, string serviceId, GcapKeyPrecision keyPrecision, GcapLocatorPolicy locatorPolicy)
        {
            return new GcapStream(tableName, serviceId, GcapTableClass.InsertOnlyFeed, DateTimeColumn, keyPrecision, RecordCreationTimeUtcColumn, locatorPolicy);
        }

        static GcapStream Location(string tableName, string serviceId, GcapKeyPrecision keyPrecision)
        {
            return new GcapStream(tableName, serviceId, GcapTableClass.Location, DateTimeColumn, keyPrecision, RecordLastChangedUtcColumn, GcapLocatorPolicy.None);
        }

        static GcapStream PartitionedUpsert(string tableName, string serviceId, string keyColumn)
        {
            return new GcapStream(tableName, serviceId, GcapTableClass.PartitionedUpsert, keyColumn, GcapKeyPrecision.OneMicrosecond, RecordLastChangedUtcColumn, GcapLocatorPolicy.None);
        }

        static GcapStream Reference(string tableName, string serviceId)
        {
            return new GcapStream(tableName, serviceId, GcapTableClass.Reference, null, null, RecordLastChangedUtcColumn, GcapLocatorPolicy.None);
        }
    }
}
