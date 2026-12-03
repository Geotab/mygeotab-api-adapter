using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up step 12's table switches, on recorded states: a table switched off has its unfinished runs abandoned, the
    /// lowest key its exports and repairs hadn't read kept as its skipped key, and its row disabled; a table switched back
    /// on gets a run under the current generation, within the scope and its skipped key, its key cleared and its row
    /// enabled; every switch goes in one registration; nothing is written when nothing changed. A crash after the
    /// reservation leaves the switch, which the next start makes under a new number, and a refusal switches nothing.
    /// </summary>
    public sealed class TableSwitchesTests : IDisposable
    {
        static readonly DateTime Now = new(2026, 10, 23, 9, 30, 0, DateTimeKind.Utc);
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2026, 8, 1), Utc(2026, 9, 1), Utc(2026, 10, 1)];
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-table-switches-tests", Guid.NewGuid().ToString("N"));
        readonly FakeTimeProvider clock = new(new DateTimeOffset(Now));
        readonly InMemoryPublisherState state = new();
        readonly InMemorySourceState source = new();
        readonly MarkerStore markers;
        TestCycleFaults faults = new();

        public TableSwitchesTests()
        {
            state.Clock = clock;
            markers = new MarkerStore(new LocalDestination(root, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System), "5.3.0.0", TimeProvider.System);
            source.PartitionBoundaries["StatusData2"] = Boundaries;
            source.PartitionBoundaries["LogRecords2"] = Boundaries;
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

        // Every table on, but those named.
        static Dictionary<string, bool> AllOnBut(params string[] off) => TableDeclarations.All.ToDictionary(table => table.TableName, table => off.Contains(table.TableName) == false, StringComparer.Ordinal);

        TableSwitches Switches(IReadOnlyDictionary<string, bool> switches, ExportStart scope = null) =>
            new(state, new RunRegistrar(state, state, markers, faults), new FirstStartPlanner(state, state, source, new FirstStartSettings(switches.Where(entry => entry.Value).Select(entry => entry.Key).ToList(), scope ?? ExportStart.None), clock), switches, faults);

        // The rows as the switches last applied, StatusData2's stream consumed through 40.
        async Task<MarkerRead> StartedAsync(IReadOnlyDictionary<string, bool> applied)
        {
            await state.EnsurePublishedTablesAsync(applied, Token);
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            var stream = GcapStreamCatalog.GetByTableName("StatusData2");
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, new ManifestFingerprint(40, Now.AddMinutes(-10), Now.AddMinutes(-9), 10))], []), Token);
            return await markers.CreateAsync(GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", 20261023093000, GenerationTokens.Create(), "first publish", Now), Token);
        }

        static ExportRunRow Run(string table, int number, RunKind kind, string reason, DateTime? nextPeriodStart = null, DateTime? keyMin = null, DateTime? keyMax = null, RunState runState = RunState.Registered) =>
            new(table, number, kind, reason, null, 20261023093000, reason == RunReasons.WriterGap ? 0 : 9, null, keyMin, keyMax, kind == RunKind.Repair ? Utc(2026, 8, 20) : null, null, nextPeriodStart, null, 1, 0, runState, Now.AddDays(-1), runState is RunState.Done or RunState.Abandoned ? Now.AddHours(-1) : null);

        [Fact]
        public async Task WithNothingSwitched_TheMarkerIsLeftAsItWas_AndNothingIsWritten()
        {
            var switches = AllOnBut("StatusData2");
            var marker = await StartedAsync(switches);
            state.AddExportRun(Run("LogRecords2", 1, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 9, 1)));

            Assert.Same(marker, await Switches(switches).ApplyAsync(marker, Token));

            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(faults.Points);
            Assert.DoesNotContain(nameof(IPublisherStateStore.RegisterRunsAsync), state.Calls);
            Assert.Equal(RunState.Registered, state.ExportRuns.Single().State);
        }

        // StatusData2's unfinished runs: an export at September's period; a purge repair from August 15; a repair past
        // its first slice, at August 20, from August 10; an open writer-gap repair from August 12. Its done and abandoned
        // runs stay as they were, and so does another table's.
        [Theory]
        [InlineData(null, 12)]
        [InlineData(1, 1)]
        [InlineData(15, 12)]
        public async Task ATableSwitchedOff_HasItsUnfinishedRunsAbandoned_TheLowestKeyTheyHadntReadKept_AndItsRowDisabled(int? keptDay, int expectedDay)
        {
            var marker = await StartedAsync(AllOnBut());
            state.SetPublishedTable("StatusData2", true, keptDay is int day ? Utc(2026, 8, day) : null);
            state.AddExportRun(Run("StatusData2", 1, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 9, 1), runState: RunState.Running));
            state.AddExportRun(Run("StatusData2", 2, RunKind.Repair, RunReasons.PurgeSummary, keyMin: Utc(2026, 8, 15), keyMax: Utc(2026, 8, 16)));
            state.AddExportRun(Run("StatusData2", 3, RunKind.Repair, RunReasons.PurgeSummary, nextPeriodStart: Utc(2026, 8, 20), keyMin: Utc(2026, 8, 10), keyMax: Utc(2026, 8, 21), runState: RunState.Running));
            state.AddExportRun(Run("StatusData2", 4, RunKind.Repair, RunReasons.WriterGap, keyMin: Utc(2026, 8, 12)));
            state.AddExportRun(Run("StatusData2", 5, RunKind.Repair, RunReasons.PurgeSummary, keyMin: Utc(2026, 7, 1), keyMax: Utc(2026, 7, 2), runState: RunState.Done));
            state.AddExportRun(Run("StatusData2", 6, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 7, 1), runState: RunState.Abandoned));
            state.AddExportRun(Run("LogRecords2", 1, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 7, 1)));

            Assert.Same(marker, await Switches(AllOnBut("StatusData2")).ApplyAsync(marker, Token));

            // No run to register, so no swap.
            Assert.Equal([FaultPoint.TablesSwitched], faults.Points);
            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Equal(
                [RunState.Abandoned, RunState.Abandoned, RunState.Abandoned, RunState.Abandoned, RunState.Done, RunState.Abandoned],
                state.ExportRuns.Where(run => run.TableName == "StatusData2").OrderBy(run => run.RunNumber).Select(run => run.State));
            Assert.All(state.ExportRuns.Where(run => run.TableName == "StatusData2" && run.RunNumber <= 4), run => Assert.Equal(Now, run.CompletedUtc));
            Assert.Equal(RunState.Registered, state.ExportRuns.Single(run => run.TableName == "LogRecords2").State);
            var row = state.PublishedTable("StatusData2");
            Assert.Equal((false, Now, Utc(2026, 8, expectedDay)), (row.Enabled, row.EnabledChangedUtc, row.SkippedKeyMin));
        }

        [Fact]
        public async Task ATableSwitchedOff_KeepsNoKey_ForASnapshot_AnUnpartitionedTable_OrNoRun_AndARunWithNoBoundFailsClosed()
        {
            var marker = await StartedAsync(AllOnBut());
            state.AddExportRun(Run("Devices2", 1, RunKind.Snapshot, RunReasons.Interval));
            state.AddExportRun(Run("Devices2", 2, RunKind.Repair, RunReasons.PurgeSummary));
            state.AddExportRun(Run("DiagnosticIds2", 1, RunKind.Snapshot, RunReasons.Interval));
            // A repair of a partitioned table with no key bound, which none registers: it would read from the earliest
            // time, so its table's export does.
            state.AddExportRun(Run("LogRecords2", 1, RunKind.Repair, RunReasons.PurgeSummary));

            await Switches(AllOnBut("Devices2", "DiagnosticIds2", "StatusData2", "LogRecords2")).ApplyAsync(marker, Token);

            Assert.All(state.ExportRuns, run => Assert.Equal(RunState.Abandoned, run.State));
            Assert.Equal(
                [("Devices2", false, (DateTime?)null), ("DiagnosticIds2", false, null), ("StatusData2", false, null), ("LogRecords2", false, DateTime.MinValue)],
                new[] { "Devices2", "DiagnosticIds2", "StatusData2", "LogRecords2" }.Select(table => (table, state.PublishedTable(table).Enabled, state.PublishedTable(table).SkippedKeyMin)));
        }

        public static TheoryData<string, int?, string, int?> Scopes => new()
        {
            // The scope, the skipped key's day of August, and the export's cutoff, in August, or null for everything.
            { "All", 15, "All", null },
            { "All", null, "All", null },
            { "2026-09-01", 15, "date", 15 },
            { "2026-08-01", 15, "date", 1 },
            { "2026-09-01", null, "date", 32 },
            { "None", 15, "date", 15 },
        };

        [Theory]
        [MemberData(nameof(Scopes))]
        public async Task APartitionedTableSwitchedBackOn_IsExportedFromTheEarlierOfTheScopeAndItsSkippedKey_ItsKeyCleared_AndItsRowEnabled(string scope, int? skippedDay, string expected, int? cutoffDay)
        {
            var from = scope switch
            {
                "All" => ExportStart.All,
                "None" => ExportStart.None,
                _ => new ExportStart(ExportStartKind.Date, DateOnly.Parse(scope, System.Globalization.CultureInfo.InvariantCulture)),
            };
            source.LowestKey = table => Utc(2026, 7, 20);
            var marker = await StartedAsync(AllOnBut("StatusData2"));
            state.SetPublishedTable("StatusData2", false, skippedDay is int day ? Utc(2026, 8, day) : null);

            var switched = await Switches(AllOnBut(), from).ApplyAsync(marker, Token);

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered, FaultPoint.TablesSwitched], faults.Points);
            Assert.Equal(switched.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            var run = state.ExportRuns.Single();
            // September 1 is day 32 of August's count.
            DateTime? cutoff = expected == "All" ? null : Utc(2026, 8, 1).AddDays(cutoffDay.Value - 1);
            var periodStart = ExportPeriods.FirstPeriodStart(Boundaries, cutoff, Utc(2026, 7, 20), Now.Date);
            Assert.Equal(
                ("StatusData2", RunKind.Export, RunReasons.SwitchedOn, switched.Content.Runs["StatusData2"].LastRunNumber, switched.Content.Generation, 40L, cutoff, (DateTime?)periodStart, RunState.Registered),
                (run.TableName, run.Kind, run.Reason, run.RunNumber, run.Generation, run.PositionTag, run.CutoffFrom, run.NextPeriodStart, run.State));
            var row = state.PublishedTable("StatusData2");
            Assert.Equal((true, Now, (DateTime?)null), (row.Enabled, row.EnabledChangedUtc, row.SkippedKeyMin));
        }

        [Fact]
        public async Task APartitionedTableSwitchedBackOn_UnderNone_WithNoSkippedKey_GetsNoRun_AndItsRowIsEnabled()
        {
            var marker = await StartedAsync(AllOnBut("StatusData2"));

            Assert.Same(marker, await Switches(AllOnBut()).ApplyAsync(marker, Token));

            Assert.Equal([FaultPoint.TablesSwitched], faults.Points);
            Assert.Empty(state.ExportRuns);
            Assert.True(state.PublishedTable("StatusData2").Enabled);
        }

        [Fact]
        public async Task AnUnpartitionedTableSwitchedBackOn_IsSnapshottedWhole_UnderAnyScope()
        {
            var marker = await StartedAsync(AllOnBut("Devices2", "DiagnosticIds2"));
            var stream = GcapStreamCatalog.GetByTableName("Devices2");
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, new ManifestFingerprint(7, Now.AddMinutes(-10), Now.AddMinutes(-9), 2))], []), Token);

            var switched = await Switches(AllOnBut()).ApplyAsync(marker, Token);

            // A reference table's tag is its stream's position, class S's its run number.
            var numbers = switched.Content.Runs;
            Assert.Equal(
            [
                ("Devices2", RunKind.Snapshot, RunReasons.SwitchedOn, numbers["Devices2"].LastRunNumber, 7L),
                ("DiagnosticIds2", RunKind.Snapshot, RunReasons.SwitchedOn, numbers["DiagnosticIds2"].LastRunNumber, (long)numbers["DiagnosticIds2"].LastRunNumber),
            ],
                state.ExportRuns.OrderBy(run => run.TableName, StringComparer.Ordinal).Select(run => (run.TableName, run.Kind, run.Reason, run.RunNumber, run.PositionTag)));
            Assert.True(state.PublishedTable("Devices2").Enabled && state.PublishedTable("DiagnosticIds2").Enabled);
        }

        [Fact]
        public async Task SwitchesBothWays_GoInOneRegistration_WithOneSwapForItsRuns()
        {
            var marker = await StartedAsync(AllOnBut("StatusData2", "DiagnosticIds2"));
            state.SetPublishedTable("StatusData2", false, Utc(2026, 8, 15));
            state.AddExportRun(Run("LogRecords2", 1, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 9, 1)));

            var switched = await Switches(AllOnBut("LogRecords2")).ApplyAsync(marker, Token);

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered, FaultPoint.TablesSwitched], faults.Points);
            Assert.Equal(marker.Content.Version + 1, switched.Content.Version);
            Assert.Single(state.Calls, call => call == nameof(IPublisherStateStore.RegisterRunsAsync));
            Assert.Equal(
                [("DiagnosticIds2", RunKind.Snapshot, RunState.Registered), ("LogRecords2", RunKind.Export, RunState.Abandoned), ("StatusData2", RunKind.Export, RunState.Registered)],
                state.ExportRuns.OrderBy(run => run.TableName, StringComparer.Ordinal).Select(run => (run.TableName, run.Kind, run.State)));
            Assert.Equal(Utc(2026, 8, 15), state.ExportRuns.Single(run => run.TableName == "StatusData2").CutoffFrom);
            Assert.Equal(
                [("DiagnosticIds2", true, (DateTime?)null), ("LogRecords2", false, Utc(2026, 9, 1)), ("StatusData2", true, null)],
                new[] { "DiagnosticIds2", "LogRecords2", "StatusData2" }.Select(table => (table, state.PublishedTable(table).Enabled, state.PublishedTable(table).SkippedKeyMin)));
        }

        [Fact]
        public async Task ACrashAfterTheReservation_LeavesTheSwitch_WhichTheNextStartMakesUnderANewNumber()
        {
            var marker = await StartedAsync(AllOnBut("StatusData2"));
            state.SetPublishedTable("StatusData2", false, Utc(2026, 8, 15));
            faults.CrashAt = FaultPoint.RunsReserved;

            Assert.Equal(FaultPoint.RunsReserved, (await Assert.ThrowsAsync<SimulatedCrashException>(() => Switches(AllOnBut()).ApplyAsync(marker, Token))).Point);
            Assert.Empty(state.ExportRuns);
            Assert.Equal((false, Utc(2026, 8, 15)), (state.PublishedTable("StatusData2").Enabled, state.PublishedTable("StatusData2").SkippedKeyMin));
            var reserved = await markers.ReadAsync(Token);
            var unused = reserved.Content.Runs["StatusData2"].LastRunNumber;

            faults = new TestCycleFaults();
            var switched = await Switches(AllOnBut()).ApplyAsync(reserved, Token);

            Assert.Equal(unused + 1, state.ExportRuns.Single().RunNumber);
            Assert.Equal(unused + 1, switched.Content.Runs["StatusData2"].LastRunNumber);
            Assert.Equal((true, (DateTime?)null), (state.PublishedTable("StatusData2").Enabled, state.PublishedTable("StatusData2").SkippedKeyMin));
        }

        [Fact]
        public async Task ACrashAfterTheSwitches_LeavesNothingToSwitch()
        {
            var marker = await StartedAsync(AllOnBut("StatusData2"));
            state.SetPublishedTable("StatusData2", false, Utc(2026, 8, 15));
            faults.CrashAt = FaultPoint.TablesSwitched;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => Switches(AllOnBut()).ApplyAsync(marker, Token));
            var reserved = await markers.ReadAsync(Token);

            faults = new TestCycleFaults();
            Assert.Same(reserved, await Switches(AllOnBut()).ApplyAsync(reserved, Token));

            Assert.Empty(faults.Points);
            Assert.Single(state.ExportRuns);
        }

        [Fact]
        public async Task ARefusedRegistration_SwitchesNothing_AndTheNextTryReadsAgain()
        {
            var marker = await StartedAsync(AllOnBut("StatusData2"));
            state.SetPublishedTable("StatusData2", false, Utc(2026, 8, 15));
            state.AddExportRun(Run("LogRecords2", 1, RunKind.Export, RunReasons.FirstStart, nextPeriodStart: Utc(2026, 9, 1)));
            // Between the read and the registration, StatusData2's key is lowered and LogRecords2 gets a run.
            state.Before = name =>
            {
                if (name == nameof(IPublisherStateStore.RegisterRunsAsync))
                {
                    state.Before = null;
                    state.SetPublishedTable("StatusData2", false, Utc(2026, 8, 10));
                    state.AddExportRun(Run("LogRecords2", 2, RunKind.Repair, RunReasons.PurgeSummary, keyMin: Utc(2026, 8, 5), keyMax: Utc(2026, 8, 6)));
                }
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => Switches(AllOnBut("LogRecords2")).ApplyAsync(marker, Token));

            Assert.Equal([RunState.Registered, RunState.Registered], state.ExportRuns.Select(run => run.State));
            Assert.Equal((false, Utc(2026, 8, 10)), (state.PublishedTable("StatusData2").Enabled, state.PublishedTable("StatusData2").SkippedKeyMin));
            Assert.True(state.PublishedTable("LogRecords2").Enabled);

            faults = new TestCycleFaults();
            await Switches(AllOnBut("LogRecords2")).ApplyAsync(await markers.ReadAsync(Token), Token);

            Assert.Equal(Utc(2026, 8, 10), state.ExportRuns.Single(run => run.TableName == "StatusData2").CutoffFrom);
            Assert.All(state.ExportRuns.Where(run => run.TableName == "LogRecords2"), run => Assert.Equal(RunState.Abandoned, run.State));
            Assert.Equal((false, Utc(2026, 8, 5)), (state.PublishedTable("LogRecords2").Enabled, state.PublishedTable("LogRecords2").SkippedKeyMin));
        }
    }
}
