using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Class A's read scenario: three LogRecords2 batches, one of each locator kind, among other batches' rows at the same
    /// keys. The read plan's tests use it in memory, and the database tests insert it under their own ids. On PostgreSQL its
    /// <see cref="Day"/> must lie in the database's dated partitions; the convergence world checks that before it writes.
    /// </summary>
    static class ReadPlanScenario
    {
        public static readonly DateTime Day = new(2026, 10, 22, 0, 0, 0, DateTimeKind.Utc);
        public static readonly DateTime Stamp = new(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);

        public static DateTime At(int hour, int minute) => Day.AddHours(hour).AddMinutes(minute);

        public static Dictionary<string, object> LogRecord(long id, long deviceId, DateTime key, DateTime stamp) => new()
        {
            ["id"] = id,
            ["GeotabId"] = $"b{id}",
            ["DateTime"] = key,
            ["DeviceId"] = deviceId,
            ["Latitude"] = 43.5,
            ["Longitude"] = -79.6,
            ["Speed"] = 50f,
            ["RecordCreationTimeUtc"] = stamp,
        };

        public static ManifestEntry Entry(long id, int count, DateTime stamp, DateTime keyMin, DateTime keyMax, GcapLocator locator) => new(
            id, "LogRecords2", "LogRecordProcessor2", GcapManifestEntry.BatchEntryKind, null, count, stamp, stamp, null, null, keyMin, keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), stamp);

        /// <summary>
        /// The scenario's rows, its three entries, and the ids of the rows its batches hold.
        /// </summary>
        /// <param name="device">The id of each of the scenario's devices, numbered 1 to 8, in the same order.</param>
        /// <param name="firstRowId">The first row's id; the rest follow it.</param>
        public static (List<Dictionary<string, object>> Rows, ManifestEntry[] Entries, long[] BatchRowIds) Build(Func<int, long> device, long firstRowId)
        {
            var rows = new List<Dictionary<string, object>>();
            var batchRows = new List<long>();
            var next = firstRowId;
            void Row(int deviceNumber, DateTime key, DateTime stamp, bool inBatch)
            {
                rows.Add(LogRecord(next, device(deviceNumber), key, stamp));
                if (inBatch)
                {
                    batchRows.Add(next);
                }
                next++;
            }

            // A, a window: devices 1 and 2 every five minutes from 10:00 to 10:30.
            for (var minute = 0; minute <= 30; minute += 5)
            {
                Row(1, At(10, minute), Stamp, true);
                Row(2, At(10, minute), Stamp, true);
            }
            var a = Entry(101, 14, Stamp, At(10, 0), At(10, 30), GcapLocator.Window);

            // B, a device feed ending at 11:00: two devices in its window, device 3 from the day before, and device 4
            // across A's window, its row at 10:15 inside it.
            var stampB = Stamp.AddSeconds(2);
            foreach (var minute in new[] { 45, 50, 55, 60 })
            {
                Row(1, At(10, minute), stampB, true);
                Row(2, At(10, minute), stampB, true);
            }
            Row(3, Day.AddHours(-1), stampB, true);
            Row(3, Day.AddMinutes(-30), stampB, true);
            Row(4, At(8, 0), stampB, true);
            Row(4, At(10, 15), stampB, true);
            Row(4, At(10, 40), stampB, true);
            var b = Entry(102, 13, stampB, Day.AddHours(-1), At(11, 0), GcapLocator.ForDeviceRanges([new GcapDeviceRange(device(3), Day.AddHours(-1), Day.AddMinutes(-30)), new GcapDeviceRange(device(4), At(8, 0), At(10, 40))]));

            // C, merged windows: 06:00 to 06:10, and 14:00 to 16:30, read in three slices.
            var stampC = Stamp.AddSeconds(4);
            Row(5, At(6, 5), stampC, true);
            foreach (var key in new[] { At(14, 0), At(15, 0), At(16, 0), At(16, 30) })
            {
                Row(6, key, stampC, true);
            }
            var c = Entry(103, 5, stampC, At(6, 0), At(16, 30), GcapLocator.ForWindows([new GcapKeyWindow(At(6, 0), At(6, 10)), new GcapKeyWindow(At(14, 0), At(16, 30))]));

            // Other batches' rows at the same keys: an earlier one, and a later one that re-stamped a row.
            Row(7, At(10, 10), Stamp.AddHours(-1), false);
            Row(8, At(15, 30), Stamp.AddHours(1), false);
            Row(4, At(9, 0), Stamp.AddHours(1), false);
            return (rows, [a, b, c], batchRows.ToArray());
        }
    }
}
