using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The writer-gap rule on recorded rows: a write unannounced at two cycles running opens a repair per switched-on
    /// table, from the last announced stamp less the margin, its keys the lookback before; a writer gap opens and ends one
    /// at once, or ends the open one; an announced write, or an hour without a change, ends it; what an ended repair reads
    /// opens nothing; a disabled copy's start, a distributed deployment, skew, a clean stop and a crash open nothing; the
    /// maintenance service and a stale status get warnings. A switched-off table gets no repair: its writer gaps are
    /// deleted, and a partitioned table's skipped key is lowered to where the repair's keys would have started, a write
    /// found unannounced only when that's below the key.
    /// </summary>
    public sealed class WriterGapsTests
    {
        const string LogRecords = "LogRecords2";
        const string LogService = "LogRecordProcessor2";
        const string DvirService = "DVIRLogProcessor2";
        const long Generation = 20261023093000;
        static readonly DateTime S0 = new(2026, 10, 23, 8, 0, 0, DateTimeKind.Utc);
        static readonly DateTime S1 = S0.AddMinutes(20);
        static readonly DateTime S2 = S0.AddMinutes(40);
        static readonly DateTime Now = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);
        static readonly TimeSpan Margin = TimeSpan.FromMinutes(15);
        static readonly TimeSpan Lookback = TimeSpan.FromDays(30);
        static readonly TimeSpan Tick = TimeSpan.FromTicks(1);
        // How far past an ended gap's end its repair reads keys: a device clock ahead keys a row later than its stamp.
        static readonly TimeSpan FutureKeys = TimeSpan.FromDays(1);
        static readonly IReadOnlyList<string> AllOn = TableDeclarations.All.Select(table => table.TableName).ToList();

        readonly FakeTimeProvider clock = new();
        readonly List<TrackingRow> tracking = [];
        readonly List<WriterStatusRow> statuses = [];
        readonly List<WriterGapRow> rows = [];
        readonly List<ExportRunRow> repairs = [];
        readonly Dictionary<string, DateTime?> skippedKeys = [];
        IReadOnlyCollection<string> switchedOn = AllOn;
        DateTime databaseUtcNow = Now;
        IReadOnlyDictionary<string, TrackingObservation> observations = new Dictionary<string, TrackingObservation>();

        WriterGapPlan Cycle()
        {
            var plan = WriterGaps.Plan(new WriterGapInputs(tracking, statuses, rows, repairs, switchedOn, 30, databaseUtcNow, skippedKeys), observations, clock, clock.GetTimestamp());
            observations = plan.Observations;
            return plan;
        }

        // Two cycles a minute apart, as the cadence runs them: the second's plan.
        WriterGapPlan TwoCycles()
        {
            Cycle();
            clock.Advance(TimeSpan.FromMinutes(1));
            return Cycle();
        }

        void Writes(string service, DateTime stamp, string machine = "ADAPTER-2")
        {
            tracking.RemoveAll(row => row.ServiceId == service);
            tracking.Add(new TrackingRow(service, machine, stamp));
        }

        void Announces(string service, DateTime? stamp, string machine = "ADAPTER-1", bool enabled = true, DateTime? heartbeat = null, DateTime? stopped = null)
        {
            statuses.Add(new WriterStatusRow(service, machine, enabled, stamp, heartbeat ?? Now.AddMinutes(-1), stopped, heartbeat ?? Now.AddMinutes(-1)));
        }

        static string Detail(string found, DateTime? announced, DateTime unannounced, string endedBy = null, string service = LogService, string machine = "ADAPTER-2") =>
            new WriterGapDetail(service, machine, found, announced, unannounced, endedBy, 30).ToJson();

        static ExportRunRow Repair(int number, DateTime stampMin, DateTime? stampMax = null, RunState state = RunState.Registered, string table = LogRecords, bool keyed = true, string detail = null) =>
            new(table, number, RunKind.Repair, RunReasons.WriterGap, null, Generation, state == RunState.Registered ? 0 : 77, null,
                keyed ? stampMin - Lookback : null, keyed ? stampMax : null, stampMin, stampMax, null, null, 1, 0, state, Now, null, detail ?? Detail(WriterGapDetail.Observed, S0, S1));

        static RunRequest Open(string table, DateTime from, string detail, bool keyed = true) =>
            new(table, RunKind.Repair, RunReasons.WriterGap, KeyMin: keyed ? from - Lookback : null, StampMin: from, GapDetail: detail);

        static RunRequest Ended(string table, DateTime from, DateTime to, string detail, bool keyed = true) =>
            new(table, RunKind.Repair, RunReasons.WriterGap, KeyMin: keyed ? from - Lookback : null, KeyMax: keyed ? to + FutureKeys : null, StampMin: from, StampMax: to, GapDetail: detail);

        [Fact]
        public void AWriteUnannouncedAtTwoCyclesRunning_OpensARepairPerSwitchedOnTable_FromTheLastAnnouncedStamp()
        {
            Announces(DvirService, S0.AddHours(-1), "ADAPTER-3", heartbeat: S0.AddHours(-1), stopped: S0.AddHours(-1));
            Announces(DvirService, S0);
            Writes(DvirService, S1);
            var first = Cycle();
            Assert.Empty(first.Requests);
            Assert.Empty(first.Notices);
            Assert.True(observations[DvirService].Unannounced);

            // Still writing unannounced: a new stamp, and the gap opens.
            clock.Advance(TimeSpan.FromMinutes(1));
            Writes(DvirService, S2);
            var second = Cycle();

            var detail = Detail(WriterGapDetail.Observed, S0, S2, service: DvirService);
            Assert.Equal(new[] { "DVIRLogs2", "DVIRDefects2", "DVIRDefectRemarks2" }.Select(table => Open(table, S0 - Margin, detail)), second.Requests);
            Assert.Empty(second.ConsumedRowIds);
            Assert.Empty(second.BoundsChanges);
            Assert.Equal(["open:DVIRLogs2", "open:DVIRDefects2", "open:DVIRDefectRemarks2"], second.Notices.Select(notice => notice.Key));
            Assert.Contains($"its tracking row's stamp, {MarkerContentTime(S2)}", second.Notices[0].Message);
            Assert.Contains($"holds DVIRLogs2's partitions from {MarkerContentTime(S0 - Margin - Lookback)} against retirement", second.Notices[0].Message);
        }

        static string MarkerContentTime(DateTime time) => CloudAnalyticsPublisher.Generations.MarkerContent.FormatTime(time);

        [Fact]
        public void AWriteUnannouncedOnce_OpensNothing_AndTheCountStartsAgain()
        {
            Announces(LogService, S0);
            Writes(LogService, S1);
            Cycle();
            // The copy's own start finished: the stamp is announced now.
            statuses.Add(new WriterStatusRow(LogService, "ADAPTER-2", true, S1, Now, null, Now));
            Assert.Empty(Cycle().Requests);
            Assert.False(observations[LogService].Unannounced);
            Writes(LogService, S2);
            Assert.Empty(Cycle().Requests);
            Assert.NotEmpty(Cycle().Requests);
        }

        [Fact]
        public void ADisabledCopysStart_ADistributedDeployment_Skew_ACleanStopAndACrash_OpenNothing()
        {
            // A disabled copy's start refresh, announced in the same transaction.
            Writes("StatusDataProcessor2", S1, "ADAPTER-3");
            Announces("StatusDataProcessor2", S1, "ADAPTER-3", enabled: false);
            // Two machines, the service enabled on one and disabled on the other: each service's stamp is one of its
            // own rows', whatever another copy announced before.
            Writes(LogService, S1, "ADAPTER-1");
            Announces(LogService, S1, "ADAPTER-1");
            Announces(LogService, S0, "ADAPTER-2", enabled: false);
            Writes("FaultDataProcessor2", S2, "ADAPTER-2");
            Announces("FaultDataProcessor2", S2, "ADAPTER-2");
            // A host's clock two hours ahead of the database's: equality, not order.
            Writes("DeviceProcessor2", Now.AddHours(2), "ADAPTER-4");
            Announces("DeviceProcessor2", Now.AddHours(2), "ADAPTER-4");
            // A clean stop, and a crash: both announced their last write.
            Writes("TripProcessor2", S1, "ADAPTER-5");
            Announces("TripProcessor2", S1, "ADAPTER-5", heartbeat: S1, stopped: S1.AddMinutes(1));
            Writes("UserProcessor2", S1, "ADAPTER-6");
            Announces("UserProcessor2", S1, "ADAPTER-6", heartbeat: Now.AddMinutes(-30));

            var plan = TwoCycles();

            Assert.Empty(plan.Requests);
            Assert.Empty(plan.BoundsChanges);
            Assert.All(observations.Values, observation => Assert.False(observation.Unannounced));
            // The crashed copy's status is stale; nothing else stands.
            Assert.Equal(["stale:UserProcessor2:ADAPTER-6"], plan.Notices.Select(notice => notice.Key));
        }

        [Fact]
        public void WriterGaps_OpenAndEndARepairAtOnce_WithNoObservation()
        {
            // Two copies' starts found the gap: the repair takes in both, under the later one's machine.
            rows.Add(new WriterGapRow(7, LogService, LogRecords, "ADAPTER-2", S0, S1));
            rows.Add(new WriterGapRow(8, LogService, LogRecords, "ADAPTER-3", S0, S1.AddMinutes(1)));

            var plan = Cycle();

            var end = S1.AddMinutes(1) + Margin;
            Assert.Equal([Ended(LogRecords, S0 - Margin, end, Detail(WriterGapDetail.FromRow, S0, S1.AddMinutes(1), WriterGapDetail.EndedByRow, machine: "ADAPTER-3"))], plan.Requests);
            Assert.Equal([7L, 8L], plan.ConsumedRowIds);
            Assert.Empty(plan.BoundsChanges);
            Assert.Equal(["row:7"], plan.Notices.Select(notice => notice.Key));
            Assert.Contains($"unannounced on ADAPTER-3, up to {MarkerContentTime(S1.AddMinutes(1))}", plan.Notices[0].Message);
            Assert.Contains($"from {MarkerContentTime(S0 - Margin)} to {MarkerContentTime(end)}", plan.Notices[0].Message);
            Assert.Empty(plan.Observations);
        }

        [Fact]
        public void WriterGaps_EndTheOpenRepair_AndLowerItsStartIfTheyCallForIt()
        {
            // The open repair saw a later unannounced stamp than the writer gaps give, on a host whose clock runs ahead.
            repairs.Add(Repair(4, S0 - Margin, detail: Detail(WriterGapDetail.Observed, S0, S2.AddMinutes(10))));
            rows.Add(new WriterGapRow(8, LogService, LogRecords, "ADAPTER-2", S0.AddHours(-1), S2));
            rows.Add(new WriterGapRow(9, LogService, LogRecords, "ADAPTER-2", S0, S1));

            var plan = Cycle();

            var start = S0.AddHours(-1) - Margin;
            Assert.Empty(plan.Requests);
            Assert.Equal([new RepairBoundsChange(LogRecords, 4, start, start - Lookback, S2 + Margin, S2 + Margin + FutureKeys, Detail(WriterGapDetail.Observed, S0.AddHours(-1), S2.AddMinutes(10), WriterGapDetail.EndedByRow))], plan.BoundsChanges);
            Assert.Equal([8L, 9L], plan.ConsumedRowIds);
            Assert.DoesNotContain(plan.Notices, notice => notice.Key == "open:LogRecords2");
        }

        [Fact]
        public void WriterGapsWhollyBeforeTheOpenRepairsStart_AreAGapOfTheirOwn()
        {
            repairs.Add(Repair(4, S2 - Margin, detail: Detail(WriterGapDetail.Observed, S2, S2)));
            rows.Add(new WriterGapRow(3, LogService, LogRecords, "ADAPTER-2", S0.AddHours(-2), S2 - Margin - Margin - Tick));

            var plan = Cycle();

            Assert.Empty(plan.BoundsChanges);
            Assert.Equal([Ended(LogRecords, S0.AddHours(-2) - Margin, S2 - Margin - Tick, Detail(WriterGapDetail.FromRow, S0.AddHours(-2), S2 - Margin - Margin - Tick, WriterGapDetail.EndedByRow))], plan.Requests);
            Assert.Equal(["row:3", "open:LogRecords2"], plan.Notices.Select(notice => notice.Key));

            // Reaching the open repair's start, they end it.
            rows[0] = rows[0] with { UnannouncedUtc = S2 - Margin - Margin };
            Assert.Equal([4], Cycle().BoundsChanges.Select(change => change.RunNumber));
        }

        [Fact]
        public void AWriterGapAnEndedOrDoneRepairReads_IsDeletedWithoutARun_ButNotOneAnAbandonedRepairRead()
        {
            var ended = Repair(2, S0 - Margin, S1 + Margin);
            var done = Repair(3, S1, S2 + Margin, RunState.Done);
            repairs.AddRange([ended, done, Repair(5, S0.AddHours(-2), S2.AddHours(2), RunState.Abandoned)]);
            // Within the ended one's stamps, the margins included; within the done one's; one tick past the ended one's.
            rows.Add(new WriterGapRow(1, LogService, LogRecords, "ADAPTER-2", S0, S1));
            rows.Add(new WriterGapRow(2, LogService, LogRecords, "ADAPTER-2", S1 + Margin, S2));
            rows.Add(new WriterGapRow(3, LogService, LogRecords, "ADAPTER-2", S0, S1 + Tick));

            var plan = Cycle();

            Assert.Equal([(rows[0], ended), (rows[1], done)], plan.Covered);
            Assert.Equal([1L, 2L, 3L], plan.ConsumedRowIds);
            Assert.Equal([Ended(LogRecords, S0 - Margin, S1 + Tick + Margin, Detail(WriterGapDetail.FromRow, S0, S1 + Tick, WriterGapDetail.EndedByRow))], plan.Requests);
            Assert.Equal(["row:3"], plan.Notices.Select(notice => notice.Key));
        }

        [Fact]
        public void AnAnnouncedWrite_EndsTheOpenRepair_AtItsStampPlusTheMargin()
        {
            repairs.Add(Repair(4, S0 - Margin));
            Writes(LogService, S2);
            Announces(LogService, S2);

            var plan = Cycle();

            Assert.Equal([new RepairBoundsChange(LogRecords, 4, S0 - Margin, S0 - Margin - Lookback, S2 + Margin, S2 + Margin + FutureKeys, Detail(WriterGapDetail.Observed, S0, S1, WriterGapDetail.EndedByAnnouncement))], plan.BoundsChanges);
            Assert.Empty(plan.Requests);
            Assert.Empty(plan.Notices);
        }

        [Fact]
        public void AStampUnchangedForAnHour_EndsTheOpenRepair_AndAChangeStartsTheHourAgain()
        {
            repairs.Add(Repair(4, S0 - Margin));
            Announces(LogService, S0);
            Writes(LogService, S1);
            Assert.Empty(Cycle().BoundsChanges);
            clock.Advance(TimeSpan.FromMinutes(30));
            Writes(LogService, S2);
            Assert.Empty(Cycle().BoundsChanges);
            clock.Advance(TimeSpan.FromMinutes(60) - Tick);
            var waiting = Cycle();
            Assert.Empty(waiting.BoundsChanges);
            Assert.Equal(["open:LogRecords2"], waiting.Notices.Select(notice => notice.Key));
            Assert.Contains("run 4 of LogRecords2 is still open", waiting.Notices[0].Message);

            clock.Advance(Tick);
            var plan = Cycle();

            Assert.Equal([new RepairBoundsChange(LogRecords, 4, S0 - Margin, S0 - Margin - Lookback, S2 + Margin, S2 + Margin + FutureKeys, Detail(WriterGapDetail.Observed, S0, S2, WriterGapDetail.EndedByQuiet))], plan.BoundsChanges);
            Assert.Empty(plan.Notices);
        }

        [Fact]
        public void AnUnannouncedWriteAnEndedRepairReads_OpensNoGap_ButOnePastItDoes()
        {
            repairs.Add(Repair(4, S0 - Margin, S1 + Margin));
            Announces(LogService, S0);
            Writes(LogService, S1);

            Assert.Empty(TwoCycles().Requests);
            Assert.False(observations[LogService].Unannounced);

            Writes(LogService, S1 + Tick);
            var plan = TwoCycles();
            Assert.Equal([Open(LogRecords, S0 - Margin, Detail(WriterGapDetail.Observed, S0, S1 + Tick))], plan.Requests);
        }

        [Fact]
        public void WithNothingAnnounced_TheStampsStartTheLookbackBeforeTheUnannouncedStamp()
        {
            Announces(LogService, null);
            Writes(LogService, S1);

            Assert.Equal([Open(LogRecords, S1 - Lookback - Margin, Detail(WriterGapDetail.Observed, null, S1))], TwoCycles().Requests);

            // A writer gap with nothing announced before it.
            rows.Add(new WriterGapRow(5, "StatusDataProcessor2", "StatusData2", "ADAPTER-2", null, S2));
            Assert.Equal([Ended("StatusData2", S2 - Lookback - Margin, S2 + Margin, Detail(WriterGapDetail.FromRow, null, S2, WriterGapDetail.EndedByRow, "StatusDataProcessor2"))], Cycle().Requests.Where(request => request.TableName == "StatusData2"));
        }

        [Fact]
        public void AReferenceTablesRepair_HasNoKeys()
        {
            Announces("DeviceProcessor2", S0);
            Writes("DeviceProcessor2", S1);

            Assert.Equal([Open("Devices2", S0 - Margin, Detail(WriterGapDetail.Observed, S0, S1, service: "DeviceProcessor2"), keyed: false)], TwoCycles().Requests);

            repairs.Add(Repair(1, S0 - Margin, table: "Devices2", keyed: false, detail: Detail(WriterGapDetail.Observed, S0, S1, service: "DeviceProcessor2")));
            statuses.Add(new WriterStatusRow("DeviceProcessor2", "ADAPTER-2", true, S1, Now, null, Now));
            Assert.Equal([new RepairBoundsChange("Devices2", 1, S0 - Margin, null, S1 + Margin, null, Detail(WriterGapDetail.Observed, S0, S1, WriterGapDetail.EndedByAnnouncement, "DeviceProcessor2"))], Cycle().BoundsChanges);

            // A writer gap of another reference table makes an ended repair with no keys either.
            rows.Add(new WriterGapRow(2, "UserProcessor2", "Users2", "ADAPTER-2", S0, S1));
            Assert.Equal([Ended("Users2", S0 - Margin, S1 + Margin, Detail(WriterGapDetail.FromRow, S0, S1, WriterGapDetail.EndedByRow, "UserProcessor2"), keyed: false)], Cycle().Requests);
        }

        [Fact]
        public void AnAbandonedRepair_IsNoOpenOne_SoTheGapOpensAnother()
        {
            repairs.Add(Repair(4, S0 - Margin, state: RunState.Abandoned));
            Announces(LogService, S0);
            Writes(LogService, S1);

            var plan = TwoCycles();

            Assert.Equal([Open(LogRecords, S0 - Margin, Detail(WriterGapDetail.Observed, S0, S1))], plan.Requests);
            Assert.Empty(plan.BoundsChanges);
        }

        [Fact]
        public void TheLatestTrackingRow_Counts_ShouldAHandEditLeaveTwo()
        {
            Announces(LogService, S0);
            Writes(LogService, S1);
            tracking.Add(new TrackingRow(LogService, "ADAPTER-1", S0));

            Assert.Single(TwoCycles().Requests);
        }

        [Fact]
        public void AWriterGapNamingAnotherServicesTable_IsLeft()
        {
            rows.Add(new WriterGapRow(1, "StatusDataProcessor2", LogRecords, "ADAPTER-2", S0, S1));

            var plan = Cycle();

            Assert.Empty(plan.ConsumedRowIds);
            Assert.Empty(plan.Requests);
        }

        [Fact]
        public void ATableWhoseEndedRepairReadsTheWrite_GetsNoOtherRepair_ButTheServicesOtherTablesDo()
        {
            repairs.Add(Repair(2, S0 - Margin, S1 + Margin, table: "DVIRLogs2", detail: Detail(WriterGapDetail.Observed, S0, S1, service: DvirService)));
            Announces(DvirService, S0);
            Writes(DvirService, S1);

            var plan = TwoCycles();

            Assert.True(observations[DvirService].Unannounced);
            Assert.Equal(["DVIRDefects2", "DVIRDefectRemarks2"], plan.Requests.Select(request => request.TableName));
        }

        [Fact]
        public void StampsOutOfOrder_AcrossHosts_StillMakeBoundsThatDontEndBeforeTheyStart()
        {
            // A writer gap whose announced stamp, from one host, is later than its unannounced one, from another.
            rows.Add(new WriterGapRow(1, LogService, LogRecords, "ADAPTER-2", S2.AddHours(1), S0));
            var request = Assert.Single(Cycle().Requests);
            Assert.Equal((S2.AddHours(1) - Margin, S2.AddHours(1) - Margin), (request.StampMin.Value, request.StampMax.Value));
            request.Validate();

            // A write announced at a stamp earlier than the open repair's start.
            rows.Clear();
            repairs.Add(Repair(4, S2 - Margin, detail: Detail(WriterGapDetail.Observed, S2, S2)));
            Writes(LogService, S0);
            Announces(LogService, S0);
            var change = Assert.Single(Cycle().BoundsChanges);
            Assert.Equal((S2 - Margin, S2 - Margin, S2 - Margin + FutureKeys), (change.StampMin, change.StampMax.Value, change.KeyMax.Value));
        }

        [Fact]
        public void AWriterGapsStampsOutOfOrder_AreReadOnlyByARepairThatTakesInTheirStart()
        {
            // Its stamps reduce to the announced one less the margin, after the ended repair's end.
            repairs.Add(Repair(5, S0.AddHours(-2), S0));
            rows.Add(new WriterGapRow(2, LogService, LogRecords, "ADAPTER-2", S0.AddHours(1), S0.AddHours(-1)));

            var plan = Cycle();

            Assert.Empty(plan.Covered);
            Assert.Equal([(S0.AddHours(1) - Margin, S0.AddHours(1) - Margin)], plan.Requests.Select(request => (request.StampMin.Value, request.StampMax.Value)));
        }

        [Fact]
        public void AnOpenRepairsKeys_NeverRise_UnderAShorterLookback()
        {
            // Registered when the lookback was 60 days.
            repairs.Add(Repair(4, S0 - Margin) with { KeyMin = S0 - Margin - TimeSpan.FromDays(60) });
            Writes(LogService, S2);
            Announces(LogService, S2);

            var change = Assert.Single(Cycle().BoundsChanges);

            Assert.Equal(S0 - Margin - TimeSpan.FromDays(60), change.KeyMin);
        }

        [Fact]
        public void AWriterGapsEndedRepair_ReadsTheWriteStillUnannounced_SoItOpensNoOther()
        {
            rows.Add(new WriterGapRow(1, LogService, LogRecords, "ADAPTER-2", S0, S1));
            Announces(LogService, S0);
            Writes(LogService, S1);

            var plan = TwoCycles();

            Assert.Equal([Ended(LogRecords, S0 - Margin, S1 + Margin, Detail(WriterGapDetail.FromRow, S0, S1, WriterGapDetail.EndedByRow))], plan.Requests);
            Assert.False(observations[LogService].Unannounced);
        }

        [Fact]
        public void ASwitchedOffTablesWriterGaps_AreDeletedWithoutARepair_APartitionedTablesKeyStartKept()
        {
            // LogRecords2, partitioned, and Devices2, a reference table, switched off.
            switchedOn = AllOn.Where(table => table is not (LogRecords or "Devices2")).ToList();
            rows.Add(new WriterGapRow(1, LogService, LogRecords, "ADAPTER-2", S0, S1));
            rows.Add(new WriterGapRow(2, LogService, LogRecords, "ADAPTER-2", null, S2));
            rows.Add(new WriterGapRow(3, "DeviceProcessor2", "Devices2", "ADAPTER-2", S0, S1));

            var plan = Cycle();

            Assert.Empty(plan.Requests);
            Assert.Equal([1L, 2L, 3L], plan.ConsumedRowIds.Order());
            // Where the repairs' keys would have started: the lookback before each row's stamps, which start at its
            // announced stamp less the margin, or with none announced, the lookback before its unannounced stamp.
            Assert.Equal([new TableEffect(LogRecords, S2 - Lookback - Margin - Lookback)], plan.SkippedKeys);
            Assert.Equal(3, plan.Skipped.Count);
            Assert.Contains(plan.Skipped, line => line.StartsWith("Deleted writer gap 3 of Devices2 (DeviceProcessor2, unannounced at ", StringComparison.Ordinal) && line.EndsWith("without a repair: Devices2 is switched off, and is snapshotted whole once it's switched back on.", StringComparison.Ordinal));
            Assert.Equal(2, plan.Skipped.Count(line => line.StartsWith("Deleted writer gap ", StringComparison.Ordinal) && line.Contains(" of LogRecords2 (LogRecordProcessor2, ", StringComparison.Ordinal) && line.Contains("LogRecords2 is switched off, so its export starts at or before ", StringComparison.Ordinal)));
        }

        [Fact]
        public void AServiceWritingOnlySwitchedOffTablesUnannounced_LowersTheirSkippedKey_OnlyWhenBelow()
        {
            switchedOn = AllOn.Where(table => table != LogRecords).ToList();
            Announces(LogService, S0);
            Writes(LogService, S1);
            Assert.Empty(Cycle().SkippedKeys);
            clock.Advance(TimeSpan.FromMinutes(1));

            // Found at the second cycle: no repair, and the key the repair's would have started at.
            var plan = Cycle();
            var key = S0 - Margin - Lookback;
            Assert.Empty(plan.Requests);
            Assert.Equal([new TableEffect(LogRecords, key)], plan.SkippedKeys);
            Assert.True(observations[LogService].Unannounced);
            Assert.Contains("LogRecords2 is switched off, so it gets no repair, and its export starts at or before ", Assert.Single(plan.Skipped), StringComparison.Ordinal);

            // Kept, or kept lower, it isn't written again; kept higher, it is.
            foreach (var (kept, lowered) in new[] { (key, false), (key - Tick, false), (key + Tick, true) })
            {
                skippedKeys[LogRecords] = kept;
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(lowered ? new[] { new TableEffect(LogRecords, key) } : [], Cycle().SkippedKeys);
            }
        }

        [Fact]
        public void AServiceWritingSwitchedOnAndOffTablesUnannounced_RepairsTheOnes_AndLowersTheOthersKey()
        {
            // And a reference table switched off, which keeps no key: switched back on, it's snapshotted whole.
            switchedOn = AllOn.Where(table => table is not ("DVIRDefects2" or "Devices2")).ToList();
            Announces(DvirService, S0);
            Writes(DvirService, S1);
            Announces("DeviceProcessor2", S0);
            Writes("DeviceProcessor2", S1);

            var plan = TwoCycles();

            Assert.Equal(["DVIRLogs2", "DVIRDefectRemarks2"], plan.Requests.Select(request => request.TableName));
            Assert.Equal([new TableEffect("DVIRDefects2", S0 - Margin - Lookback)], plan.SkippedKeys);
            Assert.True(observations["DeviceProcessor2"].Unannounced);
        }

        [Fact]
        public void TheMaintenanceService_WritingUnannouncedAtTwoCyclesRunning_GetsAWarning_AndNoRepair()
        {
            Announces("DatabaseMaintenanceService2", S0);
            Writes("DatabaseMaintenanceService2", S1, "ADAPTER-9");
            Assert.Empty(Cycle().Notices);
            clock.Advance(TimeSpan.FromMinutes(1));

            var plan = Cycle();

            Assert.Empty(plan.Requests);
            Assert.Equal(["maintenance"], plan.Notices.Select(notice => notice.Key));
            Assert.Contains("DatabaseMaintenanceService2 wrote unannounced on ADAPTER-9", plan.Notices[0].Message);
            Assert.True(observations["DatabaseMaintenanceService2"].Unannounced);
        }

        [Fact]
        public void WriterStatusesSilentForMoreThanSevenDays_AreRemoved_ButEachServicesLastAnnouncer_AndTheyDontWarn()
        {
            // LogRecordProcessor2: ADAPTER-1 announced the service's last write, so it stays though silent for 8 days,
            // and warns; ADAPTER-2 (enabled), ADAPTER-3 (stopped) and ADAPTER-6 (disabled), silent for 8 days, go;
            // ADAPTER-4, silent for 6, stays. UserProcessor2's two copies announced the same stamp: the later heartbeat
            // stays. TripProcessor2's only copy, stopped 8 days ago, announced its last write.
            Announces(LogService, S0, "ADAPTER-1", heartbeat: Now.AddDays(-8));
            Announces(LogService, S0.AddHours(-1), "ADAPTER-2", heartbeat: Now.AddDays(-8));
            Announces(LogService, S0.AddHours(-2), "ADAPTER-3", heartbeat: Now.AddDays(-8), stopped: Now.AddDays(-8));
            Announces(LogService, null, "ADAPTER-4", heartbeat: Now.AddDays(-6));
            Announces(LogService, S0.AddHours(-3), "ADAPTER-6", enabled: false, heartbeat: Now.AddDays(-8));
            Announces("UserProcessor2", S0, "ADAPTER-7", heartbeat: Now.AddDays(-9));
            Announces("UserProcessor2", S0, "ADAPTER-8", heartbeat: Now.AddDays(-8));
            Announces("TripProcessor2", S0, "ADAPTER-5", heartbeat: Now.AddDays(-8), stopped: Now.AddDays(-8));

            var plan = Cycle();

            Assert.Equal(
                [new WriterStatusKey(LogService, "ADAPTER-2", Now.AddDays(-8)), new WriterStatusKey(LogService, "ADAPTER-3", Now.AddDays(-8)), new WriterStatusKey(LogService, "ADAPTER-6", Now.AddDays(-8)), new WriterStatusKey("UserProcessor2", "ADAPTER-7", Now.AddDays(-9))],
                plan.RemovedStatuses);
            // The removed copies don't warn; the kept ones that didn't stop do.
            Assert.Equal(["stale:LogRecordProcessor2:ADAPTER-1", "stale:LogRecordProcessor2:ADAPTER-4", "stale:UserProcessor2:ADAPTER-8"], plan.Notices.Select(notice => notice.Key));
        }

        [Fact]
        public void ASilentStatusThatTheTrackingStampEquals_StaysBesideTheHighest_WhenAnEarlierHostsClockRanAhead()
        {
            // ADAPTER-1's clock ran two hours ahead: its last write announced S0 + 2 h. ADAPTER-2 wrote after it, at
            // S0 + 10 min by its own clock, and announced that, so the tracking row holds ADAPTER-2's stamp. Then no copy
            // ran for over a week. The adapter's start check, the seam's precondition and this rule compare the tracking
            // stamp with each row's by value, so ADAPTER-2's row stays, beside the highest.
            databaseUtcNow = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc);
            Writes(LogService, S0.AddMinutes(10), "ADAPTER-2");
            Announces(LogService, S0.AddHours(2), "ADAPTER-1", heartbeat: databaseUtcNow.AddDays(-9), stopped: databaseUtcNow.AddDays(-9));
            Announces(LogService, S0.AddMinutes(10), "ADAPTER-2", heartbeat: databaseUtcNow.AddDays(-8), stopped: databaseUtcNow.AddDays(-8));

            var plan = Cycle();

            Assert.DoesNotContain(plan.RemovedStatuses, key => key.ServiceId == LogService);
            // What's left still announces the last write: no gap opens, and the seam's precondition holds.
            statuses.RemoveAll(status => plan.RemovedStatuses.Any(key => key.ServiceId == status.ServiceId && key.MachineName == status.MachineName));
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(TwoCycles().Requests);
            Assert.Empty(SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void AnEnabledCopyWhoseHeartbeatIsOverTenMinutesOld_AndThatDidntStop_GetsAWarning()
        {
            Announces(LogService, S0, "ADAPTER-5", heartbeat: Now.AddHours(-2));
            Announces(LogService, S0, "ADAPTER-1", heartbeat: Now - TimeSpan.FromMinutes(10));
            Announces(LogService, S0, "ADAPTER-2", heartbeat: Now - TimeSpan.FromMinutes(10) - Tick);
            Announces(LogService, S0, "ADAPTER-3", enabled: false, heartbeat: Now.AddHours(-5));
            Announces(LogService, S0, "ADAPTER-4", heartbeat: Now.AddHours(-5), stopped: Now.AddHours(-5));
            Announces("FaultDataProcessor2", S0, "ADAPTER-9", heartbeat: Now.AddHours(-1));

            var plan = Cycle();

            // By service, then by machine.
            Assert.Equal(["stale:FaultDataProcessor2:ADAPTER-9", "stale:LogRecordProcessor2:ADAPTER-2", "stale:LogRecordProcessor2:ADAPTER-5"], plan.Notices.Select(notice => notice.Key));
            Assert.Contains($"last refreshed its writer status at {MarkerContentTime(Now - TimeSpan.FromMinutes(10) - Tick)}, more than 10 minutes before the database's clock", plan.Notices[1].Message);
        }

        [Fact]
        public void AGapFoundQuiet_IsRegisteredEnded()
        {
            Announces(LogService, S0);
            Writes(LogService, S1);
            Cycle();
            clock.Advance(TimeSpan.FromMinutes(60));

            var plan = Cycle();

            Assert.Equal([Ended(LogRecords, S0 - Margin, S1 + Margin, Detail(WriterGapDetail.Observed, S0, S1, WriterGapDetail.EndedByQuiet))], plan.Requests);
            Assert.Empty(plan.Notices);
        }

        [Fact]
        public void TheOpenRepairsStart_IsLowered_WhenAnUnannouncedWriteCallsForIt()
        {
            repairs.Add(Repair(4, S0 - Margin));
            // The statuses are gone, so nothing is announced: the stamps go back the lookback, once the gap is found.
            Writes(LogService, S1);
            Assert.Empty(Cycle().BoundsChanges);
            clock.Advance(TimeSpan.FromMinutes(1));

            var plan = Cycle();

            var start = S1 - Lookback - Margin;
            Assert.Equal([new RepairBoundsChange(LogRecords, 4, start, start - Lookback, null, null, Detail(WriterGapDetail.Observed, null, S1))], plan.BoundsChanges);
            Assert.Empty(plan.Requests);
            Assert.Contains($"reads again what was written from {MarkerContentTime(start)}", plan.Notices.Single().Message);
        }

        [Fact]
        public void AWriterGapEndsTheOpenRepair_AndTheWriteStillUnannounced_OpensNoOther()
        {
            repairs.Add(Repair(4, S0 - Margin));
            Announces(LogService, S0);
            Writes(LogService, S1);
            Cycle();
            rows.Add(new WriterGapRow(6, LogService, LogRecords, "ADAPTER-2", S0, S1));
            clock.Advance(TimeSpan.FromMinutes(1));

            var plan = Cycle();

            Assert.Equal([4], plan.BoundsChanges.Select(change => change.RunNumber));
            Assert.Empty(plan.Requests);
            Assert.False(observations[LogService].Unannounced);
        }

        [Fact]
        public void TheGapDetail_ReadsBackAsWritten_AndAnythingElseIsRefused()
        {
            var detail = new WriterGapDetail(LogService, "", WriterGapDetail.Observed, null, S1.AddTicks(7), null, 3650);
            Assert.Equal(detail, WriterGapDetail.Parse(detail.ToJson()));
            var json = detail.ToJson();
            Assert.Throws<InvalidDataException>(() => WriterGapDetail.Parse(json.Replace("\"source\":\"writer gap\"", "\"source\":\"purge summary\"", StringComparison.Ordinal)));
            Assert.Throws<InvalidDataException>(() => WriterGapDetail.Parse(json.Replace(",\"lookback_days\":3650", string.Empty, StringComparison.Ordinal)));
            Assert.Throws<InvalidDataException>(() => WriterGapDetail.Parse(json.Replace("}", ",\"extra\":1}", StringComparison.Ordinal)));
        }
    }
}
