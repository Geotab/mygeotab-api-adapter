#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Chooses the locator of an insert-only feed's batch, from the batch's rows in memory, so that the Cloud Analytics
    /// Publisher reads back every row of the batch and as few others as it can. Every bound is widened to the stream's
    /// key precision (<see cref="GcapTimeWidening"/>).
    /// </summary>
    public static class GcapLocatorChooser
    {
        /// <summary>
        /// The most device ranges a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> locator holds.
        /// </summary>
        public const int MaxDeviceRanges = 256;

        /// <summary>
        /// The most keys a <see cref="GcapLocatorKind.KeyList"/> locator holds.
        /// </summary>
        public const int MaxKeys = 1_000;

        /// <summary>
        /// The most windows a <see cref="GcapLocatorKind.MergedWindows"/> locator holds.
        /// </summary>
        public const int MaxWindows = 256;

        /// <summary>
        /// Neighbouring keys closer than this share a window; a <see cref="GcapLocatorKind.Window"/> spans at most this
        /// much where the policy offers the choice.
        /// </summary>
        public static readonly TimeSpan WindowGap = TimeSpan.FromHours(1);

        /// <summary>
        /// Chooses for a stream with the <see cref="GcapLocatorPolicy.DeviceFeed"/> policy: a window when every row lies
        /// within <see cref="GcapLocator.DeviceFeedWindowLength"/> of the newest; a device range for each device with
        /// older rows, when at most <see cref="MaxDeviceRanges"/> have them; otherwise merged windows over every row.
        /// </summary>
        /// <param name="stream">The batch's stream.</param>
        /// <param name="rows">The batch's rows: each one's DeviceId and partition key.</param>
        public static GcapLocatorChoice ChooseForDeviceFeed(GcapStream stream, IReadOnlyList<(long DeviceId, DateTime DateTime)> rows)
        {
            var precision = RequirePolicy(stream, GcapLocatorPolicy.DeviceFeed);
            RequireRows(rows);

            var oldest = rows[0].DateTime;
            var newest = rows[0].DateTime;
            foreach (var row in rows)
            {
                if (row.DateTime < oldest) oldest = row.DateTime;
                if (row.DateTime > newest) newest = row.DateTime;
            }
            var keyMin = GcapTimeWidening.Floor(oldest, precision);
            var keyMax = GcapTimeWidening.Ceiling(newest, precision);
            var windowStart = GcapLocator.GetWindowStart(keyMax, precision);

            var olderRowsByDevice = new Dictionary<long, (DateTime Earliest, DateTime Latest)>();
            foreach (var row in rows)
            {
                if (row.DateTime >= windowStart)
                {
                    continue;
                }
                if (olderRowsByDevice.TryGetValue(row.DeviceId, out var range))
                {
                    olderRowsByDevice[row.DeviceId] = (row.DateTime < range.Earliest ? row.DateTime : range.Earliest, row.DateTime > range.Latest ? row.DateTime : range.Latest);
                }
                else if (olderRowsByDevice.Count == MaxDeviceRanges)
                {
                    return new GcapLocatorChoice(keyMin, keyMax, MergeWindows(rows.Select(r => r.DateTime), precision));
                }
                else
                {
                    olderRowsByDevice.Add(row.DeviceId, (row.DateTime, row.DateTime));
                }
            }

            if (olderRowsByDevice.Count == 0)
            {
                return new GcapLocatorChoice(keyMin, keyMax, GcapLocator.Window);
            }
            var deviceRanges = olderRowsByDevice
                .OrderBy(entry => entry.Key)
                .Select(entry => new GcapDeviceRange(entry.Key, GcapTimeWidening.Floor(entry.Value.Earliest, precision), GcapTimeWidening.Ceiling(entry.Value.Latest, precision)))
                .ToArray();
            return new GcapLocatorChoice(keyMin, keyMax, GcapLocator.ForDeviceRanges(deviceRanges));
        }

        /// <summary>
        /// Chooses for a stream with the <see cref="GcapLocatorPolicy.WindowsOnly"/> policy: a window when the keys span at
        /// most <see cref="WindowGap"/>, otherwise merged windows.
        /// </summary>
        /// <param name="stream">The batch's stream.</param>
        /// <param name="keys">The partition keys of the batch's rows.</param>
        public static GcapLocatorChoice ChooseForWindowsOnly(GcapStream stream, IReadOnlyList<DateTime> keys)
        {
            var precision = RequirePolicy(stream, GcapLocatorPolicy.WindowsOnly);
            RequireRows(keys);

            var (keyMin, keyMax, span) = GetBounds(keys, precision);
            var locator = span <= WindowGap ? GcapLocator.Window : MergeWindows(keys, precision);
            return new GcapLocatorChoice(keyMin, keyMax, locator);
        }

        /// <summary>
        /// Chooses for a stream with the <see cref="GcapLocatorPolicy.KeyList"/> policy: every distinct (id, key floored
        /// to the microsecond) when there are at most <see cref="MaxKeys"/>, ordered by key, then id; otherwise a window
        /// when the keys span at most <see cref="WindowGap"/>, or merged windows.
        /// </summary>
        /// <param name="stream">The batch's stream.</param>
        /// <param name="rows">The batch's rows: each one's id and partition key.</param>
        public static GcapLocatorChoice ChooseForKeyList(GcapStream stream, IReadOnlyList<(Guid Id, DateTime DateTime)> rows)
        {
            var precision = RequirePolicy(stream, GcapLocatorPolicy.KeyList);
            RequireRows(rows);

            var (keyMin, keyMax, span) = GetBounds(rows.Select(row => row.DateTime), precision);
            var keys = new HashSet<GcapKey>();
            foreach (var row in rows)
            {
                keys.Add(new GcapKey(row.Id, GcapTimeWidening.FloorToMicrosecond(row.DateTime)));
                if (keys.Count > MaxKeys)
                {
                    var locator = span <= WindowGap ? GcapLocator.Window : MergeWindows(rows.Select(r => r.DateTime), precision);
                    return new GcapLocatorChoice(keyMin, keyMax, locator);
                }
            }
            var orderedKeys = keys.OrderBy(key => key.DateTime).ThenBy(key => key.Id).ToArray();
            return new GcapLocatorChoice(keyMin, keyMax, GcapLocator.ForKeys(orderedKeys));
        }

        /// <summary>
        /// Splits the keys into windows wherever neighbouring keys lie more than <see cref="WindowGap"/> apart. Beyond
        /// <see cref="MaxWindows"/> windows, the windows either side of the smallest gap merge, again and again; merging
        /// doesn't change the other gaps, so this keeps the largest <see cref="MaxWindows"/> - 1 gaps, and of equal gaps
        /// the later ones. Merged windows that come out as one are a <see cref="GcapLocatorKind.Window"/>, which means the
        /// same and needs no bytes.
        /// </summary>
        static GcapLocator MergeWindows(IEnumerable<DateTime> keys, GcapKeyPrecision precision)
        {
            var sortedKeys = keys.ToArray();
            Array.Sort(sortedKeys);

            var boundaries = new List<(long GapTicks, int Index)>();
            for (var i = 1; i < sortedKeys.Length; i++)
            {
                var gap = sortedKeys[i] - sortedKeys[i - 1];
                if (gap > WindowGap)
                {
                    boundaries.Add((gap.Ticks, i));
                }
            }
            if (boundaries.Count == 0)
            {
                return GcapLocator.Window;
            }
            if (boundaries.Count > MaxWindows - 1)
            {
                boundaries = boundaries
                    .OrderByDescending(boundary => boundary.GapTicks)
                    .ThenByDescending(boundary => boundary.Index)
                    .Take(MaxWindows - 1)
                    .OrderBy(boundary => boundary.Index)
                    .ToList();
            }

            var windows = new GcapKeyWindow[boundaries.Count + 1];
            var start = 0;
            for (var i = 0; i < boundaries.Count; i++)
            {
                windows[i] = NewWindow(sortedKeys[start], sortedKeys[boundaries[i].Index - 1], precision);
                start = boundaries[i].Index;
            }
            windows[^1] = NewWindow(sortedKeys[start], sortedKeys[^1], precision);
            return GcapLocator.ForWindows(windows);
        }

        static GcapKeyWindow NewWindow(DateTime earliest, DateTime latest, GcapKeyPrecision precision)
        {
            return new GcapKeyWindow(GcapTimeWidening.Floor(earliest, precision), GcapTimeWidening.Ceiling(latest, precision));
        }

        static (DateTime KeyMin, DateTime KeyMax, TimeSpan Span) GetBounds(IEnumerable<DateTime> keys, GcapKeyPrecision precision)
        {
            var oldest = DateTime.MaxValue;
            var newest = DateTime.MinValue;
            foreach (var key in keys)
            {
                if (key < oldest) oldest = key;
                if (key > newest) newest = key;
            }
            return (GcapTimeWidening.Floor(oldest, precision), GcapTimeWidening.Ceiling(newest, precision), newest - oldest);
        }

        static GcapKeyPrecision RequirePolicy(GcapStream stream, GcapLocatorPolicy policy)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (stream.LocatorPolicy != policy || stream.KeyPrecision == null)
            {
                throw new ArgumentException($"The stream of {stream.TableName} has the {stream.LocatorPolicy} locator policy, not {policy}.", nameof(stream));
            }
            return stream.KeyPrecision.Value;
        }

        static void RequireRows<T>(IReadOnlyList<T> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            if (rows.Count == 0)
            {
                throw new ArgumentException("An empty batch has no locator, and writes no manifest row.", nameof(rows));
            }
        }
    }
}
