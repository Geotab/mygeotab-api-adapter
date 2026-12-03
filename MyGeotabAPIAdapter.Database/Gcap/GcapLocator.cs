#nullable enable
using System;
using System.Collections.Generic;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// How a gcap.BatchManifest row says where its batch's rows lie within [KeyMin, KeyMax]. The values are stored in the
    /// row's LocatorKind column.
    /// </summary>
    public enum GcapLocatorKind : short
    {
        /// <summary>
        /// No locator: the stream isn't an insert-only feed.
        /// </summary>
        None = 0,

        /// <summary>
        /// The rows lie anywhere in [KeyMin, KeyMax].
        /// </summary>
        Window = 1,

        /// <summary>
        /// The rows lie in the window from <see cref="GcapLocator.GetWindowStart"/> to KeyMax, or in the device range of
        /// their DeviceId.
        /// </summary>
        WindowAndDeviceRanges = 2,

        /// <summary>
        /// The rows are exactly the listed keys.
        /// </summary>
        KeyList = 3,

        /// <summary>
        /// The rows lie in the listed windows.
        /// </summary>
        MergedWindows = 4
    }

    /// <summary>
    /// The partition-key range of one device's rows that lie before a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/>
    /// locator's window.
    /// </summary>
    public readonly record struct GcapDeviceRange(long DeviceId, DateTime Earliest, DateTime Latest);

    /// <summary>
    /// One row of a <see cref="GcapLocatorKind.KeyList"/> locator: its id, and its partition key floored to a whole
    /// microsecond. The stored key lies in [<see cref="DateTime"/>, <see cref="DateTime"/> + 1 microsecond].
    /// </summary>
    public readonly record struct GcapKey(Guid Id, DateTime DateTime);

    /// <summary>
    /// One window of a <see cref="GcapLocatorKind.MergedWindows"/> locator.
    /// </summary>
    public readonly record struct GcapKeyWindow(DateTime Earliest, DateTime Latest);

    /// <summary>
    /// A gcap.BatchManifest row's locator: its kind and, for the kinds that need them, its device ranges, keys or windows.
    /// Exactly one list is non-empty for kinds 2 to 4, and none for kinds 0 and 1.
    /// </summary>
    public sealed class GcapLocator
    {
        /// <summary>
        /// The length of a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> locator's window.
        /// </summary>
        public static readonly TimeSpan DeviceFeedWindowLength = TimeSpan.FromMinutes(15);

        static readonly GcapDeviceRange[] noDeviceRanges = Array.Empty<GcapDeviceRange>();
        static readonly GcapKey[] noKeys = Array.Empty<GcapKey>();
        static readonly GcapKeyWindow[] noWindows = Array.Empty<GcapKeyWindow>();

        GcapLocator(GcapLocatorKind kind, IReadOnlyList<GcapDeviceRange> deviceRanges, IReadOnlyList<GcapKey> keys, IReadOnlyList<GcapKeyWindow> windows)
        {
            Kind = kind;
            DeviceRanges = deviceRanges;
            Keys = keys;
            Windows = windows;
        }

        /// <summary>
        /// The locator of a stream that isn't an insert-only feed.
        /// </summary>
        public static GcapLocator None { get; } = new(GcapLocatorKind.None, noDeviceRanges, noKeys, noWindows);

        /// <summary>
        /// A locator whose rows lie anywhere in [KeyMin, KeyMax].
        /// </summary>
        public static GcapLocator Window { get; } = new(GcapLocatorKind.Window, noDeviceRanges, noKeys, noWindows);

        /// <summary>
        /// The locator's kind.
        /// </summary>
        public GcapLocatorKind Kind { get; }

        /// <summary>
        /// The device ranges of a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> locator, ordered by DeviceId.
        /// </summary>
        public IReadOnlyList<GcapDeviceRange> DeviceRanges { get; }

        /// <summary>
        /// The keys of a <see cref="GcapLocatorKind.KeyList"/> locator.
        /// </summary>
        public IReadOnlyList<GcapKey> Keys { get; }

        /// <summary>
        /// The windows of a <see cref="GcapLocatorKind.MergedWindows"/> locator, in time order.
        /// </summary>
        public IReadOnlyList<GcapKeyWindow> Windows { get; }

        /// <summary>
        /// Returns a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> locator.
        /// </summary>
        /// <exception cref="ArgumentException">There are no device ranges.</exception>
        public static GcapLocator ForDeviceRanges(IReadOnlyList<GcapDeviceRange> deviceRanges)
        {
            RequireAny(deviceRanges, nameof(deviceRanges));
            return new GcapLocator(GcapLocatorKind.WindowAndDeviceRanges, deviceRanges, noKeys, noWindows);
        }

        /// <summary>
        /// Returns a <see cref="GcapLocatorKind.KeyList"/> locator.
        /// </summary>
        /// <exception cref="ArgumentException">There are no keys.</exception>
        public static GcapLocator ForKeys(IReadOnlyList<GcapKey> keys)
        {
            RequireAny(keys, nameof(keys));
            return new GcapLocator(GcapLocatorKind.KeyList, noDeviceRanges, keys, noWindows);
        }

        /// <summary>
        /// Returns a <see cref="GcapLocatorKind.MergedWindows"/> locator.
        /// </summary>
        /// <exception cref="ArgumentException">There are no windows.</exception>
        public static GcapLocator ForWindows(IReadOnlyList<GcapKeyWindow> windows)
        {
            RequireAny(windows, nameof(windows));
            return new GcapLocator(GcapLocatorKind.MergedWindows, noDeviceRanges, noKeys, windows);
        }

        /// <summary>
        /// Returns the start of a <see cref="GcapLocatorKind.WindowAndDeviceRanges"/> locator's window:
        /// <paramref name="keyMax"/> less <see cref="DeviceFeedWindowLength"/>, floored to <paramref name="precision"/>.
        /// The adapter and the Cloud Analytics Publisher both compute it here, from the manifest row's KeyMax and the
        /// stream's precision.
        /// </summary>
        public static DateTime GetWindowStart(DateTime keyMax, GcapKeyPrecision precision)
        {
            var windowStart = keyMax.Ticks < DeviceFeedWindowLength.Ticks
                ? DateTime.SpecifyKind(DateTime.MinValue, keyMax.Kind)
                : keyMax - DeviceFeedWindowLength;
            return GcapTimeWidening.Floor(windowStart, precision);
        }

        static void RequireAny<T>(IReadOnlyList<T> items, string parameterName)
        {
            ArgumentNullException.ThrowIfNull(items, parameterName);
            if (items.Count == 0)
            {
                throw new ArgumentException("A locator of this kind needs at least one entry.", parameterName);
            }
        }
    }

    /// <summary>
    /// What <see cref="GcapLocatorChooser"/> chose for a batch: its widened key bounds and its locator.
    /// </summary>
    /// <param name="KeyMin">The batch's lowest partition key, floored to the stream's precision.</param>
    /// <param name="KeyMax">The batch's highest partition key, ceilinged to the stream's precision.</param>
    /// <param name="Locator">The batch's locator.</param>
    public sealed record GcapLocatorChoice(DateTime KeyMin, DateTime KeyMax, GcapLocator Locator);
}
