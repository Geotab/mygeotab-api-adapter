using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The streams the factory's cycle builds: the switched-on tables', in catalog order, each with its table's target size
    /// and its delay beyond the cadence; and those it consumes unread, the switched-off tables', in catalog order, never
    /// one stream in both. And what its runs take: the switched-on tables' target sizes, a budget of one cadence at the
    /// rate, and the export window. And the snapshot intervals: the switched-on class S tables' own, and the switched-on
    /// class R tables' once the reference interval is set.
    /// </summary>
    public sealed class PublishCycleFactoryTests
    {
        static PublisherSettings Settings(params (string Key, string Value)[] changes)
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "publisher-factory-tests"));
            var values = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = "PostgreSQL",
                ["DatabaseSettings:DatabaseConnectionString"] = "Host=db.example;Database=geotabadapterdb;Username=publisher;Password=Secret-Value-7",
                ["PublisherSettings:Destination:Type"] = "Local",
                ["PublisherSettings:Destination:Local:RootPath"] = Path.Combine(root, "out"),
            };
            foreach (var (key, value) in changes)
            {
                values[key] = value;
            }
            return PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), Path.Combine(root, "bin"));
        }

        [Fact]
        public void ByDefault_TheCycleBuildsEveryStream_AtTheTargetAndTheCadence()
        {
            var streams = PublishCycleFactory.GetStreams(Settings());
            Assert.Equal(24, streams.Count);
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName), streams.Select(stream => stream.Stream.TableName));
            Assert.All(streams, stream => Assert.Equal((stream.Stream.TableName, 128L * 1024 * 1024, TimeSpan.Zero), (stream.Table.TableName, stream.TargetBytes, stream.ExtraDelay)));
        }

        [Fact]
        public void ASwitchedOffTableIsLeftOut_AndATablesOverridesSetItsTargetAndItsWait()
        {
            var streams = PublishCycleFactory.GetStreams(Settings(
                ("PublisherSettings:Tables:StatusData2", "false"),
                ("PublisherSettings:Files:MaxFileDelaySeconds", "120"),
                ("PublisherSettings:Files:TableOverrides:FaultData2:MaxFileDelaySeconds", "300"),
                ("PublisherSettings:Files:TableOverrides:FaultData2:TargetFileSizeMB", "16")));
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName).Where(table => table != "StatusData2"), streams.Select(stream => stream.Stream.TableName));
            var faultData = streams.Single(stream => stream.Stream.TableName == "FaultData2");
            Assert.Equal((16L * 1024 * 1024, TimeSpan.FromSeconds(180)), (faultData.TargetBytes, faultData.ExtraDelay));
            Assert.All(streams.Where(stream => stream != faultData), stream => Assert.Equal(TimeSpan.Zero, stream.ExtraDelay));
        }

        [Fact]
        public void TheStreamsConsumedUnread_AreTheSwitchedOffTables_InCatalogOrder_AndNoneByDefault()
        {
            Assert.Empty(PublishCycleFactory.GetSkippedStreams(Settings()));

            var settings = Settings(("PublisherSettings:Tables:StatusData2", "false"), ("PublisherSettings:Tables:Devices2", "false"), ("PublisherSettings:Tables:LogRecords2", "false"));
            var skipped = PublishCycleFactory.GetSkippedStreams(settings).Select(stream => stream.TableName).ToList();
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName).Where(table => table is "StatusData2" or "Devices2" or "LogRecords2"), skipped);
            // Every stream is either built or consumed unread, never both.
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName).Order(StringComparer.Ordinal), PublishCycleFactory.GetStreams(settings).Select(stream => stream.Stream.TableName).Concat(skipped).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void TheRuns_TakeTheSwitchedOnTablesTargets_ABudgetOfOneCadenceAtTheRate_AndTheExportWindow()
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));
            var defaults = PublishCycleFactory.GetRunSettings(Settings(), clock);
            Assert.Equal(TableDeclarations.All.Select(table => table.TableName).Order(StringComparer.Ordinal), defaults.TargetBytes.Keys.Order(StringComparer.Ordinal));
            Assert.All(defaults.TargetBytes.Values, target => Assert.Equal(128L * 1024 * 1024, target));
            Assert.Equal(10_000L * 60, defaults.Budget.Available);
            // No window by default: open at any time.
            Assert.False(defaults.Window.Enabled);
            Assert.All(new[] { 0, 1, 12, 23 }, hour => Assert.True(defaults.Window.IsOpen(new DateTime(2026, 10, 14, hour, 30, 0, DateTimeKind.Utc))));

            var settings = PublishCycleFactory.GetRunSettings(Settings(
                ("PublisherSettings:Tables:DiagnosticIds2", "false"),
                ("PublisherSettings:Files:MaxFileDelaySeconds", "120"),
                ("PublisherSettings:Files:TableOverrides:LogRecords2:TargetFileSizeMB", "16"),
                ("PublisherSettings:Runs:MaxRowsPerSecond", "25"),
                ("PublisherSettings:InitialExport:EnableWindow", "true"),
                ("PublisherSettings:InitialExport:WindowStartTimeUTC", "2020-06-23T22:30:00Z"),
                ("PublisherSettings:InitialExport:WindowMaxMinutes", "120")), clock);
            Assert.DoesNotContain("DiagnosticIds2", settings.TargetBytes.Keys);
            Assert.Equal((16L * 1024 * 1024, 128L * 1024 * 1024), (settings.TargetBytes["LogRecords2"], settings.TargetBytes["StatusData2"]));
            Assert.Equal(25L * 120, settings.Budget.Available);
            // 22:30 to 00:30 UTC.
            DateTime At(int day, int hour, int minute) => new(2026, 10, day, hour, minute, 0, DateTimeKind.Utc);
            Assert.Equal((true, false, true, true, false), (settings.Window.Enabled, settings.Window.IsOpen(At(14, 22, 29)), settings.Window.IsOpen(At(14, 22, 30)), settings.Window.IsOpen(At(15, 0, 29)), settings.Window.IsOpen(At(15, 0, 30))));
        }

        [Fact]
        public void TheIntervals_AreTheSwitchedOnClassSTablesOwn_AndTheReferenceTablesOnceTheirsIsSet()
        {
            static IEnumerable<(string, TimeSpan)> Ordered(IEnumerable<(string Table, TimeSpan Interval)> intervals) => intervals.OrderBy(entry => entry.Table, StringComparer.Ordinal);

            var defaults = PublishCycleFactory.GetSnapshotIntervals(Settings());
            Assert.Equal(
                Ordered([("DeviceStatusInfo2", TimeSpan.FromHours(1)), ("DutyStatusAvailabilities2", TimeSpan.FromHours(1)), ("DiagnosticIds2", TimeSpan.FromDays(1)), ("DefectSeverities2", TimeSpan.FromDays(7)), ("RepairStatuses2", TimeSpan.FromDays(7))]),
                Ordered(defaults.Select(entry => (entry.Key, entry.Value))));

            var set = PublishCycleFactory.GetSnapshotIntervals(Settings(
                ("PublisherSettings:Tables:DefectSeverities2", "false"),
                ("PublisherSettings:Tables:Zones2", "false"),
                ("PublisherSettings:Snapshots:IntervalMinutes:DiagnosticIds2", "5"),
                ("PublisherSettings:Snapshots:ReferenceSnapshotIntervalMinutes", "30")));
            var halfHour = TimeSpan.FromMinutes(30);
            Assert.Equal(
                Ordered([("Devices2", halfHour), ("Diagnostics2", halfHour), ("Groups2", halfHour), ("Rules2", halfHour), ("Users2", halfHour), ("ZoneTypes2", halfHour),
                    ("DeviceStatusInfo2", TimeSpan.FromHours(1)), ("DutyStatusAvailabilities2", TimeSpan.FromHours(1)), ("DiagnosticIds2", TimeSpan.FromMinutes(5)), ("RepairStatuses2", TimeSpan.FromDays(7))]),
                Ordered(set.Select(entry => (entry.Key, entry.Value))));
        }
    }
}
