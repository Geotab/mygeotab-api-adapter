using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up step 12's re-export request, on recorded states: a new request id registers a run of each named table
    /// under the current generation, in catalog order, within the request's own scope, with the id and its reason, under
    /// new numbers from one swap, and records the id with them; the id recorded does nothing, and one that differs only in
    /// case is another; a new request naming switched-off tables refuses the start-up and registers nothing; a crash after
    /// the reservation leaves the request to the next start, whole, under new numbers, and one after the registration
    /// leaves it run; a request recorded after its read registers nothing again.
    /// </summary>
    public sealed class ReexportRequestsTests : IDisposable
    {
        static readonly DateTime Now = new(2026, 10, 23, 9, 30, 0, DateTimeKind.Utc);
        static readonly DateTime Lowest = Utc(2026, 7, 20);
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2026, 8, 1), Utc(2026, 9, 1), Utc(2026, 10, 1)];
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-reexport-requests-tests", Guid.NewGuid().ToString("N"));
        readonly FakeTimeProvider clock = new(new DateTimeOffset(Now));
        readonly InMemoryPublisherState state = new();
        readonly InMemorySourceState source = new();
        readonly MarkerStore markers;
        TestCycleFaults faults = new();

        public ReexportRequestsTests()
        {
            state.Clock = clock;
            markers = new MarkerStore(new LocalDestination(root, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System), "5.3.0.0", TimeProvider.System);
            source.PartitionBoundaries["StatusData2"] = Boundaries;
            source.PartitionBoundaries["LogRecords2"] = Boundaries;
            source.LowestKey = table => Lowest;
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

        // InitialExportFrom is None, so a run within it would read nothing of a partitioned table.
        ReexportRequests Requests(string requestId, ExportStart from, IReadOnlyDictionary<string, bool> switches, params string[] tables) =>
            new(state, new RunRegistrar(state, state, markers, faults), new FirstStartPlanner(state, state, source, new FirstStartSettings(switches.Where(entry => entry.Value).Select(entry => entry.Key).ToList(), ExportStart.None), clock), new ReexportSettings(requestId, tables, from), switches);

        // StatusData2's stream consumed through 40, and an earlier generation's export of LogRecords2, run 3, done, whose
        // files' names a re-export's mustn't repeat.
        async Task<MarkerRead> StartedAsync()
        {
            await state.EnsurePublishedTablesAsync(AllOnBut(), Token);
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            var stream = GcapStreamCatalog.GetByTableName("StatusData2");
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, new ManifestFingerprint(40, Now.AddMinutes(-10), Now.AddMinutes(-9), 10))], []), Token);
            state.AddExportRun(new ExportRunRow("LogRecords2", 3, RunKind.Export, RunReasons.FirstStart, null, 20261001000000, 12, null, null, null, null, null, Utc(2026, 10, 1), null, 4, 120, RunState.Done, Now.AddDays(-20), Now.AddDays(-19)));
            return await markers.CreateAsync(GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", 20261023093000, GenerationTokens.Create(), "first publish", Now), Token);
        }

        IEnumerable<ExportRunRow> Reexports => state.ExportRuns.Where(run => run.Reason == RunReasons.Reexport);

        [Fact]
        public async Task WithNoRequest_NothingIsReadOrWritten()
        {
            var marker = await StartedAsync();
            var calls = state.Calls.Count;

            Assert.Same(marker, await Requests(null, ExportStart.All, AllOnBut()).ApplyAsync(marker, Token));

            Assert.Equal(calls, state.Calls.Count);
            Assert.Empty(faults.Points);
        }

        // Named out of catalog order: two partitioned tables, a reference table and a class S table.
        [Theory]
        [InlineData(null)]
        [InlineData("2026-08-15")]
        public async Task ANewRequest_RegistersARunOfEachNamedTable_InCatalogOrder_WithinItsOwnScope_UnderNewNumbersFromOneSwap_AndRecordsItsId(string date)
        {
            var marker = await StartedAsync();
            var from = date == null ? ExportStart.All : new ExportStart(ExportStartKind.Date, DateOnly.Parse(date, CultureInfo.InvariantCulture));
            string[] named = ["DiagnosticIds2", "StatusData2", "Devices2", "LogRecords2"];

            var registered = await Requests("r-7", from, AllOnBut(), named).ApplyAsync(marker, Token);

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered], faults.Points);
            Assert.Equal((marker.Content.Version + 1, registered.StoreVersion), (registered.Content.Version, (await markers.ReadAsync(Token)).StoreVersion));
            Assert.Single(state.Calls, call => call == nameof(IPublisherStateStore.RegisterRunsAsync));
            var runs = Reexports.ToList();
            Assert.Equal(TableDeclarations.All.Select(table => table.TableName).Where(table => named.Contains(table)), runs.Select(run => run.TableName));
            Assert.All(runs, run => Assert.Equal(("r-7", registered.Content.Generation, registered.Content.Runs[run.TableName].LastRunNumber, RunState.Registered), (run.RequestId, run.Generation, run.RunNumber, run.State)));
            // A number above the earlier export's, so no file's name repeats one of its.
            Assert.Equal(4, runs.Single(run => run.TableName == "LogRecords2").RunNumber);
            Assert.Equal(
                new Dictionary<string, RunKind> { ["LogRecords2"] = RunKind.Export, ["StatusData2"] = RunKind.Export, ["Devices2"] = RunKind.Snapshot, ["DiagnosticIds2"] = RunKind.Snapshot },
                runs.ToDictionary(run => run.TableName, run => run.Kind));
            DateTime? cutoff = date == null ? null : Utc(2026, 8, 15);
            var periodStart = ExportPeriods.FirstPeriodStart(Boundaries, cutoff, Lowest, Now.Date);
            Assert.All(runs.Where(run => run.Kind == RunKind.Export), run => Assert.Equal((cutoff, (DateTime?)periodStart), (run.CutoffFrom, run.NextPeriodStart)));
            Assert.All(runs.Where(run => run.Kind == RunKind.Snapshot), run => Assert.Equal(((DateTime?)null, (DateTime?)null), (run.CutoffFrom, run.NextPeriodStart)));
            // A stream's tag is its position; class S's, its run number.
            Assert.Equal((40L, (long)registered.Content.Runs["DiagnosticIds2"].LastRunNumber), (runs.Single(run => run.TableName == "StatusData2").PositionTag, runs.Single(run => run.TableName == "DiagnosticIds2").PositionTag));
            Assert.Equal("r-7", state.Instance.LastReexportRequestId);
        }

        [Fact]
        public async Task TheIdRecorded_HasRunAlready_AndDoesNothing_ThoughATableItNamesIsOffNow_AndOneDifferingInCaseIsNew()
        {
            var marker = await StartedAsync();
            state.Instance = state.Instance with { LastReexportRequestId = "r-7" };

            Assert.Same(marker, await Requests("r-7", ExportStart.All, AllOnBut("StatusData2"), "StatusData2", "Devices2").ApplyAsync(marker, Token));

            Assert.Empty(faults.Points);
            Assert.DoesNotContain(nameof(IPublisherStateStore.RegisterRunsAsync), state.Calls);
            Assert.Empty(Reexports);

            await Requests("R-7", ExportStart.All, AllOnBut(), "Devices2").ApplyAsync(marker, Token);
            Assert.Equal([("Devices2", "R-7")], Reexports.Select(run => (run.TableName, run.RequestId)));
            Assert.Equal("R-7", state.Instance.LastReexportRequestId);
        }

        [Fact]
        public async Task ANewRequestNamingSwitchedOffTables_RefusesTheStartUp_NamingThem_AndRegistersNothing()
        {
            var marker = await StartedAsync();

            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => Requests("r-7", ExportStart.All, AllOnBut("StatusData2", "Devices2"), "LogRecords2", "Devices2", "StatusData2").ApplyAsync(marker, Token));

            var off = string.Join(", ", TableDeclarations.All.Select(table => table.TableName).Where(table => table is "StatusData2" or "Devices2"));
            Assert.Equal($"Re-export request 'r-7' names tables that PublisherSettings:Tables switches off ({off}), whose runs would never run. Switch them on, or take them out of PublisherSettings:Reexport:Tables.", refusal.Message);
            Assert.Empty(faults.Points);
            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(Reexports);
            Assert.Null(state.Instance.LastReexportRequestId);
        }

        [Fact]
        public async Task ACrashAfterTheReservation_LeavesTheRequestUnregistered_AndTheNextStartRegistersItWhole_UnderNewNumbers()
        {
            var marker = await StartedAsync();
            faults.CrashAt = FaultPoint.RunsReserved;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2", "Devices2").ApplyAsync(marker, Token));
            Assert.Empty(Reexports);
            Assert.Null(state.Instance.LastReexportRequestId);
            var reserved = await markers.ReadAsync(Token);

            faults = new TestCycleFaults();
            var registered = await Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2", "Devices2").ApplyAsync(reserved, Token);

            var unused = reserved.Content.Runs;
            Assert.Equal(
                new Dictionary<string, int> { ["LogRecords2"] = unused["LogRecords2"].LastRunNumber + 1, ["Devices2"] = unused["Devices2"].LastRunNumber + 1 },
                Reexports.ToDictionary(run => run.TableName, run => run.RunNumber));
            Assert.Equal(registered.Content.Runs["LogRecords2"].LastRunNumber, unused["LogRecords2"].LastRunNumber + 1);
            Assert.Equal("r-7", state.Instance.LastReexportRequestId);
        }

        [Fact]
        public async Task ACrashAfterTheRegistration_LeavesTheRequestRun()
        {
            var marker = await StartedAsync();
            faults.CrashAt = FaultPoint.RunsRegistered;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2", "Devices2").ApplyAsync(marker, Token));
            var reserved = await markers.ReadAsync(Token);

            faults = new TestCycleFaults();
            Assert.Same(reserved, await Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2", "Devices2").ApplyAsync(reserved, Token));

            Assert.Empty(faults.Points);
            Assert.Equal(2, Reexports.Count());
        }

        [Fact]
        public async Task ARequestRecordedAfterItsRead_RegistersNothingAgain_AndTheNextTryFindsItRun()
        {
            var marker = await StartedAsync();
            state.Before = name =>
            {
                if (name == nameof(IPublisherStateStore.RegisterRunsAsync))
                {
                    state.Before = null;
                    state.Instance = state.Instance with { LastReexportRequestId = "r-7" };
                }
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2").ApplyAsync(marker, Token));
            Assert.Empty(Reexports);

            var reserved = await markers.ReadAsync(Token);
            Assert.Same(reserved, await Requests("r-7", ExportStart.All, AllOnBut(), "LogRecords2").ApplyAsync(reserved, Token));
            Assert.Empty(Reexports);
        }

        [Fact]
        public void ARequestThatCouldRegisterNoRun_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => Requests("r-7", ExportStart.None, AllOnBut(), "LogRecords2"));
            Assert.Throws<ArgumentException>(() => Requests("r-7", ExportStart.All, AllOnBut()));
            // No request names no table.
            Assert.NotNull(Requests(null, ExportStart.All, AllOnBut()));
        }
    }
}
