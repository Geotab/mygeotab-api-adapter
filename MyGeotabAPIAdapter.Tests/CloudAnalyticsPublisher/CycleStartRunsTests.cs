using Microsoft.Extensions.Time.Testing;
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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The runs a cycle registers at its start: the snapshots due on an interval and the repairs the purge summaries need,
    /// in one swap, each summary deleted with its repairs; summaries that need no repair deleted without a swap; a
    /// switched-off table's summaries and writer gaps deleted without a swap, its skipped key the lowest of their keys;
    /// nothing written when nothing is due. A summary is
    /// judged by the cursors the last successful start read: one of batches the build passed over unread is repaired
    /// though at or below the cursor; so is every one after the publisher's start; and a failed registration leaves them
    /// to the last successful start's cursors. A crash after the swap leaves the summaries, which the next start
    /// registers under new numbers.
    /// </summary>
    public sealed class CycleStartRunsTests : IDisposable
    {
        static readonly DateTime Now = new(2026, 10, 23, 9, 30, 0, DateTimeKind.Utc);
        static readonly TimeSpan Hour = TimeSpan.FromHours(1);
        static readonly DateTime StampMin = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-cycle-start-runs-tests", Guid.NewGuid().ToString("N"));
        readonly InMemoryPublisherState state = new();
        readonly InMemorySourceState source = new() { DatabaseUtcNow = Now };
        readonly FakeTimeProvider clock = new(new DateTimeOffset(Now));
        readonly MarkerStore markers;

        public CycleStartRunsTests()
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

        static readonly IReadOnlyList<string> AllOn = TableDeclarations.All.Select(table => table.TableName).ToList();

        CycleStartRuns StartRuns(TestCycleFaults faults, IReadOnlyList<string> switchedOn = null, params (string Table, TimeSpan Interval)[] intervals) =>
            StartRuns(faults, new WriterGapWatch(source, state, 30, clock), switchedOn, intervals);

        CycleStartRuns StartRuns(TestCycleFaults faults, WriterGapWatch writerGaps, IReadOnlyList<string> switchedOn = null, params (string Table, TimeSpan Interval)[] intervals) =>
            new(state, new RunRegistrar(state, state, markers, faults), new IntervalSnapshots(state, intervals.ToDictionary(entry => entry.Table, entry => entry.Interval, StringComparer.Ordinal), clock), writerGaps, switchedOn ?? AllOn);

        Task<MarkerRead> MarkerAsync() => markers.CreateAsync(GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", 20261023093000, GenerationTokens.Create(), "first publish", Now), Token);

        static DateTime Key(int day) => new(2026, 9, day, 0, 0, 0, DateTimeKind.Utc);

        // A summary of LogRecords2's stream over two key windows, its key ranges as the adapter's safety net writes them.
        long AddLogRecordsSummary(long firstId, long lastId) =>
            state.AddPurgeSummary(new PurgeSummaryRow(0, "LogRecords2", "LogRecordProcessor2", firstId, lastId, 3, 1200, StampMin, StampMin.AddHours(2), Key(1), Key(9),
                GcapManifestPurger.FormatKeyRanges([(Key(1), Key(2)), (Key(8), Key(9))])));

        async Task SetCursorAsync(string tableName, long id)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, new ManifestFingerprint(id, Now.AddMinutes(-10), Now.AddMinutes(-9), 10))], []), Token);
        }

        [Fact]
        public async Task WithNothingDue_AndNoSummary_TheMarkerIsLeftAsItWas_AndNothingIsWritten()
        {
            state.SetPublishedTable("DiagnosticIds2", true, lastSnapshotStartedUtc: Now.AddMinutes(-59));
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults, null, ("DiagnosticIds2", Hour)).RegisterAsync(marker, Token)).Marker);

            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(faults.Points);
            Assert.Contains(nameof(IPublisherStateStore.ReadPurgeSummariesAsync), state.Calls);
            Assert.DoesNotContain(nameof(IPublisherStateStore.RegisterRunsAsync), state.Calls);
            Assert.Empty(state.ExportRuns);
        }

        [Fact]
        public async Task TheDueSnapshots_AndTheSummariesRepairs_AreRegisteredInOneSwap_EachSummaryDeletedWithItsRepairs()
        {
            // LogRecords2's stream consumed through 40, Devices2's through 5.
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            await SetCursorAsync("Devices2", 5);
            var logRecords = AddLogRecordsSummary(41, 45);
            var devices = state.AddPurgeSummary(new PurgeSummaryRow(0, "Devices2", "DeviceProcessor2", 6, 7, 2, 30, StampMin, StampMin.AddMinutes(5), null, null, null));
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();

            var registered = (await StartRuns(faults, null, ("DiagnosticIds2", Hour)).RegisterAsync(marker, Token)).Marker;

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered], faults.Points);
            Assert.Equal(registered.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(state.PurgeSummaryRows);
            var numbers = registered.Content.Runs;
            Assert.Equal(
            [
                ("DiagnosticIds2", RunKind.Snapshot, RunReasons.Interval, numbers["DiagnosticIds2"].LastRunNumber, (long)numbers["DiagnosticIds2"].LastRunNumber, (DateTime?)null, (DateTime?)null, (DateTime?)null),
                ("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, numbers["LogRecords2"].LastRunNumber - 1, 45L, Key(1), Key(2), StampMin),
                ("LogRecords2", RunKind.Repair, RunReasons.PurgeSummary, numbers["LogRecords2"].LastRunNumber, 45L, Key(8), Key(9), StampMin),
                ("Devices2", RunKind.Repair, RunReasons.PurgeSummary, numbers["Devices2"].LastRunNumber, 7L, null, null, StampMin),
            ],
                state.ExportRuns.Select(run => (run.TableName, run.Kind, run.Reason, run.RunNumber, run.PositionTag, run.KeyMin, run.KeyMax, run.StampMin)));
            // The first of a summary's repairs carries its details; its other windows' don't.
            var repairs = state.ExportRuns.Where(run => run.Kind == RunKind.Repair).ToList();
            Assert.Equal([logRecords, null, devices], repairs.Select(run => run.GapDetail == null ? (long?)null : JsonDocument.Parse(run.GapDetail).RootElement.GetProperty("summary").GetInt64()));
            Assert.All(state.ExportRuns, run => Assert.Equal(RunState.Registered, run.State));
        }

        [Fact]
        public async Task SummariesThatNeedNoRepair_AreDeletedWithoutASwap()
        {
            // One whose batches were all at or below the cursor when the last start read it; one of a partitioned table
            // with no keys.
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 45);
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();
            var startRuns = StartRuns(faults);
            Assert.Same(marker, (await startRuns.RegisterAsync(marker, Token)).Marker);
            AddLogRecordsSummary(41, 45);
            state.AddPurgeSummary(new PurgeSummaryRow(0, "StatusData2", "StatusDataProcessor2", 50, 52, 3, 0, StampMin, StampMin, null, null, null));

            Assert.Same(marker, (await startRuns.RegisterAsync(marker, Token)).Marker);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Empty(state.ExportRuns);
            Assert.Empty(faults.Points);
            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
        }

        [Fact]
        public async Task ASummaryOfBatchesTheBuildPassedOver_IsRepaired_ThoughAtOrBelowTheCursor()
        {
            // A start reads the cursor at 40. The safety net then purges 41 to 45 unread, so the build reads 46 to 50 and
            // the cursor passes the purged ids; their summary is there at the next start.
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            var marker = await MarkerAsync();
            var startRuns = StartRuns(new TestCycleFaults());
            Assert.Same(marker, (await startRuns.RegisterAsync(marker, Token)).Marker);
            await SetCursorAsync("LogRecords2", 50);
            AddLogRecordsSummary(41, 45);

            await startRuns.RegisterAsync(marker, Token);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal([(Key(1), Key(2)), (Key(8), Key(9))], state.ExportRuns.Select(run => (run.KeyMin.Value, run.KeyMax.Value)));
            Assert.All(state.ExportRuns, run => Assert.Equal((RunReasons.PurgeSummary, 50L), (run.Reason, run.PositionTag)));
        }

        [Fact]
        public async Task AStartThatRegistersRuns_KeepsItsCursors_ToJudgeTheSummariesTheNextFinds()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 45);
            state.AddPurgeSummary(new PurgeSummaryRow(0, "Devices2", "DeviceProcessor2", 6, 7, 2, 30, StampMin, StampMin.AddMinutes(5), null, null, null));
            var startRuns = StartRuns(new TestCycleFaults());
            var registered = (await startRuns.RegisterAsync(await MarkerAsync(), Token)).Marker;
            Assert.Equal(["Devices2"], state.ExportRuns.Select(run => run.TableName));
            AddLogRecordsSummary(41, 45);

            await startRuns.RegisterAsync(registered, Token);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal(["Devices2"], state.ExportRuns.Select(run => run.TableName));
        }

        [Fact]
        public async Task AfterThePublishersStart_EverySummaryIsRepaired_EvenAtOrBelowTheCursor()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 45);
            AddLogRecordsSummary(41, 45);

            await StartRuns(new TestCycleFaults()).RegisterAsync(await MarkerAsync(), Token);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal(["LogRecords2", "LogRecords2"], state.ExportRuns.Select(run => run.TableName));
        }

        [Fact]
        public async Task AFailedRegistration_LeavesTheSummariesToBeJudgedByTheLastSuccessfulStart()
        {
            // A start reads the cursor at 40; the build passes the purged 41 to 45; the next start fails as it registers
            // their repairs, so the one after still judges them by 40.
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            var faults = new TestCycleFaults();
            var startRuns = StartRuns(faults);
            await startRuns.RegisterAsync(await MarkerAsync(), Token);
            await SetCursorAsync("LogRecords2", 50);
            AddLogRecordsSummary(41, 45);
            faults.CrashAt = FaultPoint.RunsReserved;
            var before = await markers.ReadAsync(Token);
            await Assert.ThrowsAsync<SimulatedCrashException>(() => startRuns.RegisterAsync(before, Token));
            Assert.Single(state.PurgeSummaryRows);

            faults.CrashAt = null;
            await startRuns.RegisterAsync(await markers.ReadAsync(Token), Token);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal([3, 4], state.ExportRuns.Select(run => run.RunNumber));
        }

        [Fact]
        public async Task ASwitchedOffTablesSummaries_AreDeletedWithoutASwap_TheirLowestKeyKept()
        {
            state.SetPublishedTable("LogRecords2", false, Key(4));
            AddLogRecordsSummary(41, 45);
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults, AllOn.Where(table => table != "LogRecords2").ToList()).RegisterAsync(marker, Token)).Marker);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Empty(state.ExportRuns);
            Assert.Empty(faults.Points);
            Assert.Equal(Key(1), state.PublishedTable("LogRecords2").SkippedKeyMin);
        }

        [Fact]
        public async Task ASwitchedOffTablesWriterGaps_AreDeletedWithoutASwap_EachTablesKeyTheLowerOfItsGapsAndSummaries()
        {
            // LogRecords2's summary keyed below its writer gap's key start; StatusData2's writer gap alone.
            state.SetPublishedTable("LogRecords2", false, null);
            state.SetPublishedTable("StatusData2", false, null);
            AddLogRecordsSummary(41, 45);
            state.AddWriterGap(new WriterGapRow(0, "LogRecordProcessor2", "LogRecords2", "ADAPTER-2", StampMin.AddDays(40), StampMin.AddDays(40).AddHours(1)));
            state.AddWriterGap(new WriterGapRow(0, "StatusDataProcessor2", "StatusData2", "ADAPTER-2", StampMin, StampMin.AddHours(1)));
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults, AllOn.Where(table => table is not ("LogRecords2" or "StatusData2")).ToList()).RegisterAsync(marker, Token)).Marker);

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Empty(state.WriterGapRows);
            Assert.Empty(state.ExportRuns);
            Assert.Empty(faults.Points);
            Assert.Equal((Key(1), StampMin - Margin - TimeSpan.FromDays(30)), (state.PublishedTable("LogRecords2").SkippedKeyMin, state.PublishedTable("StatusData2").SkippedKeyMin));
        }

        [Fact]
        public async Task AWriterGapsRepair_IsRegisteredInTheSameSwap_AndItsRowDeletedWithIt()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            AddLogRecordsSummary(41, 45);
            state.AddWriterGap(new WriterGapRow(0, "StatusDataProcessor2", "StatusData2", "ADAPTER-2", StampMin, StampMin.AddHours(1)));
            var marker = await MarkerAsync();
            var faults = new TestCycleFaults();

            var registered = (await StartRuns(faults, null, ("DiagnosticIds2", Hour)).RegisterAsync(marker, Token)).Marker;

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered], faults.Points);
            Assert.Empty(state.WriterGapRows);
            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal(["DiagnosticIds2", "LogRecords2", "LogRecords2", "StatusData2"], state.ExportRuns.Select(run => run.TableName));
            var gap = state.ExportRuns[^1];
            Assert.Equal(
                (RunKind.Repair, RunReasons.WriterGap, 0L, StampMin - Margin, StampMin.AddHours(1) + Margin, StampMin - Margin - TimeSpan.FromDays(30), registered.Content.Runs["StatusData2"].LastRunNumber),
                (gap.Kind, gap.Reason, gap.PositionTag, gap.StampMin.Value, gap.StampMax.Value, gap.KeyMin.Value, gap.RunNumber));
        }

        static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);

        [Fact]
        public async Task AWriterGapEndingAnOpenRepair_ChangesItsBounds_WithoutASwap()
        {
            var marker = await MarkerAsync();
            var detail = new WriterGapDetail("LogRecordProcessor2", "ADAPTER-2", WriterGapDetail.Observed, StampMin, StampMin.AddMinutes(5), null, 30).ToJson();
            await state.RegisterRunsAsync([new NewExportRun(new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap, KeyMin: StampMin - Margin - TimeSpan.FromDays(30), StampMin: StampMin - Margin, GapDetail: detail), 1, marker.Content.Generation, 0)], Token);
            state.AddWriterGap(new WriterGapRow(0, "LogRecordProcessor2", "LogRecords2", "ADAPTER-2", StampMin, StampMin.AddHours(1)));
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults).RegisterAsync(marker, Token)).Marker);

            Assert.Empty(faults.Points);
            Assert.Equal(marker.StoreVersion, (await markers.ReadAsync(Token)).StoreVersion);
            Assert.Empty(state.WriterGapRows);
            var run = Assert.Single(state.ExportRuns);
            Assert.Equal((StampMin - Margin, StampMin.AddHours(1) + Margin, StampMin.AddHours(1) + Margin + TimeSpan.FromDays(1), RunState.Registered), (run.StampMin.Value, run.StampMax.Value, run.KeyMax.Value, run.State));
            Assert.Equal(WriterGapDetail.EndedByRow, WriterGapDetail.Parse(run.GapDetail).EndedBy);
        }

        [Fact]
        public async Task AWriterGapAnEndedRepairReads_IsDeletedAlone_WithoutASwap()
        {
            var marker = await MarkerAsync();
            var detail = new WriterGapDetail("LogRecordProcessor2", "ADAPTER-2", WriterGapDetail.FromRow, StampMin, StampMin.AddHours(1), WriterGapDetail.EndedByRow, 30).ToJson();
            await state.RegisterRunsAsync([new NewExportRun(new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap, KeyMin: StampMin.AddDays(-31), KeyMax: StampMin.AddHours(2), StampMin: StampMin - Margin, StampMax: StampMin.AddHours(2), GapDetail: detail), 1, marker.Content.Generation, 0)], Token);
            state.AddWriterGap(new WriterGapRow(0, "LogRecordProcessor2", "LogRecords2", "ADAPTER-2", StampMin, StampMin.AddHours(1)));
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults).RegisterAsync(marker, Token)).Marker);

            Assert.Empty(state.WriterGapRows);
            Assert.Equal(StampMin.AddHours(2), Assert.Single(state.ExportRuns).StampMax);
            Assert.Empty(faults.Points);
        }

        [Fact]
        public async Task AnAnnouncedWrite_EndsTheOpenRepair_WithoutASwap()
        {
            var marker = await MarkerAsync();
            var detail = new WriterGapDetail("LogRecordProcessor2", "ADAPTER-2", WriterGapDetail.Observed, StampMin, StampMin.AddMinutes(5), null, 30).ToJson();
            await state.RegisterRunsAsync([new NewExportRun(new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap, KeyMin: StampMin - Margin - TimeSpan.FromDays(30), StampMin: StampMin - Margin, GapDetail: detail), 1, marker.Content.Generation, 0)], Token);
            source.TrackingRows.Add(new TrackingRow("LogRecordProcessor2", "ADAPTER-1", StampMin.AddHours(1)));
            state.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, StampMin.AddHours(1), Now, null, Now));
            var faults = new TestCycleFaults();

            Assert.Same(marker, (await StartRuns(faults).RegisterAsync(marker, Token)).Marker);

            Assert.Equal(StampMin.AddHours(1) + Margin, Assert.Single(state.ExportRuns).StampMax);
            Assert.Empty(faults.Points);
        }

        [Fact]
        public async Task ACyclesObservations_AreKept_WhenItRegistersRuns()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            await SetCursorAsync("LogRecords2", 40);
            source.TrackingRows.Add(new TrackingRow("StatusDataProcessor2", "ADAPTER-2", StampMin.AddMinutes(20)));
            state.AddWriterStatus(new WriterStatusRow("StatusDataProcessor2", "ADAPTER-1", true, StampMin, Now, null, Now));
            var startRuns = StartRuns(new TestCycleFaults(), new WriterGapWatch(source, state, 30, clock));
            AddLogRecordsSummary(41, 45);
            var first = (await startRuns.RegisterAsync(await MarkerAsync(), Token)).Marker;
            Assert.Equal(["LogRecords2", "LogRecords2"], state.ExportRuns.Select(run => run.TableName));

            AddLogRecordsSummary(46, 50);
            await startRuns.RegisterAsync(first, Token);

            Assert.Equal(["LogRecords2", "LogRecords2", "LogRecords2", "LogRecords2", "StatusData2"], state.ExportRuns.Select(run => run.TableName));
            Assert.Equal(RunReasons.WriterGap, state.ExportRuns[^1].Reason);
        }

        [Fact]
        public async Task ACrashAfterTheSwap_LeavesTheWriterGaps_WhichTheNextStartRegisters()
        {
            state.AddWriterGap(new WriterGapRow(0, "LogRecordProcessor2", "LogRecords2", "ADAPTER-2", StampMin, StampMin.AddHours(1)));
            var marker = await MarkerAsync();

            await Assert.ThrowsAsync<SimulatedCrashException>(() => StartRuns(new TestCycleFaults { CrashAt = FaultPoint.RunsReserved }).RegisterAsync(marker, Token));
            Assert.Single(state.WriterGapRows);
            Assert.Empty(state.ExportRuns);

            await StartRuns(new TestCycleFaults()).RegisterAsync(await markers.ReadAsync(Token), Token);

            Assert.Empty(state.WriterGapRows);
            Assert.Equal([2], state.ExportRuns.Select(run => run.RunNumber));
        }

        [Fact]
        public async Task ACrashAfterTheSwap_LeavesTheSummaries_WhichTheNextStartRegistersUnderNewNumbers()
        {
            AddLogRecordsSummary(41, 45);
            var marker = await MarkerAsync();
            var crashing = new TestCycleFaults { CrashAt = FaultPoint.RunsReserved };

            await Assert.ThrowsAsync<SimulatedCrashException>(() => StartRuns(crashing).RegisterAsync(marker, Token));
            Assert.Single(state.PurgeSummaryRows);
            Assert.Empty(state.ExportRuns);
            var reserved = await markers.ReadAsync(Token);
            Assert.Equal(2, reserved.Content.Runs["LogRecords2"].LastRunNumber);

            var registered = (await StartRuns(new TestCycleFaults()).RegisterAsync(reserved, Token)).Marker;

            Assert.Empty(state.PurgeSummaryRows);
            Assert.Equal([3, 4], state.ExportRuns.Select(run => run.RunNumber));
            Assert.Equal(4, registered.Content.Runs["LogRecords2"].LastRunNumber);
        }
    }
}
