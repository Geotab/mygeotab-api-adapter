using MyGeotabAPIAdapter.Database;
using System;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapLocatorCodec"/>. The adapter writes locators and the Cloud Analytics Publisher reads
    /// them, so the bytes are a persisted format: each kind must round-trip exactly, the golden tests pin the layout, and
    /// anything the format can't represent, or bytes it didn't write, must be refused rather than read as something else.
    /// </summary>
    public class GcapLocatorCodecTests
    {
        static readonly DateTime Time = new(2026, 10, 13, 12, 34, 56, DateTimeKind.Utc);
        static readonly DateTime BeforeEpoch = new(1969, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc);

        [Fact]
        public void Encode_NoneAndWindow_HaveNoBytes()
        {
            Assert.Null(GcapLocatorCodec.Encode(GcapLocator.None));
            Assert.Null(GcapLocatorCodec.Encode(GcapLocator.Window));
        }

        [Theory]
        [InlineData(GcapLocatorKind.None)]
        [InlineData(GcapLocatorKind.Window)]
        public void Decode_NoneAndWindowWithoutBytes_ReturnsThatKind(GcapLocatorKind kind)
        {
            Assert.Equal(kind, GcapLocatorCodec.Decode(kind, null).Kind);
        }

        [Fact]
        public void DeviceRanges_RoundTripExactly_IncludingTheExtremes()
        {
            var deviceRanges = new[]
            {
                new GcapDeviceRange(long.MinValue, DateTime.MinValue, BeforeEpoch),
                new GcapDeviceRange(0, DateTime.UnixEpoch, DateTime.UnixEpoch),
                new GcapDeviceRange(42, Time, Time.AddTicks(10)),
                new GcapDeviceRange(long.MaxValue, Time, DateTime.MaxValue),
            };

            var decoded = RoundTrip(GcapLocator.ForDeviceRanges(deviceRanges));

            Assert.Equal(GcapLocatorKind.WindowAndDeviceRanges, decoded.Kind);
            Assert.Equal(deviceRanges, decoded.DeviceRanges);
        }

        [Fact]
        public void Keys_RoundTripExactly()
        {
            var keys = new[]
            {
                new GcapKey(Guid.Empty, DateTime.MinValue),
                new GcapKey(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), BeforeEpoch),
                new GcapKey(Guid.NewGuid(), Time),
                new GcapKey(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), DateTime.MaxValue),
            };

            var decoded = RoundTrip(GcapLocator.ForKeys(keys));

            Assert.Equal(GcapLocatorKind.KeyList, decoded.Kind);
            Assert.Equal(keys, decoded.Keys);
        }

        [Fact]
        public void Windows_RoundTripExactly()
        {
            var windows = new[]
            {
                new GcapKeyWindow(DateTime.MinValue, BeforeEpoch),
                new GcapKeyWindow(Time, Time.AddHours(1)),
                new GcapKeyWindow(Time.AddDays(1), DateTime.MaxValue),
            };

            var decoded = RoundTrip(GcapLocator.ForWindows(windows));

            Assert.Equal(GcapLocatorKind.MergedWindows, decoded.Kind);
            Assert.Equal(windows, decoded.Windows);
        }

        [Fact]
        public void EachKind_AtItsCap_RoundTripsWithTheDocumentedLength()
        {
            var deviceRanges = Enumerable.Range(0, GcapLocatorChooser.MaxDeviceRanges).Select(i => new GcapDeviceRange(i, Time.AddMinutes(i), Time.AddMinutes(i + 1))).ToArray();
            var keys = Enumerable.Range(0, GcapLocatorChooser.MaxKeys).Select(i => new GcapKey(Guid.NewGuid(), Time.AddSeconds(i))).ToArray();
            var windows = Enumerable.Range(0, GcapLocatorChooser.MaxWindows).Select(i => new GcapKeyWindow(Time.AddHours(2 * i), Time.AddHours(2 * i + 1))).ToArray();

            var deviceRangeBytes = GcapLocatorCodec.Encode(GcapLocator.ForDeviceRanges(deviceRanges));
            var keyBytes = GcapLocatorCodec.Encode(GcapLocator.ForKeys(keys));
            var windowBytes = GcapLocatorCodec.Encode(GcapLocator.ForWindows(windows));

            Assert.Equal(6_145, deviceRangeBytes.Length);
            Assert.Equal(24_001, keyBytes.Length);
            Assert.Equal(4_097, windowBytes.Length);
            Assert.Equal(deviceRanges, GcapLocatorCodec.Decode(GcapLocatorKind.WindowAndDeviceRanges, deviceRangeBytes).DeviceRanges);
            Assert.Equal(keys, GcapLocatorCodec.Decode(GcapLocatorKind.KeyList, keyBytes).Keys);
            Assert.Equal(windows, GcapLocatorCodec.Decode(GcapLocatorKind.MergedWindows, windowBytes).Windows);
        }

        [Fact]
        public void Encode_DeviceRange_MatchesTheGoldenLayout()
        {
            // Version 1; DeviceId 258 (0x0102); 1 and 2 microseconds after the epoch; all little-endian.
            var locator = GcapLocator.ForDeviceRanges(new[] { new GcapDeviceRange(258, DateTime.UnixEpoch.AddTicks(10), DateTime.UnixEpoch.AddTicks(20)) });

            var expected = new byte[] { 1, 2, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0 };
            Assert.Equal(expected, GcapLocatorCodec.Encode(locator));
        }

        [Fact]
        public void Encode_Key_WritesTheUuidInRfc4122ByteOrder()
        {
            // RFC 4122 order: the bytes read as the uuid is written, so any language reads it the same way. .NET's own
            // ToByteArray() would swap the first three groups.
            var locator = GcapLocator.ForKeys(new[] { new GcapKey(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), DateTime.UnixEpoch.AddTicks(-10)) });

            var expected = new byte[] { 1, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff };
            Assert.Equal(expected, GcapLocatorCodec.Encode(locator));
        }

        [Fact]
        public void Encode_Window_MatchesTheGoldenLayout()
        {
            var locator = GcapLocator.ForWindows(new[] { new GcapKeyWindow(DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1)) });

            var expected = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0x42, 0x0f, 0, 0, 0, 0, 0 };
            Assert.Equal(expected, GcapLocatorCodec.Encode(locator));
        }

        [Fact]
        public void MicrosecondConversion_AtTheEnds_IsExact()
        {
            Assert.Equal(-62_135_596_800_000_000, GcapLocatorCodec.ToMicroseconds(DateTime.MinValue));
            Assert.Equal(253_402_300_800_000_000, GcapLocatorCodec.ToMicroseconds(DateTime.MaxValue));
            Assert.Equal(DateTime.MinValue, GcapLocatorCodec.FromMicroseconds(-62_135_596_800_000_000));
            Assert.Equal(DateTime.MaxValue, GcapLocatorCodec.FromMicroseconds(253_402_300_800_000_000));
            Assert.Equal(DateTime.MaxValue.AddTicks(-9), GcapLocatorCodec.FromMicroseconds(253_402_300_799_999_999));
        }

        [Fact]
        public void Decode_ReturnsUnspecifiedTimes()
        {
            var bytes = GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(Time, DateTime.MaxValue) }));

            var window = Assert.Single(GcapLocatorCodec.Decode(GcapLocatorKind.MergedWindows, bytes).Windows);

            Assert.Equal(DateTimeKind.Unspecified, window.Earliest.Kind);
            Assert.Equal(DateTimeKind.Unspecified, window.Latest.Kind);
        }

        [Fact]
        public void Encode_ATimeThatIsNotAWholeMicrosecond_IsRefused()
        {
            var seventhDigit = Time.AddTicks(1);

            Assert.Throws<ArgumentException>(() => GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(Time, seventhDigit) })));
            Assert.Throws<ArgumentException>(() => GcapLocatorCodec.Encode(GcapLocator.ForKeys(new[] { new GcapKey(Guid.NewGuid(), seventhDigit) })));
            Assert.Throws<ArgumentException>(() => GcapLocatorCodec.Encode(GcapLocator.ForDeviceRanges(new[] { new GcapDeviceRange(1, seventhDigit, Time.AddSeconds(1)) })));
        }

        [Fact]
        public void Encode_ARangeThatEndsBeforeItStarts_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(Time, Time.AddTicks(-10)) })));
            Assert.Throws<ArgumentException>(() => GcapLocatorCodec.Encode(GcapLocator.ForDeviceRanges(new[] { new GcapDeviceRange(1, Time, Time.AddTicks(-10)) })));
        }

        [Fact]
        public void Locator_WithNoEntries_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => GcapLocator.ForDeviceRanges(Array.Empty<GcapDeviceRange>()));
            Assert.Throws<ArgumentException>(() => GcapLocator.ForKeys(Array.Empty<GcapKey>()));
            Assert.Throws<ArgumentException>(() => GcapLocator.ForWindows(Array.Empty<GcapKeyWindow>()));
        }

        [Theory]
        [InlineData(GcapLocatorKind.None)]
        [InlineData(GcapLocatorKind.Window)]
        public void Decode_NoneOrWindowWithBytes_IsRefused(GcapLocatorKind kind)
        {
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, new byte[] { 1 }));
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, Array.Empty<byte>()));
        }

        [Theory]
        [InlineData(GcapLocatorKind.WindowAndDeviceRanges)]
        [InlineData(GcapLocatorKind.KeyList)]
        [InlineData(GcapLocatorKind.MergedWindows)]
        public void Decode_AKindThatNeedsBytesWithoutThem_IsRefused(GcapLocatorKind kind)
        {
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, null));
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, Array.Empty<byte>()));
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, new byte[] { 1 }));
        }

        [Theory]
        [InlineData(GcapLocatorKind.WindowAndDeviceRanges, 24)]
        [InlineData(GcapLocatorKind.KeyList, 24)]
        [InlineData(GcapLocatorKind.MergedWindows, 16)]
        public void Decode_ALengthThatIsNotWholeEntries_IsRefused(GcapLocatorKind kind, int entryLength)
        {
            foreach (var payloadLength in new[] { entryLength - 1, entryLength + 1, 2 * entryLength - 8 })
            {
                var bytes = new byte[1 + payloadLength];
                bytes[0] = GcapLocatorCodec.FormatVersion;
                Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(kind, bytes));
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(255)]
        public void Decode_AnUnknownFormatVersion_IsRefused(byte version)
        {
            var bytes = GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(Time, Time) }));
            bytes[0] = version;

            var exception = Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(GcapLocatorKind.MergedWindows, bytes));
            Assert.Contains($"format version is {version}", exception.Message);
        }

        [Fact]
        public void Decode_AnUnknownKind_IsRefused()
        {
            var bytes = GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(Time, Time) }));

            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode((GcapLocatorKind)5, bytes));
            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode((GcapLocatorKind)(-1), null));
        }

        [Theory]
        [InlineData(long.MaxValue)]
        [InlineData(253_402_300_800_000_001)]
        [InlineData(-62_135_596_800_000_001)]
        [InlineData(long.MinValue)]
        public void Decode_ATimeOutsideTheRangeOfADateTime_IsRefused(long microseconds)
        {
            var bytes = new byte[17];
            bytes[0] = GcapLocatorCodec.FormatVersion;
            BitConverter.TryWriteBytes(bytes.AsSpan(1, 8), microseconds);
            BitConverter.TryWriteBytes(bytes.AsSpan(9, 8), microseconds);

            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(GcapLocatorKind.MergedWindows, bytes));
        }

        [Fact]
        public void Decode_ARangeThatEndsBeforeItStarts_IsRefused()
        {
            var bytes = GcapLocatorCodec.Encode(GcapLocator.ForWindows(new[] { new GcapKeyWindow(DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1)) }));
            (bytes[1], bytes[9]) = (bytes[9], bytes[1]);
            (bytes[2], bytes[10]) = (bytes[10], bytes[2]);
            (bytes[3], bytes[11]) = (bytes[11], bytes[3]);

            Assert.Throws<FormatException>(() => GcapLocatorCodec.Decode(GcapLocatorKind.MergedWindows, bytes));
        }

        static GcapLocator RoundTrip(GcapLocator locator)
        {
            return GcapLocatorCodec.Decode(locator.Kind, GcapLocatorCodec.Encode(locator));
        }
    }
}
