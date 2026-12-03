using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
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
    /// Registering runs: numbers reserved in the marker before any run has them, never one a run had; the tags; and a crash
    /// between the swap and the insert, which burns the numbers and nothing else. Then the marker's record of the tags the
    /// cycles publish.
    /// </summary>
    public sealed class RunRegistrarTests : IDisposable
    {
        static readonly DateTime Now = new(2026, 10, 22, 21, 30, 0, DateTimeKind.Utc);
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-run-registrar-tests", Guid.NewGuid().ToString("N"));
        readonly InMemoryPublisherState state = new();
        readonly TestCycleFaults faults = new();
        readonly MarkerStore markers;

        public RunRegistrarTests()
        {
            markers = new MarkerStore(new LocalDestination(root, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System), "5.3.0.0", TimeProvider.System);
        }

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        static ManifestFingerprint Fingerprint(long id) => new(id, Now.AddMinutes(-10), Now.AddMinutes(-9), 10);

        static MarkerContent Content(IReadOnlyDictionary<string, MarkerRuns> runs)
        {
            return GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", 20261022213000, GenerationTokens.Create(), "first publish", Now) with { Runs = runs };
        }

        RunRegistrar Registrar() => new(state, state, markers, faults);

        long AddEntry(string tableName, long id)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            state.SetIssuedIdentity(id - 1);
            return state.AddManifestEntry(new ManifestEntry(0, stream.TableName, stream.ServiceId, GcapManifestEntry.BatchEntryKind, null, 10, Now, Now, null, null, Now, Now, GcapLocatorKind.Window, GcapLocatorCodec.Encode(GcapLocator.Window), Now));
        }

        async Task SetCursorAsync(string tableName, long id)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, Fingerprint(id))], []), Token);
        }

        [Fact]
        public void Numbers_RiseAboveTheMarkersAndGcaps_ConsecutiveWithinOneSwap()
        {
            var content = Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)
            {
                ["LogRecords2"] = new MarkerRuns(4, 90, Fingerprint(90)),
                ["Devices2"] = new MarkerRuns(2, null, null),
            });
            var gcap = new Dictionary<string, int>(StringComparer.Ordinal) { ["LogRecords2"] = 6, ["StatusData2"] = 3, ["Devices2"] = 1 };

            var (reserved, numbers) = RunNumbers.Reserve(content, gcap, ["LogRecords2", "LogRecords2", "Devices2", "StatusData2", "DeviceStatusInfo2"]);

            Assert.Equal([7, 8, 3, 4, 1], numbers);
            Assert.Equal(new MarkerRuns(8, 90, Fingerprint(90)), reserved.Runs["LogRecords2"]);
            Assert.Equal(new MarkerRuns(3, null, null), reserved.Runs["Devices2"]);
            Assert.Equal(new MarkerRuns(4, null, null), reserved.Runs["StatusData2"]);
            Assert.Equal(new MarkerRuns(1, null, null), reserved.Runs["DeviceStatusInfo2"]);
            Assert.Equal(4, content.Runs["LogRecords2"].LastRunNumber);
            reserved.ToBytes();
        }

        [Fact]
        public async Task Register_ReservesInOneSwap_ThenInsertsEachRunWithItsTag()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            // LogRecords2: the highest manifest id. StatusData2: a batch the safety net purged unread, above the cursor.
            // Devices2: the tag its runs published. FaultData2: an unfinished run's tag. Trips2: the cursor alone.
            await SetCursorAsync("LogRecords2", 40);
            AddEntry("LogRecords2", 45);
            state.AddPurgeSummary("LogRecords2", "LogRecordProcessor2", 41, 43);
            await SetCursorAsync("StatusData2", 12);
            state.AddPurgeSummary("StatusData2", "StatusDataProcessor2", 13, 30);
            await SetCursorAsync("Devices2", 5);
            await SetCursorAsync("FaultData2", 60);
            state.AddExportRun(new ExportRunRow("FaultData2", 1, RunKind.Repair, RunReasons.PurgeSummary, null, 20261022000000, 88, null, Now.AddDays(-2), Now.AddDays(-1), null, null, null, null, 1, 0, RunState.Running, Now, null));
            await SetCursorAsync("Trips2", 70);
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) { ["Devices2"] = new MarkerRuns(2, 77, Fingerprint(77)) }), Token);

            RunRequest[] requests =
            [
                new("LogRecords2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                new("StatusData2", RunKind.Export, RunReasons.FirstStart, CutoffFrom: new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), NextPeriodStart: new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)),
                new("Devices2", RunKind.Snapshot, RunReasons.FirstStart),
                new("FaultData2", RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Now.AddDays(-3), KeyMax: Now.AddDays(-2)),
                new("DeviceStatusInfo2", RunKind.Snapshot, RunReasons.Interval),
                new("Trips2", RunKind.Repair, RunReasons.WriterGap, KeyMin: Now.AddDays(-30), StampMin: Now.AddHours(-1)),
                new("Trips2", RunKind.Export, RunReasons.SwitchedOn, NextPeriodStart: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            ];
            var registered = await Registrar().RegisterAsync(marker, requests, Token);

            Assert.Equal(marker.Content.Version + 1, registered.Marker.Content.Version);
            Assert.Equal((await markers.ReadAsync(Token)).StoreVersion, registered.Marker.StoreVersion);
            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered], faults.Points);
            Assert.Equal(
                [("LogRecords2", 1, 45L), ("StatusData2", 1, 30L), ("Devices2", 3, 77L), ("FaultData2", 2, 88L), ("DeviceStatusInfo2", 1, 1L), ("Trips2", 1, 0L), ("Trips2", 2, 70L)],
                registered.Runs.Select(run => (run.Request.TableName, run.RunNumber, run.PositionTag)));
            Assert.All(registered.Runs, run => Assert.Equal(marker.Content.Generation, run.Generation));
            Assert.Equal(3, registered.Marker.Content.Runs["Devices2"].LastRunNumber);
            Assert.Equal(77, registered.Marker.Content.Runs["Devices2"].MaxTag);
            Assert.Equal(2, registered.Marker.Content.Runs["Trips2"].LastRunNumber);

            var stored = state.ExportRuns.Where(run => run.State == RunState.Registered).ToList();
            Assert.Equal(7, stored.Count);
            var export = stored.Single(run => run.TableName == "StatusData2");
            Assert.Equal((RunKind.Export, RunReasons.FirstStart, new DateTime(2025, 6, 1), new DateTime(2025, 6, 1), 1, 0L), (export.Kind, export.Reason, export.CutoffFrom.Value, export.NextPeriodStart.Value, export.NextChunkNumber, export.RecordsWritten));
        }

        [Fact]
        public async Task ACrashAfterTheSwap_BurnsItsNumbers_AndTheRegistrationAgainTakesNewOnes()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)), Token);
            RunRequest[] requests = [new("Devices2", RunKind.Snapshot, RunReasons.FirstStart), new("DeviceStatusInfo2", RunKind.Snapshot, RunReasons.FirstStart)];

            faults.CrashAt = FaultPoint.RunsReserved;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => Registrar().RegisterAsync(marker, requests, Token));
            Assert.Empty(state.ExportRuns);
            var afterCrash = await markers.ReadAsync(Token);
            Assert.Equal(1, afterCrash.Content.Runs["Devices2"].LastRunNumber);

            var registered = await Registrar().RegisterAsync(afterCrash, requests, Token);
            Assert.Equal([2, 2], registered.Runs.Select(run => run.RunNumber));
            // A class S snapshot's tag is its own number, the burned one never.
            Assert.Equal(2, registered.Runs[1].PositionTag);
            Assert.Equal([("Devices2", 2), ("DeviceStatusInfo2", 2)], state.ExportRuns.Select(run => (run.TableName, run.RunNumber)));
        }

        [Fact]
        public async Task AMarkerRolledBackBehindGcap_StillGetsNumbersNoRunHad()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            state.AddExportRun("Devices2", 9, (short)RunState.Done);
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) { ["Devices2"] = new MarkerRuns(4, null, null) }), Token);

            var registered = await Registrar().RegisterAsync(marker, [new RunRequest("Devices2", RunKind.Snapshot, RunReasons.Reexport, "request-1")], Token);

            Assert.Equal(10, registered.Runs.Single().RunNumber);
            Assert.Equal(10, registered.Marker.Content.Runs["Devices2"].LastRunNumber);
        }

        [Fact]
        public async Task ARunThatCantBe_IsRefusedBeforeTheMarkerChanges_AndNoneLeavesItAlone()
        {
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)), Token);
            await Assert.ThrowsAsync<ArgumentException>(() => Registrar().RegisterAsync(marker, [new RunRequest("Devices2", RunKind.Snapshot, RunReasons.FirstStart), new RunRequest("Devices2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Now)], Token));
            Assert.Same(marker, (await Registrar().RegisterAsync(marker, [], Token)).Marker);
            Assert.Equal(marker.Content.Version, (await markers.ReadAsync(Token)).Content.Version);
            Assert.Empty(state.ExportRuns);
            Assert.Empty(faults.Points);
        }

        [Fact]
        public async Task ARegistration_DeletesTheSummariesItConsumes_WithItsRuns_OrAloneWithoutASwap()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            var lower = state.AddPurgeSummary(new PurgeSummaryRow(0, "LogRecords2", "LogRecordProcessor2", 41, 43, 2, 400, Now, Now, Now, Now, null));
            var higher = state.AddPurgeSummary(new PurgeSummaryRow(0, "LogRecords2", "LogRecordProcessor2", 44, 45, 2, 400, Now, Now, Now, Now, null));
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)), Token);

            var registered = await Registrar().RegisterAsync(marker, [new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Now, KeyMax: Now, GapDetail: "{}")], [higher], Token);

            Assert.Equal([lower], state.PurgeSummaryRows.Select(row => row.Id));
            Assert.Equal([(1, "{}")], state.ExportRuns.Select(run => (run.RunNumber, run.GapDetail)));
            // The tag counts the consumed summary's batches: it's read before the summary goes.
            Assert.Equal(45, registered.Runs.Single().PositionTag);

            faults.Points.Clear();
            Assert.Same(registered.Marker, (await Registrar().RegisterAsync(registered.Marker, [], [lower], Token)).Marker);
            Assert.Empty(state.PurgeSummaryRows);
            Assert.Empty(faults.Points);
            Assert.Equal(registered.Marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
        }

        [Fact]
        public async Task AConsumptionThatCantBe_IsRefusedBeforeTheMarkerChanges()
        {
            var marker = await markers.CreateAsync(Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)), Token);
            var change = new RepairBoundsChange("LogRecords2", 1, Now, Now.AddDays(-30), Now.AddHours(1), Now.AddHours(1), "{}");

            await Assert.ThrowsAsync<ArgumentException>(() => Registrar().RegisterAsync(marker, [new RunRequest("Devices2", RunKind.Snapshot, RunReasons.Interval)], new RunConsumption([], [], [change, change]), Token));
            // A run of a table the registration switches off.
            await Assert.ThrowsAsync<ArgumentException>(() => Registrar().RegisterAsync(marker, [new RunRequest("Devices2", RunKind.Snapshot, RunReasons.Interval)], new RunConsumption([], [], [], [], [new TableSwitchOff("Devices2", [], null)], []), Token));

            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(state.ExportRuns);
            Assert.Empty(faults.Points);
        }

        public static TheoryData<RunRequest, string> RequestsThatCantBe => new()
        {
            { new RunRequest("Devices2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Now), "isn't partitioned" },
            { new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart), "first period's start" },
            { new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart, KeyMin: Now, NextPeriodStart: Now), "no repair bounds" },
            { new RunRequest("LogRecords2", RunKind.Snapshot, RunReasons.FirstStart), "is partitioned" },
            { new RunRequest("Devices2", RunKind.Snapshot, RunReasons.FirstStart, StampMin: Now), "with no bounds" },
            { new RunRequest("DiagnosticIds2", RunKind.Repair, RunReasons.PurgeSummary), "nothing to repair" },
            { new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, CutoffFrom: Now), "not from a cutoff" },
            { new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Now, KeyMax: Now.AddTicks(-1)), "above its other end" },
            { new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, StampMin: Now, StampMax: Now.AddTicks(-1)), "above its other end" },
            { new RunRequest("LogRecords2", RunKind.Repair, ""), "reason" },
            { new RunRequest("LogRecords2", RunKind.Repair, new string('r', RunReasons.MaxLength + 1)), "reason" },
            { new RunRequest("LogRecords2", RunKind.Repair, RunReasons.Reexport, new string('q', RunRequest.MaxRequestIdLength + 1)), "request id" },
            { new RunRequest("logrecords2", RunKind.Repair, RunReasons.PurgeSummary), "isn't a published table" },
            { new RunRequest("LogRecords2", (RunKind)4, RunReasons.PurgeSummary), "isn't a run kind" },
            { new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Now, GapDetail: "{}"), "Only a repair carries a gap, and this export of LogRecords2" },
            { new RunRequest("DiagnosticIds2", RunKind.Snapshot, RunReasons.Interval, GapDetail: "{}"), "Only a repair carries a gap, and this snapshot of DiagnosticIds2" },
        };

        [Theory]
        [MemberData(nameof(RequestsThatCantBe))]
        public void ARequest_ThatNoRunCanBe_IsRefused(RunRequest request, string message)
        {
            Assert.Contains(message, Assert.Throws<ArgumentException>(request.Validate).Message);
        }

        [Fact]
        public void RequestsEveryKindCanBe_AreAccepted()
        {
            new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart, CutoffFrom: Now, NextPeriodStart: Now).Validate();
            new RunRequest("Zones2", RunKind.Snapshot, RunReasons.Interval).Validate();
            new RunRequest("DiagnosticIds2", RunKind.Snapshot, RunReasons.Interval).Validate();
            new RunRequest("Users2", RunKind.Repair, RunReasons.PurgeSummary, StampMin: Now, StampMax: Now).Validate();
            new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap, KeyMin: Now, StampMin: Now).Validate();
            new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Now, KeyMax: Now, GapDetail: "{}").Validate();
            Assert.True(new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap).TagFixedWhenReading);
            Assert.False(new RunRequest("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary).TagFixedWhenReading);
        }

        static PendingFileRow File(string table, OutputKind kind, long position, int? run = null, long? first = null) => new(
            0, 41, PendingFileRole.Data, $"{table}/2026/10/22/{table}_{kind}_{position}.parquet", table, kind, kind == OutputKind.Stream ? "Service" : null,
            first ?? position, position, run, null, 1, null, null, "{}", 10, 100, new string('a', 64), new string('b', 32), PendingFileState.Written);

        [Fact]
        public void TheMarker_RecordsEachStreamedTablesHighestRunTag_AndCountsItAsAPosition_ButNeverAClassSRunNumber()
        {
            var content = Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)
            {
                ["LogRecords2"] = new MarkerRuns(7, 30, Fingerprint(30)),
                ["Devices2"] = new MarkerRuns(3, 60, Fingerprint(60)),
                ["Users2"] = new MarkerRuns(1, null, null),
                ["DeviceStatusInfo2"] = new MarkerRuns(99, null, null),
            }) with { MaxPosition = 35 };
            var cycle = new PendingCycleRow(41, Guid.NewGuid(), 42, content.Generation, content.GenerationToken, "v1", "{}", "{}");
            var effects = new CycleEffects([], [],
            [
                new RunEffect("LogRecords2", 7, RunState.Running, null, 2, new DateTime(2025, 2, 1), 10, 45, Fingerprint(45)),
                new RunEffect("LogRecords2", 6, RunState.Running, null, 2, null, 10, 41, null),
                new RunEffect("Devices2", 3, RunState.Done, null, 2, null, 10, 50, null),
                new RunEffect("Users2", 1, RunState.Done, null, 2, null, 10, 0, null),
                new RunEffect("DeviceStatusInfo2", 99, RunState.Done, null, 2, null, 10, 99, null),
            ]);
            PendingFileRow[] files =
            [
                File("LogRecords2", OutputKind.Stream, 40, first: 36),
                File("LogRecords2", OutputKind.Export, 45, 7),
                File("LogRecords2", OutputKind.Repair, 41, 6),
                File("Devices2", OutputKind.Snapshot, 50, 3),
                File("Users2", OutputKind.Snapshot, 0, 1),
                File("DeviceStatusInfo2", OutputKind.Snapshot, 99, 99),
            ];

            var carried = PendingCycleFinisher.Carrying(content, cycle, effects, files);

            Assert.Equal(new MarkerRuns(7, 45, Fingerprint(45)), carried.Runs["LogRecords2"]);
            // A lower tag than the one held keeps the one held.
            Assert.Equal(new MarkerRuns(3, 60, Fingerprint(60)), carried.Runs["Devices2"]);
            Assert.Equal(new MarkerRuns(1, 0, null), carried.Runs["Users2"]);
            Assert.Equal(new MarkerRuns(99, null, null), carried.Runs["DeviceStatusInfo2"]);
            Assert.Equal(50, carried.MaxPosition);
            Assert.Equal((42L, 41L, cycle.CycleId), (carried.LogNumber, carried.CycleNumber, carried.CycleId.Value));
            carried.ToBytes();

            var unreserved = content with { Runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) };
            Assert.Throws<InvalidOperationException>(() => PendingCycleFinisher.Carrying(unreserved, cycle, effects, files));
        }

        [Fact]
        public void TheMarker_TakesTheTagsFingerprint_FromARunThatBuiltFiles_ThoughAnotherWithTheTagBuiltNone()
        {
            var content = Content(new Dictionary<string, MarkerRuns>(StringComparer.Ordinal) { ["StatusData2"] = new MarkerRuns(5, null, null) });
            var cycle = new PendingCycleRow(41, Guid.NewGuid(), 42, content.Generation, content.GenerationToken, "v1", "{}", "{}");
            // Run 4 read nothing more this cycle, so it read no manifest row; run 5, with the same tag, built a file.
            var effects = new CycleEffects([], [],
            [
                new RunEffect("StatusData2", 4, RunState.Done, null, 3, new DateTime(2025, 3, 1), 10, 70, null),
                new RunEffect("StatusData2", 5, RunState.Running, null, 2, new DateTime(2025, 2, 1), 4, 70, Fingerprint(70)),
            ]);

            var carried = PendingCycleFinisher.Carrying(content, cycle, effects, [File("StatusData2", OutputKind.Export, 70, 5)]);

            Assert.Equal(new MarkerRuns(5, 70, Fingerprint(70)), carried.Runs["StatusData2"]);
        }
    }
}
