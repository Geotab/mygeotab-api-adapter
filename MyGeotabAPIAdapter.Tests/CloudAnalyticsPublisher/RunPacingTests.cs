using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Text.Json;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The runs' pacing and order: the budget fills on the monotonic clock, holds at most a cadence's worth and gives whole
    /// rows; a run's page reads one row to the page size; the export window opens daily, across midnight too; repairs go
    /// first, then interval snapshots, then the other snapshots, then the exports period by period, a table's snapshots
    /// one at a time in run-number order; and each run's events.
    /// </summary>
    public sealed class RunPacingTests
    {
        static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) => new(year, month, day, hour, minute, second, DateTimeKind.Utc);

        [Fact]
        public void TheBudget_StartsFull_FillsWithTime_AndHoldsAtMostOneCadence()
        {
            var clock = new FakeTimeProvider();
            var budget = new RunBudget(100, TimeSpan.FromSeconds(30), clock);
            Assert.Equal(3_000, budget.Available);
            Assert.Equal(2_500, budget.Take(2_500));
            Assert.Equal(500, budget.Take(10_000));
            Assert.Equal(0, budget.Take(1));

            // A row and a half: one whole row, and the half kept.
            clock.Advance(TimeSpan.FromMilliseconds(15));
            Assert.Equal(1, budget.Take(10));
            Assert.Equal(0, budget.Take(10));
            budget.Return(1);
            Assert.Equal(1, budget.Available);

            // An hour idle fills it to one cadence's worth, no more; what a page gives back can't pass it either.
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(3_000, budget.Available);
            budget.Return(500);
            Assert.Equal(3_000, budget.Available);

            Assert.Throws<ArgumentOutOfRangeException>(() => budget.Take(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => budget.Return(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RunBudget(0, TimeSpan.FromSeconds(30), clock));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RunBudget(100, TimeSpan.FromMilliseconds(999), clock));
            Assert.Equal(TimeSpan.FromSeconds(30), budget.Cadence);
        }

        [Fact]
        public void ARunsPage_ReadsOneRowToThePageSize()
        {
            var settings = new CycleRunSettings(new Dictionary<string, long>(), new RunBudget(100, TimeSpan.FromSeconds(30), new FakeTimeProvider()), ExportWindow.Always);
            Assert.Equal(RunChunkWriter.PageSize, settings.PageSize);
            Assert.Equal(1, (settings with { PageSize = 1 }).PageSize);
            Assert.Throws<ArgumentOutOfRangeException>(() => settings with { PageSize = 0 });
            Assert.Throws<ArgumentOutOfRangeException>(() => settings with { PageSize = RunChunkWriter.PageSize + 1 });
        }

        [Fact]
        public void TheWindow_OpensEachDay_AcrossMidnightToo()
        {
            Assert.True(ExportWindow.Always.IsOpen(Utc(2026, 10, 23, 3)));
            var morning = new ExportWindow(true, TimeSpan.FromHours(6), 60);
            Assert.False(morning.IsOpen(Utc(2026, 10, 23, 5, 59, 59)));
            Assert.True(morning.IsOpen(Utc(2026, 10, 23, 6)));
            Assert.True(morning.IsOpen(Utc(2026, 10, 23, 6, 59, 59)));
            Assert.False(morning.IsOpen(Utc(2026, 10, 23, 7)));

            var night = new ExportWindow(true, TimeSpan.FromMinutes(23 * 60 + 30), 60);
            Assert.False(night.IsOpen(Utc(2026, 10, 23, 23, 29, 59)));
            Assert.True(night.IsOpen(Utc(2026, 10, 23, 23, 30)));
            Assert.True(night.IsOpen(Utc(2026, 10, 24, 0, 29, 59)));
            Assert.False(night.IsOpen(Utc(2026, 10, 24, 0, 30)));
            Assert.False(night.IsOpen(Utc(2026, 10, 24, 12)));

            Assert.True(new ExportWindow(true, TimeSpan.FromHours(6), 1440).IsOpen(Utc(2026, 10, 23, 5)));
            var off = new ExportWindow(false, TimeSpan.FromHours(6), 60);
            Assert.False(off.Enabled);
            Assert.True(off.IsOpen(Utc(2026, 10, 23, 5)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ExportWindow(true, TimeSpan.FromDays(1), 60));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ExportWindow(true, TimeSpan.FromHours(-1), 60));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ExportWindow(true, TimeSpan.Zero, 0));
        }

        static ExportRunRow Run(string table, int number, RunKind kind, string reason = RunReasons.FirstStart, DateTime? nextPeriodStart = null) =>
            new(table, number, kind, reason, null, 20261023000000, 9, null, null, null, null, null, kind == RunKind.Export ? nextPeriodStart ?? Utc(2025, 1, 1) : null, null, 1, 0, RunState.Registered, Utc(2026, 10, 23), null);

        static ScheduledRun Scheduled(ExportRunRow run) => new(run, false, run.NextPeriodStart);

        [Fact]
        public void Runs_GoRepairsFirst_ThenIntervalSnapshots_ThenOtherSnapshots_ThenExportsPeriodByPeriodInTableOrder()
        {
            var runs = new List<ScheduledRun>
            {
                Scheduled(Run("StatusData2", 4, RunKind.Export, nextPeriodStart: Utc(2025, 2, 1))),
                Scheduled(Run("LogRecords2", 5, RunKind.Export, nextPeriodStart: Utc(2025, 2, 1))),
                Scheduled(Run("FaultData2", 3, RunKind.Export, nextPeriodStart: Utc(2025, 1, 1))),
                Scheduled(Run("Devices2", 2, RunKind.Snapshot)),
                Scheduled(Run("DeviceStatusInfo2", 7, RunKind.Snapshot, RunReasons.Interval)),
                Scheduled(Run("LogRecords2", 6, RunKind.Repair, RunReasons.PurgeSummary)),
            };
            var order = new List<string>();
            while (RunOrder.Next(runs, exportsMayRead: true) is ScheduledRun next)
            {
                // Each run picked is done, so an order that picks one again fails here rather than looping.
                Assert.True(order.Count < runs.Count, "The order picked a run that's done.");
                order.Add($"{next.Run.TableName} {next.Run.RunNumber}");
                runs[runs.IndexOf(next)] = next with { Done = true };
            }
            Assert.Equal(["LogRecords2 6", "DeviceStatusInfo2 7", "Devices2 2", "FaultData2 3", "LogRecords2 5", "StatusData2 4"], order);

            // A period moved on puts an export behind those still in the earlier one.
            var january = Scheduled(Run("LogRecords2", 5, RunKind.Export, nextPeriodStart: Utc(2025, 1, 1)));
            var other = Scheduled(Run("StatusData2", 4, RunKind.Export, nextPeriodStart: Utc(2025, 1, 1)));
            Assert.Equal(january, RunOrder.Next([other, january], true));
            Assert.Equal(other, RunOrder.Next([other, january with { NextPeriodStart = Utc(2025, 2, 1) }], true));

            // Within a period, the catalog's table order, not the names'; then, within a table, the run number.
            var faults = Scheduled(Run("FaultData2", 3, RunKind.Export, nextPeriodStart: Utc(2025, 1, 1)));
            Assert.Equal(january, RunOrder.Next([faults, january], true));
            var later = Scheduled(Run("LogRecords2", 8, RunKind.Export, nextPeriodStart: Utc(2025, 1, 1)));
            Assert.Equal(january, RunOrder.Next([later, january], true));
        }

        [Fact]
        public void Repairs_GoByTheirCurrentPeriod_ARepairInItsFirstAtItsLowestKey()
        {
            static ScheduledRun Repair(string table, int number, DateTime? keyMin, DateTime? keyMax) =>
                Scheduled(Run(table, number, RunKind.Repair, RunReasons.PurgeSummary) with { KeyMin = keyMin, KeyMax = keyMax });
            var march = Repair("LogRecords2", 6, Utc(2025, 3, 1), Utc(2025, 3, 2));
            var january = Repair("LogRecords2", 7, Utc(2025, 1, 1), Utc(2025, 1, 3));
            var second = Repair("StatusData2", 8, Utc(2025, 1, 2), Utc(2025, 1, 2, 5));
            // The oldest keys first, whatever the numbers or the tables.
            Assert.Equal(january, RunOrder.Next([march, second, january], true));
            // Past its first period, a repair goes by its current one's start: behind another still at an earlier key.
            Assert.Equal(second, RunOrder.Next([march, second, january with { NextPeriodStart = Utc(2025, 1, 2, 12) }], true));
            var moved = january with { NextPeriodStart = Utc(2025, 1, 1, 12) };
            Assert.Equal(moved, RunOrder.Next([march, second, moved], true));
            // A reference table's, with no keys, goes before the others; and every repair before any other run.
            var devices = Repair("Devices2", 9, null, null);
            Assert.Equal(devices, RunOrder.Next([january, devices], true));
            Assert.Equal(march, RunOrder.Next([Scheduled(Run("DeviceStatusInfo2", 2, RunKind.Snapshot, RunReasons.Interval)), Scheduled(Run("FaultData2", 3, RunKind.Export, nextPeriodStart: Utc(2024, 1, 1))), march], true));
        }

        [Fact]
        public void ATablesSnapshots_RunOneAtATimeInRunNumberOrder_AndExportsWaitForTheWindow()
        {
            var first = Scheduled(Run("DiagnosticIds2", 3, RunKind.Snapshot, RunReasons.Reexport));
            var second = Scheduled(Run("DiagnosticIds2", 4, RunKind.Snapshot, RunReasons.Interval));
            var export = Scheduled(Run("LogRecords2", 2, RunKind.Export));
            // The interval snapshot ranks first, but waits for its table's earlier one.
            Assert.Equal(first, RunOrder.Next([second, first, export], true));
            Assert.Equal(second, RunOrder.Next([second, first with { Done = true }, export], true));
            Assert.Equal(export, RunOrder.Next([second with { Done = true }, first with { Done = true }, export], true));

            // A shut window holds the exports only.
            Assert.Equal(first, RunOrder.Next([export, first], false));
            Assert.Null(RunOrder.Next([export], false));
            Assert.Null(RunOrder.Next([], true));
        }

        [Fact]
        public void ARunsEvents_CarryItsTableKindAndTag_ItsRows_AndItsRunInTheirDetail()
        {
            var export = Run("LogRecords2", 5, RunKind.Export, RunReasons.Reexport) with { RequestId = "ticket \"42\"" };
            var started = RunEvents.Started(export, Utc(2026, 10, 23, 1));
            Assert.Equal((PublicationLogEventType.ExportStarted, "LogRecords2", (OutputKind?)OutputKind.Export, (long?)9, (long?)9, (long?)null), (started.Event, started.TableName, started.Kind, started.PositionFirst, started.PositionLast, started.RowCount));
            using (var detail = JsonDocument.Parse(started.Detail))
            {
                Assert.Equal(5, detail.RootElement.GetProperty("run").GetInt32());
                Assert.Equal("re-export", detail.RootElement.GetProperty("reason").GetString());
                Assert.Equal("ticket \"42\"", detail.RootElement.GetProperty("request_id").GetString());
            }

            var completed = RunEvents.Completed(export, 1_234, Utc(2026, 10, 23, 2));
            Assert.Equal((PublicationLogEventType.ExportCompleted, (OutputKind?)OutputKind.Export, (long?)1_234), (completed.Event, completed.Kind, completed.RowCount));
            var snapshot = RunEvents.Completed(Run("Devices2", 2, RunKind.Snapshot), 7, Utc(2026, 10, 23, 2));
            Assert.Equal((PublicationLogEventType.SnapshotCompleted, (OutputKind?)OutputKind.Snapshot, (long?)7), (snapshot.Event, snapshot.Kind, snapshot.RowCount));
            using (var detail = JsonDocument.Parse(snapshot.Detail))
            {
                Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("request_id").ValueKind);
            }

            Assert.Throws<ArgumentException>(() => RunEvents.Started(Run("Devices2", 2, RunKind.Snapshot), Utc(2026, 10, 23)));
            Assert.Throws<ArgumentException>(() => RunEvents.Completed(Run("LogRecords2", 6, RunKind.Repair), 1, Utc(2026, 10, 23)));
            Assert.Throws<ArgumentOutOfRangeException>(() => RunEvents.Completed(export, -1, Utc(2026, 10, 23)));
        }
    }
}
