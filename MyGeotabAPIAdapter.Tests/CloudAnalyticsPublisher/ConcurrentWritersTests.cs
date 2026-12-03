using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Two live copies of one adapter service: each enabled, not stopped, and refreshing its writer status within the
    /// ten minutes of a stale heartbeat by the database's clock. Their machines come sorted; a stopped, silent or
    /// disabled copy doesn't count; and the maintenance service, which writes no published table, is never held.
    /// </summary>
    public sealed class ConcurrentWritersTests
    {
        static readonly DateTime Now = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);

        static WriterStatusRow Status(string machine, string service = "LogRecordProcessor2", bool enabled = true, DateTime? heartbeat = null, DateTime? stopped = null) =>
            new(service, machine, enabled, Now.AddMinutes(-5), heartbeat ?? Now.AddMinutes(-1), stopped, Now.AddMinutes(-5));

        [Fact]
        public void TwoLiveEnabledCopiesOnTwoMachines_HoldTheirService_TheirMachinesSorted()
        {
            // ADAPTER-A refreshed exactly ten minutes ago: still live. Another service's lone copy holds nothing.
            var held = ConcurrentWriters.Find([Status("ADAPTER-B"), Status("ADAPTER-A", heartbeat: Now.AddMinutes(-10)), Status("ADAPTER-C", "StatusDataProcessor2")], Now);

            Assert.Equal(["LogRecordProcessor2"], held.Keys);
            Assert.Equal(["ADAPTER-A", "ADAPTER-B"], held["LogRecordProcessor2"]);
        }

        [Fact]
        public void ACopyStopped_SilentForElevenMinutes_OrDisabled_HoldsNothing()
        {
            Assert.Empty(ConcurrentWriters.Find([Status("ADAPTER-A"), Status("ADAPTER-B", stopped: Now.AddMinutes(-2))], Now));
            Assert.Empty(ConcurrentWriters.Find([Status("ADAPTER-A"), Status("ADAPTER-B", heartbeat: Now.AddMinutes(-11))], Now));
            Assert.Empty(ConcurrentWriters.Find([Status("ADAPTER-A"), Status("ADAPTER-B", enabled: false)], Now));
        }

        [Fact]
        public void ThreeLiveCopies_AreAllNamed()
        {
            var held = ConcurrentWriters.Find([Status("ADAPTER-3", "TripProcessor2"), Status("ADAPTER-1", "TripProcessor2"), Status("ADAPTER-2", "TripProcessor2")], Now);

            Assert.Equal(["ADAPTER-1", "ADAPTER-2", "ADAPTER-3"], Assert.Single(held, entry => entry.Key == "TripProcessor2").Value);
        }

        [Fact]
        public void TheMaintenanceService_IsNeverHeld()
        {
            Assert.Empty(ConcurrentWriters.Find([Status("ADAPTER-A", "DatabaseMaintenanceService2"), Status("ADAPTER-B", "DatabaseMaintenanceService2")], Now));
        }
    }
}
