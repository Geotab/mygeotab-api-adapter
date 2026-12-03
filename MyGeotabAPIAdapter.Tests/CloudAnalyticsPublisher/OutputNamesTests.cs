using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Globalization;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The destination's names and paths: each kind's name as the design writes it, the padding as minimum widths, only
    /// letters, digits, '_', '-' and '.', the date folder from the UTC date the name was recorded, whatever the time or
    /// offset, the same names and folders under cultures with other calendars, and every out-of-range input refused.
    /// </summary>
    public class OutputNamesTests
    {
        const long Generation = 20261009130500;
        const string Token = "3f9a1c0e7b2d";

        static bool IsOutputName(string name) => name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

        [Fact]
        public void EachKindsName_IsDerivedFromWhatTheFileHolds()
        {
            Assert.Equal("LogRecords2_20261009130500_3f9a1c0e7b2d_stream_0000000000000123456-0000000000000123999_000001.parquet", OutputNames.StreamFile("LogRecords2", Generation, Token, 123456, 123999, 1));
            Assert.Equal("StatusData2_20261009130500_3f9a1c0e7b2d_export_000007_20250301_000012.parquet", OutputNames.ExportFile("StatusData2", Generation, Token, 7, new DateOnly(2025, 3, 1), 12));
            Assert.Equal("DeviceStatusInfo2_20261009130500_3f9a1c0e7b2d_snapshot_000042_000001.parquet", OutputNames.SnapshotFile("DeviceStatusInfo2", Generation, Token, 42, 1));
            Assert.Equal("Trips2_20261009130500_3f9a1c0e7b2d_repair_000003_000002.parquet", OutputNames.RepairFile("Trips2", Generation, Token, 3, 2));
            Assert.Equal("publication_log_20261009130500_3f9a1c0e7b2d_0000000000000000057.parquet", OutputNames.LogFile(Generation, Token, 57));
        }

        [Fact]
        public void Padding_IsAMinimumWidth_SoWiderNumbersStillMakeUniqueNames()
        {
            Assert.Equal("Zones2_20261009130500_3f9a1c0e7b2d_stream_0000000000000000001-9223372036854775807_1000000.parquet", OutputNames.StreamFile("Zones2", Generation, Token, 1, long.MaxValue, 1_000_000));
            Assert.Equal("AuditLogs2_1_3f9a1c0e7b2d_export_2147483647_00010101_000001.parquet", OutputNames.ExportFile("AuditLogs2", 1, Token, int.MaxValue, DateOnly.MinValue, 1));
            Assert.NotEqual(OutputNames.StreamFile("Zones2", Generation, Token, 1, 2, 999_999), OutputNames.StreamFile("Zones2", Generation, Token, 1, 2, 1_000_000));
        }

        [Fact]
        public void Names_UseOnlyLettersDigitsUnderscoresHyphensAndDots_AndTheTokenKeepsIncarnationsApart()
        {
            var names = new[]
            {
                OutputNames.StreamFile("LogRecords2", Generation, Token, 1, 9, 1),
                OutputNames.ExportFile("LogRecords2", Generation, Token, 1, new DateOnly(2026, 1, 1), 1),
                OutputNames.SnapshotFile("RepairStatuses2", Generation, Token, 1, 1),
                OutputNames.RepairFile("LogRecords2", Generation, Token, 1, 1),
                OutputNames.LogFile(Generation, Token, 1),
            };
            Assert.All(names, name => Assert.True(IsOutputName(name), name));
            Assert.NotEqual(OutputNames.StreamFile("LogRecords2", Generation, Token, 1, 9, 1), OutputNames.StreamFile("LogRecords2", Generation, "000000000001", 1, 9, 1));
        }

        [Fact]
        public void Paths_AreTheTableOrLogFolder_ThenTheRecordedDate_ThenTheName()
        {
            var name = OutputNames.StreamFile("LogRecords2", Generation, Token, 1, 9, 1);
            Assert.Equal($"LogRecords2/2026/10/09/{name}", OutputNames.DataFilePath("LogRecords2", new DateOnly(2026, 10, 9), name));
            var log = OutputNames.LogFile(Generation, Token, 1);
            Assert.Equal($"publication_log/2026/01/02/{log}", OutputNames.LogFilePath(new DateOnly(2026, 1, 2), log));
            Assert.Equal("0001/01/01", OutputNames.DateFolder(DateOnly.MinValue));
            Assert.Equal("9999/12/31", OutputNames.DateFolder(DateOnly.MaxValue));
        }

        [Fact]
        public void TheFolder_IsTheUtcDateTheNameWasRecordedOn_WhateverTheTimeOrOffset()
        {
            Assert.Equal(new DateOnly(2026, 10, 9), OutputNames.RecordedDate(new DateTimeOffset(2026, 10, 9, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_999)));
            Assert.Equal(new DateOnly(2026, 10, 10), OutputNames.RecordedDate(new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero)));
            // 01:00 at UTC+2 is 23:00 UTC the day before.
            Assert.Equal(new DateOnly(2026, 10, 9), OutputNames.RecordedDate(new DateTimeOffset(2026, 10, 10, 1, 0, 0, TimeSpan.FromHours(2))));
            // 20:00 at UTC-5 is 01:00 UTC the day after.
            Assert.Equal(new DateOnly(2026, 10, 10), OutputNames.RecordedDate(new DateTimeOffset(2026, 10, 9, 20, 0, 0, TimeSpan.FromHours(-5))));
        }

        [Theory]
        [InlineData("th-TH")]
        [InlineData("ar-SA")]
        [InlineData("fa-IR")]
        [InlineData("ja-JP")]
        public void NamesAndFolders_DontChangeWithTheCulturesCalendarOrDigits(string cultureName)
        {
            static string[] All() =>
            [
                OutputNames.StreamFile("LogRecords2", Generation, Token, 123456, 123999, 1),
                OutputNames.ExportFile("StatusData2", Generation, Token, 7, new DateOnly(2025, 3, 1), 12),
                OutputNames.SnapshotFile("DeviceStatusInfo2", Generation, Token, 42, 1),
                OutputNames.RepairFile("Trips2", Generation, Token, 3, 2),
                OutputNames.LogFile(Generation, Token, 57),
                OutputNames.DateFolder(new DateOnly(2026, 10, 9)),
            ];
            var invariant = All();
            var original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(cultureName);
                Assert.Equal(invariant, All());
                Assert.Equal("2026/10/09", OutputNames.DateFolder(new DateOnly(2026, 10, 9)));
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        public static TheoryData<Func<string>> OutOfRange => new()
        {
            () => OutputNames.StreamFile("LogRecords2", Generation, Token, 0, 9, 1),
            () => OutputNames.StreamFile("LogRecords2", Generation, Token, 10, 9, 1),
            () => OutputNames.StreamFile("LogRecords2", Generation, Token, 1, 9, 0),
            () => OutputNames.StreamFile("LogRecords2", 0, Token, 1, 9, 1),
            () => OutputNames.StreamFile("LogRecords2", Generation, "3F9A1C0E7B2D", 1, 9, 1),
            () => OutputNames.StreamFile("Log_Records2", Generation, Token, 1, 9, 1),
            () => OutputNames.StreamFile("2LogRecords", Generation, Token, 1, 9, 1),
            () => OutputNames.StreamFile("", Generation, Token, 1, 9, 1),
            () => OutputNames.ExportFile("LogRecords2", Generation, Token, 0, new DateOnly(2026, 1, 1), 1),
            () => OutputNames.ExportFile("LogRecords2", Generation, Token, 1, new DateOnly(2026, 1, 1), 0),
            () => OutputNames.SnapshotFile("RepairStatuses2", Generation, Token, 1, 0),
            () => OutputNames.RepairFile("LogRecords2", Generation, Token, 0, 1),
            () => OutputNames.LogFile(Generation, Token, 0),
            () => OutputNames.DataFilePath("LogRecords2", new DateOnly(2026, 1, 1), "../escape.parquet"),
            () => OutputNames.DataFilePath("LogRecords2", new DateOnly(2026, 1, 1), "name.csv"),
            () => OutputNames.DataFilePath("Log/Records2", new DateOnly(2026, 1, 1), "name.parquet"),
            () => OutputNames.LogFilePath(new DateOnly(2026, 1, 1), "a b.parquet"),
        };

        [Theory]
        [MemberData(nameof(OutOfRange))]
        public void EveryOutOfRangeInput_IsRefused(Func<string> name)
        {
            Assert.ThrowsAny<ArgumentException>(() => name());
        }
    }
}
