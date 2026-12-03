#nullable enable
using System;
using System.Buffers.Binary;

namespace MyGeotabAPIAdapter.Database
{
    /// <summary>
    /// Encodes a <see cref="GcapLocator"/> into the bytes of gcap.BatchManifest.Locator, and decodes them. The adapter
    /// writes with it and the Cloud Analytics Publisher reads with it.
    /// <para>
    /// Format version 1. Kinds 0 and 1 have no bytes (null). Kinds 2 to 4 have one version byte, then N fixed-width
    /// entries with no count (the length gives N), integers little-endian:
    /// kind 2, (int64 DeviceId, int64 earliest, int64 latest), 24 bytes each;
    /// kind 3, (16-byte uuid in RFC 4122 byte order, int64 DateTime), 24 bytes each;
    /// kind 4, (int64 earliest, int64 latest), 16 bytes each.
    /// Times are whole microseconds since 1970-01-01 00:00:00, negative before it; <see cref="DateTime.MaxValue"/> is
    /// written as the microsecond after it, 10000-01-01 00:00:00.
    /// </para>
    /// </summary>
    public static class GcapLocatorCodec
    {
        /// <summary>
        /// The format version this class writes, and the only one it reads.
        /// </summary>
        public const byte FormatVersion = 1;

        internal const int DeviceRangeLength = 24;
        internal const int KeyLength = 24;
        internal const int WindowLength = 16;

        static readonly long unixEpochTicks = DateTime.UnixEpoch.Ticks;
        static readonly long minMicroseconds = -unixEpochTicks / TimeSpan.TicksPerMicrosecond;
        static readonly long maxValueMicroseconds = (DateTime.MaxValue.Ticks + 1 - unixEpochTicks) / TimeSpan.TicksPerMicrosecond;

