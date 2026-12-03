using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A first start's plan: a snapshot of each switched-on unpartitioned table and, unless the scope is none, an export of
    /// each switched-on partitioned one from its first period; each in catalog order, under the number the generation's
    /// reservation left in the marker, with the tag a registration gives it but no earlier generation's run counted; the
    /// purge summaries the runs cover; a table switched back on as the generation starts, exported from the key it
    /// skipped; and each table's switch. Then the statement that reads a table's lowest key.
    /// </summary>
    public sealed class FirstStartTests
    {
        // A day that isn't the machine's today, so an empty table's first period shows which clock it read.
        static readonly DateTime Now = new(2026, 3, 9, 15, 45, 0, DateTimeKind.Utc);
        static readonly IReadOnlyList<DateTime> Monthly = Enumerable.Range(0, 24).Select(month => Utc(2025, 1, 1).AddMonths(month)).ToList();
        readonly InMemoryPublisherState state = new();
        readonly InMemorySourceState source = new();
        readonly Dictionary<string, DateTime?> lowestKeys = new(StringComparer.Ordinal);

        public FirstStartTests()
        {
            source.LowestKey = table => lowestKeys.TryGetValue(table.TableName, out var key) ? key : throw new InvalidOperationException($"The test gave {table.TableName} no lowest key.");
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

        static string Service(string tableName) => GcapStreamCatalog.GetByTableName(tableName).ServiceId;

        // The marker as a generation's start reserved it: a number for every table, above the earlier generation's
        // (Devices2's 2) and gcap's.
        async Task<MarkerContent> ReservedAsync()
        {
            var content = GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", 20260309154500, GenerationTokens.Create(), "first publish", Now) with
            {
                Runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) { ["Devices2"] = new MarkerRuns(2, null, null) },
            };
            var gcap = await state.ReadLastRunNumbersAsync(Token);
            return RunNumbers.Reserve(content, gcap, TableDeclarations.All.Select(table => table.TableName).ToList()).Reserved;
        }

        FirstStartPlanner Planner(ExportStart from, params string[] tables) => new(state, state, source, new FirstStartSettings(tables, from), new FakeTimeProvider(new DateTimeOffset(Now)));

        // Each stream's P from a different source: LogRecords2's highest manifest id, 45, above its cursor and an earlier
        // generation's unfinished run, tagged 99, which a first start abandons; StatusData2's batch purged unread, 30;
        // Devices2's cursor, 5; AuditLogs2's nothing, 0.
        async Task SeedStreamsAsync()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            state.SetIssuedIdentity(44);
            state.AddManifestEntry(new ManifestEntry(0, "LogRecords2", Service("LogRecords2"), GcapManifestEntry.BatchEntryKind, null, 10, Now, Now, null, null, Now, Now, GcapLocatorKind.Window, GcapLocatorCodec.Encode(GcapLocator.Window), Now));
            state.AddExportRun(new ExportRunRow("LogRecords2", 3, RunKind.Export, RunReasons.FirstStart, null, 20261001000000, 99, null, null, null, null, null, Utc(2025, 1, 1), null, 1, 0, RunState.Running, Now, null));
            await SetCursorAsync("StatusData2", 12);
            state.AddPurgeSummary("StatusData2", Service("StatusData2"), 13, 30, Utc(2025, 2, 3));
            await SetCursorAsync("Devices2", 5);
            source.PartitionBoundaries["LogRecords2"] = Monthly;
            source.PartitionBoundaries["StatusData2"] = Monthly;
        }

        async Task SetCursorAsync(string tableName, long id)
        {
            var fingerprint = new ManifestFingerprint(id, Now.AddMinutes(-10), Now.AddMinutes(-9), 10);
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(tableName, Service(tableName), fingerprint)], []), Token);
        }

        static IEnumerable<(string Table, RunKind Kind, int Number, long Tag, DateTime? Cutoff, DateTime? NextPeriodStart)> Described(FirstStartPlan plan) =>
            plan.Runs.Select(run => (run.Request.TableName, run.Request.Kind, run.RunNumber, run.PositionTag, run.Request.CutoffFrom, run.Request.NextPeriodStart));

        [Fact]
        public async Task UnderAll_EachSwitchedOnTableGetsItsRun_InCatalogOrder_UnderItsReservedNumber_AndCoversAllItsSummaries()
        {
            await SeedStreamsAsync();
            // Below the first boundary: the rows of PostgreSQL's default partition, or SQL Server's first.
            lowestKeys["LogRecords2"] = Utc(2024, 12, 15, 8, 30);
            lowestKeys["StatusData2"] = Utc(2025, 3, 10, 6);
            lowestKeys["AuditLogs2"] = null;
            var reserved = await ReservedAsync();

            var plan = await Planner(ExportStart.All, "DeviceStatusInfo2", "Devices2", "AuditLogs2", "StatusData2", "LogRecords2").PlanAsync(reserved, Token);

            (string, RunKind, int, long, DateTime?, DateTime?)[] expected =
            [
                ("LogRecords2", RunKind.Export, 4, 45, null, Utc(2024, 12, 15)),
                ("StatusData2", RunKind.Export, 1, 30, null, Utc(2025, 3, 10)),
                // An empty table's first period starts today.
                ("AuditLogs2", RunKind.Export, 1, 0, null, Utc(2026, 3, 9)),
                ("Devices2", RunKind.Snapshot, 3, 5, null, null),
                // A class S table's tag is its run number.
                ("DeviceStatusInfo2", RunKind.Snapshot, 1, 1, null, null),
            ];
            Assert.Equal(expected, Described(plan));
            Assert.All(plan.Runs, run => Assert.Equal((RunReasons.FirstStart, reserved.Generation, (string)null), (run.Request.Reason, run.Generation, run.Request.RequestId)));
            Assert.All(plan.Runs, run => Assert.Equal(reserved.Runs[run.Request.TableName].LastRunNumber, run.RunNumber));
            Assert.Equal(
                [new PurgeCover("LogRecords2", Service("LogRecords2"), null), new PurgeCover("StatusData2", Service("StatusData2"), null), new PurgeCover("AuditLogs2", Service("AuditLogs2"), null), new PurgeCover("Devices2", Service("Devices2"), null)],
                plan.Covers);
            Assert.Equal("its first start registering 2 snapshots and 3 exports", plan.Describe());
        }

        [Fact]
        public async Task FromADate_TheCutoffIsItsMidnight_EachExportStartsInThePartitionHoldingIt_AndCoversTheSummariesFromIt()
        {
            await SeedStreamsAsync();
            // Below the cutoff: the cutoff's partition. Above it: the lowest key's.
            lowestKeys["LogRecords2"] = Utc(2024, 12, 15, 8, 30);
            lowestKeys["StatusData2"] = Utc(2025, 9, 3, 6);
            // No boundaries, as for a table not yet partitioned: the cutoff's day.
            lowestKeys["AuditLogs2"] = null;
            var cutoff = Utc(2025, 6, 15);

            var plan = await Planner(new ExportStart(ExportStartKind.Date, new DateOnly(2025, 6, 15)), "LogRecords2", "StatusData2", "AuditLogs2", "Devices2").PlanAsync(await ReservedAsync(), Token);

            (string, RunKind, int, long, DateTime?, DateTime?)[] expected =
            [
                ("LogRecords2", RunKind.Export, 4, 45, cutoff, Utc(2025, 6, 1)),
                ("StatusData2", RunKind.Export, 1, 30, cutoff, Utc(2025, 9, 1)),
                ("AuditLogs2", RunKind.Export, 1, 0, cutoff, cutoff),
                ("Devices2", RunKind.Snapshot, 3, 5, null, null),
            ];
            Assert.Equal(expected, Described(plan));
            Assert.All(plan.Runs.Where(run => run.Request.CutoffFrom != null), run => Assert.Equal(DateTimeKind.Utc, run.Request.CutoffFrom.Value.Kind));
            // An unpartitioned table is exported whole, so all its summaries are covered.
            Assert.Equal(
                [new PurgeCover("LogRecords2", Service("LogRecords2"), cutoff), new PurgeCover("StatusData2", Service("StatusData2"), cutoff), new PurgeCover("AuditLogs2", Service("AuditLogs2"), cutoff), new PurgeCover("Devices2", Service("Devices2"), null)],
                plan.Covers);
        }

        [Fact]
        public async Task UnderNone_OnlyTheUnpartitionedTablesAreSnapshot_AndAPartitionedOneIsNeitherReadNorCovered()
        {
            await SeedStreamsAsync();
            source.LowestKey = table => throw new InvalidOperationException($"{table.TableName}'s lowest key was read.");

            var plan = await Planner(ExportStart.None, "LogRecords2", "StatusData2", "Devices2", "DeviceStatusInfo2").PlanAsync(await ReservedAsync(), Token);

            Assert.Equal([("Devices2", RunKind.Snapshot, 3, 5L), ("DeviceStatusInfo2", RunKind.Snapshot, 1, 1L)], plan.Runs.Select(run => (run.Request.TableName, run.Request.Kind, run.RunNumber, run.PositionTag)));
            Assert.Equal([new PurgeCover("Devices2", Service("Devices2"), null)], plan.Covers);
            Assert.Equal("its first start registering 2 snapshots and 0 exports", plan.Describe());

            var nothing = await Planner(ExportStart.All).PlanAsync(await ReservedAsync(), Token);
            Assert.Empty(nothing.Runs);
            Assert.Empty(nothing.Covers);
        }

        static DateTime? At(string text) => text == null ? null : DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        // LogRecords2 was switched off, its stream consuming batches unread from 2025-03-20 10:15 or none, and is switched
        // back on as the generation starts: its export reads from that key wherever the scope alone would read less, and
        // its cover follows. StatusData2, switched on before, is off now: no run, and the plan switches its row off.
        [Theory]
        [InlineData("all", true, null, "2024-12-15")]
        [InlineData("2025-06-15", true, "2025-03-20 10:15", "2025-03-01")]
        [InlineData("2025-06-15", false, "2025-06-15", "2025-06-01")]
        [InlineData("2025-02-01", true, "2025-02-01", "2025-02-01")]
        [InlineData("none", true, "2025-03-20 10:15", "2025-03-01")]
        [InlineData("none", false, null, null)]
        public async Task ATableSwitchedBackOnAsTheGenerationStarts_IsExportedFromItsSkippedKey_WhereItsScopeAloneWouldReadLess(string scope, bool skipped, string cutoff, string nextPeriodStart)
        {
            await SeedStreamsAsync();
            lowestKeys["LogRecords2"] = Utc(2024, 12, 15, 8, 30);
            state.SetPublishedTable("LogRecords2", false, skipped ? Utc(2025, 3, 20, 10, 15) : null);
            state.SetPublishedTable("StatusData2", true);
            state.SetPublishedTable("Devices2", true);
            var plan = await Planner(Scope(scope), "LogRecords2", "Devices2").PlanAsync(await ReservedAsync(), Token);

            var runs = new List<(string, RunKind, int, long, DateTime?, DateTime?)>();
            var covers = new List<PurgeCover>();
            if (nextPeriodStart != null)
            {
                runs.Add(("LogRecords2", RunKind.Export, 4, 45, At(cutoff), At(nextPeriodStart)));
                covers.Add(new PurgeCover("LogRecords2", Service("LogRecords2"), At(cutoff)));
            }
            runs.Add(("Devices2", RunKind.Snapshot, 3, 5, null, null));
            covers.Add(new PurgeCover("Devices2", Service("Devices2"), null));
            Assert.Equal(runs, Described(plan));
            Assert.All(plan.Runs, run => Assert.Equal(RunReasons.FirstStart, run.Request.Reason));
            Assert.Equal(covers, plan.Covers);
            Assert.Equal(TableDeclarations.All.Select(table => table.TableName).Order(StringComparer.Ordinal), plan.Switches.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["Devices2", "LogRecords2"], plan.Switches.Where(entry => entry.Value).Select(entry => entry.Key).Order(StringComparer.Ordinal));
        }

        // An earlier generation's unfinished run, which the start abandons: a repair whose source row is gone, or a
        // switch's export, each of which carries rows a stream consumed or wrote unread; or a re-export, which carries
        // none.
        static ExportRunRow Unfinished(string tableName, int number, string reason, DateTime? keyMin, DateTime? nextPeriodStart) => reason switch
        {
            RunReasons.PurgeSummary or RunReasons.WriterGap => new ExportRunRow(tableName, number, RunKind.Repair, reason, null, 20261001000000, reason == RunReasons.WriterGap && nextPeriodStart == null ? 0 : 40, null,
                keyMin, keyMin?.AddDays(1), Now.AddDays(-2), Now.AddDays(-1), nextPeriodStart, null, 1, 0, nextPeriodStart == null ? RunState.Registered : RunState.Running, Now, null),
            _ => new ExportRunRow(tableName, number, RunKind.Export, reason, reason == RunReasons.Reexport ? "r-1" : null, 20261001000000, 40, null, null, null, null, null, nextPeriodStart, null, 1, 0, RunState.Running, Now, null),
        };

        static ExportStart Scope(string scope) => scope switch
        {
            "all" => ExportStart.All,
            "none" => ExportStart.None,
            _ => new ExportStart(ExportStartKind.Date, DateOnly.Parse(scope, CultureInfo.InvariantCulture)),
        };

        // The keys a purge-summary or writer-gap repair, or a switch's export, hadn't read are folded into the table's
        // export, which then reads from them wherever its scope alone would read less: a repair from its lowest key, or
        // from the period it had reached. A re-export's aren't, and under All nothing changes. SeedStreamsAsync's own
        // unfinished first-start run, from 2025-01-01, is never folded.
        [Theory]
        [InlineData(RunReasons.PurgeSummary, "2026-01-05", null, "2026-03-01", "2026-01-05", "2026-01-01", true)]
        [InlineData(RunReasons.PurgeSummary, "2026-01-05", null, "none", "2026-01-05", "2026-01-01", true)]
        [InlineData(RunReasons.WriterGap, "2025-12-01", "2026-01-07", "2026-03-01", "2026-01-07", "2026-01-01", true)]
        [InlineData(RunReasons.SwitchedOn, null, "2025-12-01", "none", "2025-12-01", "2025-12-01", true)]
        [InlineData(RunReasons.Reexport, null, "2025-12-01", "2026-03-01", "2026-03-01", "2026-03-01", false)]
        [InlineData(RunReasons.PurgeSummary, "2026-01-05", null, "all", null, "2024-12-15", false)]
        public async Task AnAbandonedRunsUnreadKeys_AreFoldedIntoItsTablesExport_WhenItCarriesRowsAStreamConsumedOrWroteUnread(string reason, string keyMin, string nextPeriodStart, string scope, string cutoff, string firstPeriod, bool lowered)
        {
            await SeedStreamsAsync();
            lowestKeys["LogRecords2"] = Utc(2024, 12, 15, 8, 30);
            state.AddExportRun(Unfinished("LogRecords2", 5, reason, At(keyMin), At(nextPeriodStart)));

            var plan = await Planner(Scope(scope), "LogRecords2").PlanAsync(await ReservedAsync(), Token);

            var export = Assert.Single(plan.Runs);
            Assert.Equal(("LogRecords2", RunKind.Export, RunReasons.FirstStart, At(cutoff), At(firstPeriod)), (export.Request.TableName, export.Request.Kind, export.Request.Reason, export.Request.CutoffFrom, export.Request.NextPeriodStart));
            Assert.Equal([new PurgeCover("LogRecords2", Service("LogRecords2"), At(cutoff))], plan.Covers);
            Assert.Empty(plan.SkippedKeys);
            var reread = lowered ? $", and reading again from {MarkerContent.FormatTime(At(cutoff).Value)} what 1 unfinished run hadn't read" : string.Empty;
            Assert.Equal($"its first start registering 0 snapshots and 1 exports{reread}", plan.Describe());
        }

        // A table switched off at the start gets no run: the keys its abandoned purge-summary repair hadn't read are
        // kept as its skipped key, for its export once it's switched back on. An unpartitioned table keeps none, and an
        // unfinished first-start run is never folded.
        [Fact]
        public async Task ATableSwitchedOffAtTheStart_KeepsTheKeysItsAbandonedRunsHadntRead_AsItsSkippedKey()
        {
            await SeedStreamsAsync();
            state.AddExportRun(Unfinished("LogRecords2", 5, RunReasons.PurgeSummary, Utc(2026, 1, 5), null));
            state.AddExportRun(Unfinished("Devices2", 4, RunReasons.PurgeSummary, null, null));

            var plan = await Planner(new ExportStart(ExportStartKind.Date, new DateOnly(2026, 3, 1)), "DeviceStatusInfo2").PlanAsync(await ReservedAsync(), Token);

            Assert.Equal(["DeviceStatusInfo2"], plan.Runs.Select(run => run.Request.TableName));
            Assert.Equal([new TableEffect("LogRecords2", Utc(2026, 1, 5))], plan.SkippedKeys);
            Assert.False(plan.Switches["LogRecords2"]);
            Assert.Equal("its first start registering 1 snapshots and 0 exports", plan.Describe());
        }

        [Fact]
        public async Task AMarkerWithoutASwitchedOnTablesNumber_FailsThePlan_AndAnUnknownTableTheSettings()
        {
            var reserved = await ReservedAsync();
            var runs = new Dictionary<string, MarkerRuns>(reserved.Runs, StringComparer.Ordinal);
            runs.Remove("DeviceStatusInfo2");
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Planner(ExportStart.None, "Devices2", "DeviceStatusInfo2").PlanAsync(reserved with { Runs = runs }, Token));
            Assert.Contains("holds no run number for DeviceStatusInfo2", failure.Message);

            Assert.Contains("logrecords2 isn't a published table", Assert.Throws<ArgumentException>(() => Planner(ExportStart.All, "logrecords2")).Message);
        }

        [Fact]
        public async Task AFailedLowestKeyRead_FailsThePlan_WithItsOwnException()
        {
            await SeedStreamsAsync();
            var reserved = await ReservedAsync();
            var timeout = new TimeoutException("The read timed out.");
            source.LowestKey = table => table.TableName == "AuditLogs2" ? throw timeout : (DateTime?)null;

            Assert.Same(timeout, await Assert.ThrowsAsync<TimeoutException>(() => Planner(ExportStart.All, "LogRecords2", "AuditLogs2").PlanAsync(reserved, Token)));
        }

        [Fact]
        public void TheLowestKeysStatement_ReadsThePartitionKey_OfProcessedRowsOnlyForALocationTable()
        {
            Assert.Equal("SELECT MIN(\"DateTime\") FROM public.\"AuditLogs2\";", SourceStateReader.LowestKeyText(TableDeclarations.AuditLogs2, DataAccessProviderType.PostgreSQL));
            Assert.Equal("SELECT MIN([DateTime]) FROM [dbo].[AuditLogs2];", SourceStateReader.LowestKeyText(TableDeclarations.AuditLogs2, DataAccessProviderType.SQLServer));
            Assert.Equal("SELECT MIN(\"DateTime\") FROM public.\"StatusDataLocations2\" WHERE \"LongLatProcessed\" = true;", SourceStateReader.LowestKeyText(TableDeclarations.StatusDataLocations2, DataAccessProviderType.PostgreSQL));
            Assert.Equal("SELECT MIN([DateTime]) FROM [dbo].[FaultDataLocations2] WHERE [LongLatProcessed] = 1;", SourceStateReader.LowestKeyText(TableDeclarations.FaultDataLocations2, DataAccessProviderType.SQLServer));
            var devices = TableDeclarations.All.Single(table => table.TableName == "Devices2");
            Assert.Contains("isn't partitioned", Assert.Throws<ArgumentException>(() => SourceStateReader.LowestKeyText(devices, DataAccessProviderType.PostgreSQL)).Message);
        }
    }
}
