using NpgsqlTypes;
using System;
using System.Collections.Generic;
using Column = MyGeotabAPIAdapter.Tests.VolumeBulkLoader.Column;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The volume generator's tables: the columns it writes of each, and each row's values from the model.
    /// </summary>
    static partial class VolumeGenerator
    {
        static readonly Column[] DeviceColumns =
        [
            new("id", NpgsqlDbType.Bigint, typeof(long)),
            new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
            new("DeviceType", NpgsqlDbType.Varchar, typeof(string)),
            new("Name", NpgsqlDbType.Varchar, typeof(string)),
            new("EntityStatus", NpgsqlDbType.Integer, typeof(int)),
            new("RecordLastChangedUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
        ];

        static readonly Dictionary<string, Column[]> FeedColumns = new(StringComparer.Ordinal)
        {
            ["LogRecords2"] =
            [
                new("id", NpgsqlDbType.Bigint, typeof(long)),
                new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
                new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
                new("DeviceId", NpgsqlDbType.Bigint, typeof(long)),
                new("Latitude", NpgsqlDbType.Double, typeof(double)),
                new("Longitude", NpgsqlDbType.Double, typeof(double)),
                new("Speed", NpgsqlDbType.Real, typeof(float)),
                new("RecordCreationTimeUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
            ],
            ["StatusData2"] =
            [
                new("id", NpgsqlDbType.Bigint, typeof(long)),
                new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
                new("Data", NpgsqlDbType.Double, typeof(double)),
                new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
                new("DeviceId", NpgsqlDbType.Bigint, typeof(long)),
                new("DiagnosticId", NpgsqlDbType.Bigint, typeof(long)),
                new("RecordCreationTimeUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
            ],
            ["FaultData2"] =
            [
                new("id", NpgsqlDbType.Bigint, typeof(long)),
                new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
                new("ClassCode", NpgsqlDbType.Varchar, typeof(string)),
                new("ControllerId", NpgsqlDbType.Varchar, typeof(string)),
                new("Count", NpgsqlDbType.Integer, typeof(int)),
                new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
                new("DeviceId", NpgsqlDbType.Bigint, typeof(long)),
                new("DiagnosticId", NpgsqlDbType.Bigint, typeof(long)),
                new("FailureModeId", NpgsqlDbType.Varchar, typeof(string)),
                new("FailureModeName", NpgsqlDbType.Varchar, typeof(string)),
                new("FaultState", NpgsqlDbType.Varchar, typeof(string)),
                new("Severity", NpgsqlDbType.Varchar, typeof(string)),
                new("RecordCreationTimeUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
            ],
            ["BinaryData2"] =
            [
                new("id", NpgsqlDbType.Uuid, typeof(Guid)),
                new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
                new("BinaryType", NpgsqlDbType.Varchar, typeof(string)),
                new("ControllerId", NpgsqlDbType.Varchar, typeof(string)),
                new("Data", NpgsqlDbType.Bytea, typeof(byte[])),
                new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
                new("DeviceId", NpgsqlDbType.Bigint, typeof(long)),
                new("Version", NpgsqlDbType.Bigint, typeof(long)),
                new("RecordCreationTimeUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
            ],
            ["AuditLogs2"] =
            [
                new("id", NpgsqlDbType.Uuid, typeof(Guid)),
                new("GeotabId", NpgsqlDbType.Varchar, typeof(string)),
                new("Comment", NpgsqlDbType.Text, typeof(string)),
                new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
                new("Name", NpgsqlDbType.Varchar, typeof(string)),
                new("UserName", NpgsqlDbType.Varchar, typeof(string)),
                new("Version", NpgsqlDbType.Bigint, typeof(long)),
                new("RecordCreationTimeUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
            ],
        };

        static readonly Column[] LocationColumns =
        [
            new("id", NpgsqlDbType.Bigint, typeof(long)),
            new("DeviceId", NpgsqlDbType.Bigint, typeof(long)),
            new("DateTime", NpgsqlDbType.Timestamp, typeof(DateTime)),
            new("Latitude", NpgsqlDbType.Double, typeof(double)),
            new("Longitude", NpgsqlDbType.Double, typeof(double)),
            new("Speed", NpgsqlDbType.Real, typeof(float)),
            new("Bearing", NpgsqlDbType.Real, typeof(float)),
            new("Direction", NpgsqlDbType.Varchar, typeof(string)),
            new("LongLatProcessed", NpgsqlDbType.Boolean, typeof(bool)),
            new("RecordLastChangedUtc", NpgsqlDbType.Timestamp, typeof(DateTime)),
        ];

        // A binary record's payload: a fixed 64 bytes, as small device payloads are.
        static readonly byte[] BinaryPayload = new byte[64];

        // The values of a feed's row, in its columns' order.
        static object[] ValuesOf(VolumeModel.Feed feed, VolumeModel.Batch batch, VolumeModel.Row row)
        {
            var geotabId = $"b{row.Id:X}";
            var deviceId = VolumeModel.DeviceId(row.Device);
            switch (feed.TableName)
            {
                case "LogRecords2":
                    var (latitude, longitude) = Position(row);
                    return [row.Id, geotabId, row.DateTime, deviceId, latitude, longitude, (float)(row.Slot % 120), batch.Created];
                case "StatusData2":
                    return [row.Id, geotabId, (double)(row.Slot % 100), row.DateTime, deviceId, FirstDiagnosticId + row.Slot % 2, batch.Created];
                case "FaultData2":
                    return [row.Id, geotabId, "Volume", "Volume controller", 1, row.DateTime, deviceId, FirstDiagnosticId + 2, "Volume failure mode", "Volume failure mode name", "Active", "Information", batch.Created];
                case "BinaryData2":
                    return [VolumeModel.UuidOf(row.Id), geotabId, "Volume", "Volume controller", BinaryPayload, row.DateTime, deviceId, row.Id, batch.Created];
                default:
                    return [VolumeModel.UuidOf(row.Id), geotabId, null, row.DateTime, "Volume audit", $"volume.user{row.Device}", row.Id, batch.Created];
            }
        }

        // A location row: unprocessed with no position, as the adapter writes it, or processed, as the location service
        // leaves it.
        static object[] LocationOf(VolumeModel.Row row, bool processed, DateTime recordLastChangedUtc)
        {
            var deviceId = VolumeModel.DeviceId(row.Device);
            if (processed == false)
            {
                return [row.Id, deviceId, row.DateTime, null, null, null, null, null, false, recordLastChangedUtc];
            }
            var (latitude, longitude) = Position(row);
            return [row.Id, deviceId, row.DateTime, latitude, longitude, (float)(row.Slot % 120), (float)(row.Slot * 7 % 360), "N", true, recordLastChangedUtc];
        }

        // A position near the device's home that wanders with its slot.
        static (double Latitude, double Longitude) Position(VolumeModel.Row row) => (43.0 + row.Device * 0.0002 + Math.Sin(row.Slot / 10.0) * 0.01, -79.0 - row.Device * 0.0002 + Math.Cos(row.Slot / 10.0) * 0.01);
    }
}