        /// <summary>
        /// Returns the bytes of <paramref name="locator"/>, or null for kinds 0 and 1.
        /// </summary>
        /// <exception cref="ArgumentException">A time isn't a whole microsecond (it wasn't widened), or a range or window
        /// ends before it starts.</exception>
        public static byte[]? Encode(GcapLocator locator)
        {
            ArgumentNullException.ThrowIfNull(locator);

            switch (locator.Kind)
            {
                case GcapLocatorKind.None:
                case GcapLocatorKind.Window:
                    return null;

                case GcapLocatorKind.WindowAndDeviceRanges:
                {
                    var bytes = NewLocatorBytes(locator.DeviceRanges.Count, DeviceRangeLength);
                    var offset = 1;
                    foreach (var deviceRange in locator.DeviceRanges)
                    {
                        RequireStartNotAfterEnd(deviceRange.Earliest, deviceRange.Latest);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset, 8), deviceRange.DeviceId);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset + 8, 8), ToMicroseconds(deviceRange.Earliest));
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset + 16, 8), ToMicroseconds(deviceRange.Latest));
                        offset += DeviceRangeLength;
                    }
                    return bytes;
                }

                case GcapLocatorKind.KeyList:
                {
                    var bytes = NewLocatorBytes(locator.Keys.Count, KeyLength);
                    var offset = 1;
                    foreach (var key in locator.Keys)
                    {
                        key.Id.TryWriteBytes(bytes.AsSpan(offset, 16), bigEndian: true, out _);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset + 16, 8), ToMicroseconds(key.DateTime));
                        offset += KeyLength;
                    }
                    return bytes;
                }

                case GcapLocatorKind.MergedWindows:
                {
                    var bytes = NewLocatorBytes(locator.Windows.Count, WindowLength);
                    var offset = 1;
                    foreach (var window in locator.Windows)
                    {
                        RequireStartNotAfterEnd(window.Earliest, window.Latest);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset, 8), ToMicroseconds(window.Earliest));
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset + 8, 8), ToMicroseconds(window.Latest));
                        offset += WindowLength;
                    }
                    return bytes;
                }

                default:
                    throw new ArgumentException($"The locator kind {(short)locator.Kind} is unknown.", nameof(locator));
            }
        }

        /// <summary>
        /// Returns the locator that a manifest row's LocatorKind and Locator columns hold. Times come back with
        /// <see cref="DateTimeKind.Unspecified"/>, as the adapter's other database times do.
        /// </summary>
        /// <exception cref="FormatException">The kind is unknown, the bytes don't match the kind, the format version
        /// isn't <see cref="FormatVersion"/>, or a time is out of range.</exception>
        public static GcapLocator Decode(GcapLocatorKind kind, byte[]? bytes)
        {
            switch (kind)
            {
                case GcapLocatorKind.None:
                case GcapLocatorKind.Window:
                    if (bytes != null)
                    {
                        throw new FormatException($"A locator of kind {(short)kind} has no bytes, but {bytes.Length} were found.");
                    }
                    return kind == GcapLocatorKind.None ? GcapLocator.None : GcapLocator.Window;

                case GcapLocatorKind.WindowAndDeviceRanges:
                {
                    var count = ReadEntryCount(kind, bytes, DeviceRangeLength);
                    var deviceRanges = new GcapDeviceRange[count];
                    for (var i = 0; i < count; i++)
                    {
                        var entry = bytes.AsSpan(1 + i * DeviceRangeLength, DeviceRangeLength);
                        var deviceRange = new GcapDeviceRange(
                            BinaryPrimitives.ReadInt64LittleEndian(entry),
                            FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(8))),
                            FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(16))));
                        RequireDecodedStartNotAfterEnd(deviceRange.Earliest, deviceRange.Latest);
                        deviceRanges[i] = deviceRange;
                    }
                    return GcapLocator.ForDeviceRanges(deviceRanges);
                }

                case GcapLocatorKind.KeyList:
                {
                    var count = ReadEntryCount(kind, bytes, KeyLength);
                    var keys = new GcapKey[count];
                    for (var i = 0; i < count; i++)
                    {
                        var entry = bytes.AsSpan(1 + i * KeyLength, KeyLength);
                        keys[i] = new GcapKey(
                            new Guid(entry.Slice(0, 16), bigEndian: true),
                            FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(16))));
                    }
                    return GcapLocator.ForKeys(keys);
                }

                case GcapLocatorKind.MergedWindows:
                {
                    var count = ReadEntryCount(kind, bytes, WindowLength);
                    var windows = new GcapKeyWindow[count];
                    for (var i = 0; i < count; i++)
                    {
                        var entry = bytes.AsSpan(1 + i * WindowLength, WindowLength);
                        var window = new GcapKeyWindow(
                            FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(entry)),
                            FromMicroseconds(BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(8))));
                        RequireDecodedStartNotAfterEnd(window.Earliest, window.Latest);
                        windows[i] = window;
                    }
                    return GcapLocator.ForWindows(windows);
                }

                default:
                    throw new FormatException($"The locator kind {(short)kind} is unknown.");
            }
        }

        /// <summary>
        /// Returns <paramref name="value"/> as microseconds since 1970-01-01 00:00:00.
        /// </summary>
        /// <exception cref="ArgumentException">The value isn't a whole microsecond.</exception>
        internal static long ToMicroseconds(DateTime value)
        {
            if (value.Ticks == DateTime.MaxValue.Ticks)
            {
                return maxValueMicroseconds;
            }
            var ticksSinceEpoch = value.Ticks - unixEpochTicks;
            if (ticksSinceEpoch % TimeSpan.TicksPerMicrosecond != 0)
            {
                throw new ArgumentException($"The time {value:O} is not a whole microsecond, so a locator can't hold it exactly. Widen it first.", nameof(value));
            }
            return ticksSinceEpoch / TimeSpan.TicksPerMicrosecond;
        }

        /// <summary>
        /// Returns the time <paramref name="microseconds"/> after 1970-01-01 00:00:00.
        /// </summary>
        /// <exception cref="FormatException">The value is outside the range a <see cref="DateTime"/> can hold.</exception>
        internal static DateTime FromMicroseconds(long microseconds)
        {
            if (microseconds == maxValueMicroseconds)
            {
                return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Unspecified);
            }
            if (microseconds < minMicroseconds || microseconds > maxValueMicroseconds)
            {
                throw new FormatException($"The locator time {microseconds} (microseconds since 1970) is outside the range of a DateTime.");
            }
            return new DateTime(microseconds * TimeSpan.TicksPerMicrosecond + unixEpochTicks, DateTimeKind.Unspecified);
        }

        static byte[] NewLocatorBytes(int entryCount, int entryLength)
        {
            var bytes = new byte[checked(1 + entryCount * entryLength)];
            bytes[0] = FormatVersion;
            return bytes;
        }

        static int ReadEntryCount(GcapLocatorKind kind, byte[]? bytes, int entryLength)
        {
            if (bytes == null || bytes.Length == 0)
            {
                throw new FormatException($"A locator of kind {(short)kind} needs bytes, but none were found.");
            }
            if (bytes[0] != FormatVersion)
            {
                throw new FormatException($"The locator's format version is {bytes[0]}; this version reads only format {FormatVersion}.");
            }
            var payloadLength = bytes.Length - 1;
            if (payloadLength == 0 || payloadLength % entryLength != 0)
            {
                throw new FormatException($"A locator of kind {(short)kind} holds one or more {entryLength}-byte entries after its version byte, but {payloadLength} bytes were found.");
            }
            return payloadLength / entryLength;
        }

        static void RequireStartNotAfterEnd(DateTime start, DateTime end)
        {
            if (start > end)
            {
                throw new ArgumentException($"A locator range can't end ({end:O}) before it starts ({start:O}).");
            }
        }

        static void RequireDecodedStartNotAfterEnd(DateTime start, DateTime end)
        {
            if (start > end)
            {
                throw new FormatException($"A locator range ends ({end:O}) before it starts ({start:O}).");
            }
        }
    }
}
