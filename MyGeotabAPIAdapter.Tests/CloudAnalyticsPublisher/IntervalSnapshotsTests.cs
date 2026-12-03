using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Which snapshots are due on an interval: a table with an interval is due when none of its snapshots is unfinished
    /// and its last one began reading an interval ago, or none ever did, by the publisher's clock, in catalog order; with
    /// no interval, nothing is read. Only a published unpartitioned table takes an interval, and only a positive one.
    /// </summary>
    public sealed class IntervalSnapshotsTests
    {
        static readonly DateTime Now = new(2026, 10, 23, 9, 30, 0, DateTimeKind.Utc);
        static readonly TimeSpan Hour = TimeSpan.FromHours(1);
        readonly InMemoryPublisherState state = new();
        readonly FakeTimeProvider clock = new(new DateTimeOffset(Now));

        static CancellationToken Token => TestContext.Current.CancellationToken;

        IntervalSnapshots Snapshots(params (string Table, TimeSpan Interval)[] intervals) =>
            new(state, intervals.ToDictionary(entry => entry.Table, entry => entry.Interval, StringComparer.Ordinal), clock);

        void AddRun(string table, int number, RunKind kind, RunState runState) =>
            state.AddExportRun(new ExportRunRow(table, number, kind, RunReasons.Interval, null, 20261023093000, number, null, null, null, null, null, null, null, 1, 0, runState, Now.AddDays(-1), runState is RunState.Done or RunState.Abandoned ? Now.AddDays(-1) : null));

        [Fact]
        public async Task ATable_IsDue_WhenNoSnapshotOfItBegan_OrItsLastBeganAnIntervalAgo()
        {
            // DutyStatusAvailabilities2 has no row, and DeviceStatusInfo2's never began a snapshot.
            state.SetPublishedTable("DeviceStatusInfo2", true);
            state.SetPublishedTable("DiagnosticIds2", true, lastSnapshotStartedUtc: Now - Hour);
            state.SetPublishedTable("DefectSeverities2", true, lastSnapshotStartedUtc: Now - Hour + TimeSpan.FromTicks(1));
            state.SetPublishedTable("RepairStatuses2", true, lastSnapshotStartedUtc: Now.AddDays(-30));
            var snapshots = Snapshots(("RepairStatuses2", Hour), ("DefectSeverities2", Hour), ("DiagnosticIds2", Hour), ("DutyStatusAvailabilities2", Hour), ("DeviceStatusInfo2", Hour));

            Assert.Equal(["DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2", "RepairStatuses2"], await snapshots.DueAsync(Token));

            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(["DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2", "DefectSeverities2", "RepairStatuses2"], await snapshots.DueAsync(Token));
        }

        [Fact]
        public async Task ATable_IsNotDue_WhileOneOfItsSnapshotsIsUnfinished_HoweverLongAgoItsLastBegan()
        {
            foreach (var table in new[] { "Devices2", "DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2" })
            {
                state.SetPublishedTable(table, true, lastSnapshotStartedUtc: Now.AddDays(-30));
            }
            AddRun("DeviceStatusInfo2", 4, RunKind.Snapshot, RunState.Registered);
            AddRun("DutyStatusAvailabilities2", 2, RunKind.Snapshot, RunState.Running);
            // Finished snapshots don't hold a table, nor does an unfinished run of another kind.
            AddRun("DiagnosticIds2", 7, RunKind.Snapshot, RunState.Done);
            AddRun("DiagnosticIds2", 8, RunKind.Snapshot, RunState.Abandoned);
            AddRun("Devices2", 3, RunKind.Repair, RunState.Running);

            var due = await Snapshots(("Devices2", Hour), ("DeviceStatusInfo2", Hour), ("DutyStatusAvailabilities2", Hour), ("DiagnosticIds2", Hour)).DueAsync(Token);

            Assert.Equal(["Devices2", "DiagnosticIds2"], due);
        }

        [Fact]
        public async Task OnlyTheTablesWithAnInterval_AreDue_InCatalogOrder()
        {
            // No table has a row, so each with an interval is due.
            var due = await Snapshots(("RepairStatuses2", Hour), ("Devices2", Hour), ("DeviceStatusInfo2", Hour), ("ZoneTypes2", Hour)).DueAsync(Token);

            Assert.Equal(["Devices2", "ZoneTypes2", "DeviceStatusInfo2", "RepairStatuses2"], due);
        }

        [Fact]
        public async Task WithNoInterval_NothingIsRead()
        {
            Assert.Empty(await Snapshots().DueAsync(Token));
            Assert.Empty(state.Calls);
        }

        [Theory]
        [InlineData("LogRecords2")]
        [InlineData("Trips2")]
        [InlineData("NoSuchTable2")]
        [InlineData("devices2")]
        public void ATableThatIsntAPublishedUnpartitionedOne_TakesNoInterval(string table)
        {
            Assert.Contains(table, Assert.Throws<ArgumentException>(() => Snapshots((table, Hour))).Message);
        }

        [Theory]
        [InlineData(0L)]
        [InlineData(-1L)]
        public void AnIntervalThatIsntPositive_IsRefused(long ticks)
        {
            Assert.Contains("isn't positive", Assert.Throws<ArgumentException>(() => Snapshots(("DiagnosticIds2", TimeSpan.FromTicks(ticks)))).Message);
        }
    }
}
