using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapLocatorChooser"/>. The property that matters: a manifest row's bounds and locator,
    /// as the Cloud Analytics Publisher decodes them, cover every row of the batch, whether the engine stored the row's key
    /// exactly (SQL Server) or rounded it either way to the column's precision (PostgreSQL). A row the locator misses is
    /// never published. The other tests pin which kind is chosen, the caps, how windows merge beyond them, and that a
    /// stray old or future-dated row gets a small window of its own.
    /// </summary>
    public class GcapLocatorChooserTests
    {
        static readonly GcapStream LogRecords = GcapStreamCatalog.GetByTableName("LogRecords2");
        static readonly GcapStream FaultData = GcapStreamCatalog.GetByTableName("FaultData2");
        static readonly GcapStream BinaryData = GcapStreamCatalog.GetByTableName("BinaryData2");
        static readonly GcapStream AuditLogs = GcapStreamCatalog.GetByTableName("AuditLogs2");

        // A whole multiple of 100 microseconds, and a time with a seventh digit.
        static readonly DateTime T = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
        static readonly DateTime SevenDigits = T.AddTicks(1_234_567);

        [Fact]
        public void DeviceFeed_EveryRowWithinFifteenMinutesOfTheNewest_IsAWindowWithWidenedBounds()
        {
            var rows = new[] { (1L, SevenDigits), (2L, SevenDigits.AddMinutes(-14)), (1L, SevenDigits.AddMinutes(-3)) };

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits.AddMinutes(-14)), choice.KeyMin);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits), choice.KeyMax);
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void DeviceFeed_ARowExactlyAtTheWindowStart_IsInsideTheWindow()
        {
            var rows = new[] { (1L, T), (2L, T - GcapLocator.DeviceFeedWindowLength) };

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(FaultData, rows);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
            AssertCovers(FaultData, choice, rows);
        }

        [Fact]
        public void DeviceFeed_ARowJustBeforeTheWindowStart_GetsAWidenedDeviceRange()
        {
            var justBefore = T - GcapLocator.DeviceFeedWindowLength - TimeSpan.FromTicks(1);
            var rows = new[] { (1L, T), (2L, justBefore) };

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(FaultData, rows);

            Assert.Equal(GcapLocatorKind.WindowAndDeviceRanges, choice.Locator.Kind);
            var deviceRange = Assert.Single(choice.Locator.DeviceRanges);
            Assert.Equal(new GcapDeviceRange(2, T - GcapLocator.DeviceFeedWindowLength - TimeSpan.FromTicks(1_000), T - GcapLocator.DeviceFeedWindowLength), deviceRange);
            AssertCovers(FaultData, choice, rows);
        }

        [Fact]
        public void DeviceFeed_OlderRowsOnAsManyDevicesAsTheCap_GetOneRangePerDeviceInDeviceOrder()
        {
            var rows = new List<(long DeviceId, DateTime DateTime)> { (0, SevenDigits) };
            for (var deviceId = GcapLocatorChooser.MaxDeviceRanges; deviceId >= 1; deviceId--)
            {
                rows.Add((deviceId, SevenDigits.AddMinutes(-1)));               // in the window: not part of its range
                rows.Add((deviceId, SevenDigits.AddHours(-deviceId)));
                rows.Add((deviceId, SevenDigits.AddHours(-deviceId).AddMinutes(-30)));
            }

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.WindowAndDeviceRanges, choice.Locator.Kind);
            Assert.Equal(Enumerable.Range(1, GcapLocatorChooser.MaxDeviceRanges).Select(i => (long)i), choice.Locator.DeviceRanges.Select(range => range.DeviceId));
            var firstRange = choice.Locator.DeviceRanges[0];
            Assert.Equal(GcapTimeWidening.FloorToMicrosecond(SevenDigits.AddHours(-1).AddMinutes(-30)), firstRange.Earliest);
            Assert.Equal(GcapTimeWidening.CeilingToMicrosecond(SevenDigits.AddHours(-1)), firstRange.Latest);
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void DeviceFeed_OlderRowsOnMoreDevicesThanTheCap_AreMergedWindows()
        {
            // 257 devices, each with one older row two hours from the next: 258 windows with the newest, merged to 256.
            var rows = new List<(long DeviceId, DateTime DateTime)> { (0, T) };
            for (var k = 1; k <= GcapLocatorChooser.MaxDeviceRanges + 1; k++)
            {
                rows.Add((k, T.AddHours(-2 * k)));
            }

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(GcapLocatorChooser.MaxWindows, choice.Locator.Windows.Count);
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void DeviceFeed_OlderRowsOnMoreDevicesThanTheCapButNoGapOverAnHour_IsAWindow()
        {
            // Merged windows that come out as one mean the same as a window, which needs no bytes.
            var rows = new List<(long DeviceId, DateTime DateTime)> { (0, T) };
            for (var k = 1; k <= GcapLocatorChooser.MaxDeviceRanges + 1; k++)
            {
                rows.Add((k, T.AddMinutes(-15 - 10 * k)));
            }

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void DeviceFeed_ABatchFrom300DevicesWithOneRow60DaysOld_IsTwoSmallWindows()
        {
            // Every device has rows before the 15-minute window, too many devices for ranges, so the windows merge. The old
            // row gets a window of its own, rather than one window stretched over 60 days.
            var old = SevenDigits.AddDays(-60);
            var rows = new List<(long DeviceId, DateTime DateTime)> { (0, SevenDigits) };
            for (var deviceId = 1; deviceId <= 300; deviceId++)
            {
                rows.Add((deviceId, SevenDigits.AddMinutes(-20).AddSeconds(-deviceId)));
            }
            rows.Add((1, old));

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(2, choice.Locator.Windows.Count);
            Assert.Equal(new GcapKeyWindow(GcapTimeWidening.FloorToMicrosecond(old), GcapTimeWidening.CeilingToMicrosecond(old)), choice.Locator.Windows[0]);
            Assert.True(WindowsSpan(choice) < TimeSpan.FromMinutes(30), $"The windows span {WindowsSpan(choice)}.");
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void DeviceFeed_ABatchFrom300DevicesWhoseNewestRowIsFutureDated_IsTwoSmallWindows()
        {
            // A device clock three years ahead puts the 15-minute window in the future, so every other row is older: too
            // many devices for ranges, and the merged windows keep the future row apart.
            var future = SevenDigits.AddYears(3);
            var rows = new List<(long DeviceId, DateTime DateTime)> { (0, future) };
            for (var deviceId = 1; deviceId <= 300; deviceId++)
            {
                rows.Add((deviceId, SevenDigits.AddSeconds(-deviceId)));
            }

            var choice = GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, rows);

            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(2, choice.Locator.Windows.Count);
            Assert.Equal(new GcapKeyWindow(GcapTimeWidening.FloorToMicrosecond(future), GcapTimeWidening.CeilingToMicrosecond(future)), choice.Locator.Windows[1]);
            Assert.True(WindowsSpan(choice) < TimeSpan.FromMinutes(10), $"The windows span {WindowsSpan(choice)}.");
            AssertCovers(LogRecords, choice, rows);
        }

        [Fact]
        public void WindowsOnly_KeysSpanningExactlyAnHour_IsAWindow()
        {
            var keys = new[] { SevenDigits, SevenDigits.AddHours(1) };

            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
            AssertCovers(BinaryData, choice, keys.Select(key => (0L, key)));
        }

        [Fact]
        public void WindowsOnly_KeysWithAGapOverAnHour_AreMergedWindows()
        {
            // The last key is an hour and a tick after the one before it.
            var lastKey = SevenDigits.AddMinutes(70).AddTicks(1);
            var keys = new[] { lastKey, SevenDigits, SevenDigits.AddMinutes(10) };

            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(
                new[]
                {
                    new GcapKeyWindow(GcapTimeWidening.FloorToMicrosecond(SevenDigits), GcapTimeWidening.CeilingToMicrosecond(SevenDigits.AddMinutes(10))),
                    new GcapKeyWindow(GcapTimeWidening.FloorToMicrosecond(lastKey), GcapTimeWidening.CeilingToMicrosecond(lastKey)),
                },
                choice.Locator.Windows);
            AssertCovers(BinaryData, choice, keys.Select(key => (0L, key)));
        }

        [Fact]
        public void WindowsOnly_KeysSpanningHoursWithNoGapOverAnHour_IsAWindow()
        {
            var keys = Enumerable.Range(0, 10).Select(i => SevenDigits.AddMinutes(45 * i)).ToArray();

            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
        }

        [Fact]
        public void KeyList_AsManyKeysAsTheCap_IsTheKeysFlooredAndOrderedByTimeThenId()
        {
            var rows = Enumerable.Range(0, GcapLocatorChooser.MaxKeys)
                .Select(i => (Id: Guid.NewGuid(), DateTime: SevenDigits.AddSeconds(-(i % 100))))
                .ToArray();

            var choice = GcapLocatorChooser.ChooseForKeyList(AuditLogs, rows);

            Assert.Equal(GcapLocatorKind.KeyList, choice.Locator.Kind);
            var expected = rows.Select(row => new GcapKey(row.Id, GcapTimeWidening.FloorToMicrosecond(row.DateTime))).OrderBy(key => key.DateTime).ThenBy(key => key.Id);
            Assert.Equal(expected, choice.Locator.Keys);
            AssertCovers(AuditLogs, choice, rows.Select(row => (row.Id, row.DateTime)));
        }

        [Fact]
        public void KeyList_TheSameKeyWithinOneMicrosecond_CountsOnce()
        {
            var id = Guid.NewGuid();
            var rows = Enumerable.Range(0, GcapLocatorChooser.MaxKeys - 1)
                .Select(i => (Id: Guid.NewGuid(), DateTime: SevenDigits.AddSeconds(i)))
                .Append((id, T.AddTicks(1)))
                .Append((id, T.AddTicks(9)))
                .ToArray();

            var choice = GcapLocatorChooser.ChooseForKeyList(AuditLogs, rows);

            Assert.Equal(GcapLocatorKind.KeyList, choice.Locator.Kind);
            Assert.Equal(GcapLocatorChooser.MaxKeys, choice.Locator.Keys.Count);
            Assert.Contains(new GcapKey(id, T), choice.Locator.Keys);
        }

        [Fact]
        public void KeyList_MoreKeysThanTheCapWithinAnHour_IsAWindow()
        {
            var rows = Enumerable.Range(0, GcapLocatorChooser.MaxKeys + 1).Select(i => (Guid.NewGuid(), SevenDigits.AddSeconds(i % 3600))).ToArray();

            var choice = GcapLocatorChooser.ChooseForKeyList(AuditLogs, rows);

            Assert.Equal(GcapLocatorKind.Window, choice.Locator.Kind);
            AssertCovers(AuditLogs, choice, rows);
        }

        [Fact]
        public void KeyList_MoreKeysThanTheCapWithAGapOverAnHour_AreMergedWindows()
        {
            var rows = Enumerable.Range(0, GcapLocatorChooser.MaxKeys + 1).Select(i => (Guid.NewGuid(), SevenDigits.AddHours(i < 500 ? 0 : 3).AddSeconds(i % 500))).ToArray();

            var choice = GcapLocatorChooser.ChooseForKeyList(AuditLogs, rows);

            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(2, choice.Locator.Windows.Count);
            AssertCovers(AuditLogs, choice, rows);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void MergedWindows_BeyondTheCap_KeepTheLargestGaps(bool gapsGrow)
        {
            // 300 keys, each more than an hour from the next, with distinct gaps: 299 gaps, of which the 255 largest stay.
            var keys = new List<DateTime> { SevenDigits };
            for (var i = 1; i < 300; i++)
            {
                keys.Add(keys[^1] + TimeSpan.FromHours(2) + TimeSpan.FromMinutes(gapsGrow ? i : 300 - i));
            }

            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

            var windows = choice.Locator.Windows;
            Assert.Equal(GcapLocatorChooser.MaxWindows, windows.Count);
            var mergedWindow = gapsGrow ? windows[0] : windows[^1];
            var mergedFirst = gapsGrow ? keys[0] : keys[255];
            var mergedLast = gapsGrow ? keys[44] : keys[299];
            Assert.Equal(new GcapKeyWindow(GcapTimeWidening.FloorToMicrosecond(mergedFirst), GcapTimeWidening.CeilingToMicrosecond(mergedLast)), mergedWindow);
            AssertCovers(BinaryData, choice, keys.Select(key => (0L, key)));
        }

        [Fact]
        public void MergedWindows_EqualGapsBeyondTheCap_MergeEarliestFirst()
        {
            // 258 keys two hours apart: 257 equal gaps, two too many. The two earliest merge.
            var keys = Enumerable.Range(0, GcapLocatorChooser.MaxWindows + 2).Select(i => T.AddHours(2 * i)).ToArray();

            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

            var windows = choice.Locator.Windows;
            Assert.Equal(GcapLocatorChooser.MaxWindows, windows.Count);
            Assert.Equal(new GcapKeyWindow(keys[0], keys[2]), windows[0]);
            Assert.All(windows.Skip(1), window => Assert.Equal(window.Earliest, window.Latest));
        }

        [Fact]
        public void MergedWindows_AGapOfExactlyAnHour_DoesNotSplit_AndOneMicrosecondMoreDoes()
        {
            // The windows split wherever neighbouring keys lie MORE than an hour apart: keys exactly an hour apart are one window.
            var exact = new[] { T, T.AddHours(1), T.AddHours(2) };
            Assert.Equal(GcapLocatorKind.Window, GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, exact).Locator.Kind);

            var over = new[] { T, T.AddHours(1).AddTicks(10), T.AddHours(2).AddTicks(10) };
            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, over);
            Assert.Equal(GcapLocatorKind.MergedWindows, choice.Locator.Kind);
            Assert.Equal(2, choice.Locator.Windows.Count);
            Assert.Equal([new GcapKeyWindow(T, T), new GcapKeyWindow(T.AddHours(1).AddTicks(10), T.AddHours(2).AddTicks(10))], choice.Locator.Windows);
            AssertCovers(BinaryData, choice, over.Select(key => (0L, key)));
        }

        [Fact]
        public void MergedWindows_ExactlyTheCapOfWindows_AreNotMerged_AndOneMoreIs()
        {
            // 256 keys two hours apart are 256 windows, the most there may be: none merges. One more key makes 257, and the two earliest merge.
            var atTheCap = Enumerable.Range(0, GcapLocatorChooser.MaxWindows).Select(i => T.AddHours(2 * i)).ToArray();
            var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, atTheCap);
            Assert.Equal(GcapLocatorChooser.MaxWindows, choice.Locator.Windows.Count);
            Assert.All(choice.Locator.Windows, window => Assert.Equal(window.Earliest, window.Latest));

            var overTheCap = Enumerable.Range(0, GcapLocatorChooser.MaxWindows + 1).Select(i => T.AddHours(2 * i)).ToArray();
            choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, overTheCap);
            Assert.Equal(GcapLocatorChooser.MaxWindows, choice.Locator.Windows.Count);
            Assert.Equal(new GcapKeyWindow(overTheCap[0], overTheCap[1]), choice.Locator.Windows[0]);
            AssertCovers(BinaryData, choice, overTheCap.Select(key => (0L, key)));
        }

        [Fact]
        public void Choose_WithAStreamOfAnotherPolicy_IsRefused()
        {
            var deviceRows = new[] { (1L, T) };
            var keyRows = new[] { (Guid.NewGuid(), T) };

            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForDeviceFeed(BinaryData, deviceRows));
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForWindowsOnly(AuditLogs, new[] { T }));
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForKeyList(LogRecords, keyRows));
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForDeviceFeed(GcapStreamCatalog.GetByTableName("Devices2"), deviceRows));
        }

        [Fact]
        public void Choose_WithAnEmptyBatch_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForDeviceFeed(LogRecords, Array.Empty<(long, DateTime)>()));
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, Array.Empty<DateTime>()));
            Assert.Throws<ArgumentException>(() => GcapLocatorChooser.ChooseForKeyList(AuditLogs, Array.Empty<(Guid, DateTime)>()));
        }

        [Fact]
        public void GetWindowStart_IsFifteenMinutesBeforeKeyMax_AlignedAndClamped()
        {
            Assert.Equal(T.AddMinutes(-15), GcapLocator.GetWindowStart(T, GcapKeyPrecision.HundredMicroseconds));
            Assert.Equal(GcapTimeWidening.Floor(DateTime.MaxValue.AddMinutes(-15), GcapKeyPrecision.OneMicrosecond), GcapLocator.GetWindowStart(DateTime.MaxValue, GcapKeyPrecision.OneMicrosecond));
            Assert.Equal(DateTime.MinValue, GcapLocator.GetWindowStart(DateTime.MinValue.AddMinutes(14), GcapKeyPrecision.OneMicrosecond));
        }

        [Theory]
        [InlineData("LogRecords2")]
        [InlineData("FaultData2")]
        public void DeviceFeed_ForAnyBatch_CoversEveryRowWithinTheCaps(string tableName)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            var random = new Random(39357);
            var kindsSeen = new HashSet<GcapLocatorKind>();
            for (var batch = 0; batch < 150; batch++)
            {
                var devicePool = new[] { 1, 5, 300, 2_000 }[random.Next(4)];
                var rows = RandomTimes(random, random.Next(1, 600)).Select(time => ((long)random.Next(devicePool), time)).ToArray();

                var choice = GcapLocatorChooser.ChooseForDeviceFeed(stream, rows);

                kindsSeen.Add(choice.Locator.Kind);
                Assert.True(choice.Locator.DeviceRanges.Count <= GcapLocatorChooser.MaxDeviceRanges);
                Assert.True(choice.Locator.Windows.Count <= GcapLocatorChooser.MaxWindows);
                AssertCovers(stream, choice, rows);
            }
            Assert.Equal(new[] { GcapLocatorKind.Window, GcapLocatorKind.WindowAndDeviceRanges, GcapLocatorKind.MergedWindows }, kindsSeen.OrderBy(kind => kind));
        }

        [Fact]
        public void WindowsOnly_ForAnyBatch_CoversEveryRowWithinTheCaps()
        {
            var random = new Random(39357);
            var kindsSeen = new HashSet<GcapLocatorKind>();
            for (var batch = 0; batch < 150; batch++)
            {
                var keys = RandomTimes(random, random.Next(1, 600)).ToArray();

                var choice = GcapLocatorChooser.ChooseForWindowsOnly(BinaryData, keys);

                kindsSeen.Add(choice.Locator.Kind);
                Assert.True(choice.Locator.Windows.Count <= GcapLocatorChooser.MaxWindows);
                AssertCovers(BinaryData, choice, keys.Select(key => (0L, key)));
            }
            Assert.Equal(new[] { GcapLocatorKind.Window, GcapLocatorKind.MergedWindows }, kindsSeen.OrderBy(kind => kind));
        }

        [Fact]
        public void KeyList_ForAnyBatch_CoversEveryRowWithinTheCaps()
        {
            var random = new Random(39357);
            var kindsSeen = new HashSet<GcapLocatorKind>();
            for (var batch = 0; batch < 150; batch++)
            {
                var ids = Enumerable.Range(0, 1_200).Select(_ => Guid.NewGuid()).ToArray();
                var rows = RandomTimes(random, random.Next(1, 1_400)).Select(time => (ids[random.Next(ids.Length)], time)).ToArray();

                var choice = GcapLocatorChooser.ChooseForKeyList(AuditLogs, rows);

                kindsSeen.Add(choice.Locator.Kind);
                Assert.True(choice.Locator.Keys.Count <= GcapLocatorChooser.MaxKeys);
                Assert.True(choice.Locator.Windows.Count <= GcapLocatorChooser.MaxWindows);
                AssertCovers(AuditLogs, choice, rows);
            }
            Assert.Equal(new[] { GcapLocatorKind.Window, GcapLocatorKind.KeyList, GcapLocatorKind.MergedWindows }, kindsSeen.OrderBy(kind => kind));
        }

        /// <summary>
        /// Times with a seventh digit: mostly within 15 minutes of the newest, the rest spread over hours, days or a year.
        /// </summary>
        static IEnumerable<DateTime> RandomTimes(Random random, int count)
        {
            var newest = SevenDigits.AddTicks(random.NextInt64(TimeSpan.TicksPerDay));
            var spread = new[] { TimeSpan.FromMinutes(14), TimeSpan.FromHours(3), TimeSpan.FromDays(3), TimeSpan.FromDays(400) }[random.Next(4)];
            var oldShare = random.NextDouble();
            for (var i = 0; i < count; i++)
            {
                var age = random.NextDouble() < oldShare ? spread : GcapLocator.DeviceFeedWindowLength;
                yield return newest.AddTicks(-random.NextInt64(age.Ticks));
            }
        }

        // How much time the merged windows cover in all, which bounds what a read of them scans.
        static TimeSpan WindowsSpan(GcapLocatorChoice choice) => choice.Locator.Windows.Aggregate(TimeSpan.Zero, (sum, window) => sum + (window.Latest - window.Earliest));

        static void AssertCovers(GcapStream stream, GcapLocatorChoice choice, IEnumerable<(long DeviceId, DateTime Key)> rows)
        {
            AssertCovers(stream, choice, rows.Select(row => (row.DeviceId, Guid.Empty, row.Key)));
        }

        static void AssertCovers(GcapStream stream, GcapLocatorChoice choice, IEnumerable<(Guid Id, DateTime Key)> rows)
        {
            AssertCovers(stream, choice, rows.Select(row => (0L, row.Id, row.Key)));
        }

        /// <summary>
        /// Asserts that every row is found by a read of the manifest row as the publisher decodes it: the bounds and the
        /// locator are aligned, and each value an engine may store for the row's key (exact, or rounded either way to the
        /// column's precision) lies within [KeyMin, KeyMax] and is located by the locator.
        /// </summary>
        static void AssertCovers(GcapStream stream, GcapLocatorChoice choice, IEnumerable<(long DeviceId, Guid Id, DateTime Key)> rows)
        {
            var precision = stream.KeyPrecision.Value;
            Assert.Equal(choice.KeyMin, GcapTimeWidening.Floor(choice.KeyMin, precision));
            Assert.Equal(choice.KeyMax, GcapTimeWidening.Ceiling(choice.KeyMax, precision));

            var locator = GcapLocatorCodec.Decode(choice.Locator.Kind, GcapLocatorCodec.Encode(choice.Locator));
            var windowStart = GcapLocator.GetWindowStart(choice.KeyMax, precision);
            var deviceRanges = locator.DeviceRanges.ToDictionary(range => range.DeviceId);
            var keys = locator.Keys.ToHashSet();

            foreach (var row in rows)
            {
                foreach (var stored in new[] { row.Key, GcapTimeWidening.Floor(row.Key, precision), GcapTimeWidening.Ceiling(row.Key, precision) })
                {
                    Assert.True(choice.KeyMin <= stored && stored <= choice.KeyMax, $"{row.Key:O} (stored {stored:O}) is outside [{choice.KeyMin:O}, {choice.KeyMax:O}].");
                    var located = locator.Kind switch
                    {
                        GcapLocatorKind.Window => true,
                        GcapLocatorKind.WindowAndDeviceRanges => stored >= windowStart
                            || (deviceRanges.TryGetValue(row.DeviceId, out var range) && range.Earliest <= stored && stored <= range.Latest),
                        GcapLocatorKind.KeyList => keys.Contains(new GcapKey(row.Id, GcapTimeWidening.FloorToMicrosecond(stored)))
                            || (stored == GcapTimeWidening.FloorToMicrosecond(stored) && keys.Contains(new GcapKey(row.Id, stored.AddTicks(-TimeSpan.TicksPerMicrosecond)))),
                        GcapLocatorKind.MergedWindows => locator.Windows.Any(window => window.Earliest <= stored && stored <= window.Latest),
                        _ => false
                    };
                    Assert.True(located, $"{locator.Kind}: device {row.DeviceId}, id {row.Id}, key {row.Key:O} (stored {stored:O}) is not located.");
                }
            }
        }
    }
}
