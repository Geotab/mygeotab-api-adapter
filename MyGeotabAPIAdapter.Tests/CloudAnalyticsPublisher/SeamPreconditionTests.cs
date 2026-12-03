using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The seam's precondition on recorded rows: each covered service's last tracking write announced by one of its writer
    /// status rows, whichever copy wrote it and whether or not the service is enabled there; a copy with the switch off,
    /// or no writer status at all, refuses.
    /// </summary>
    public sealed class SeamPreconditionTests
    {
        static readonly DateTime Stamp = new(2026, 10, 22, 9, 0, 0, DateTimeKind.Utc);

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static TrackingRow Tracking(string service, DateTime stamp, string machine = "ADAPTER-1") => new(service, machine, stamp);

        static WriterStatusRow Status(string service, DateTime? lastTracking, string machine = "ADAPTER-1", bool enabled = true) => new(service, machine, enabled, lastTracking, Stamp, null, Stamp);

        [Fact]
        public void TheCoveredServices_AreTheManifestWriters_AndTheMaintenanceService()
        {
            Assert.Equal(23, SeamPrecondition.ServiceIds.Count);
            Assert.Equal(SeamPrecondition.ServiceIds.Count, SeamPrecondition.ServiceIds.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.ServiceId).Distinct(StringComparer.Ordinal), SeamPrecondition.ServiceIds.Take(22));
            Assert.Equal("DatabaseMaintenanceService2", SeamPrecondition.ServiceIds[22]);
        }

        [Fact]
        public void EveryLastWriteAnnounced_Passes()
        {
            var tracking = SeamPrecondition.ServiceIds.Select(service => Tracking(service, Stamp)).ToList();
            var statuses = SeamPrecondition.ServiceIds.Select(service => Status(service, Stamp)).ToList();
            Assert.Empty(SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void AWriteAnnouncedByEitherOfTwoMachines_Passes()
        {
            var tracking = new[] { Tracking("LogRecordProcessor2", Stamp.AddMinutes(5), "ADAPTER-2") };
            var statuses = new[] { Status("LogRecordProcessor2", Stamp), Status("LogRecordProcessor2", Stamp.AddMinutes(5), "ADAPTER-2") };
            Assert.Empty(SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void ADisabledCopysAnnouncedWrite_Passes()
        {
            // Every copy refreshes the tracking rows of all its services at start, disabled ones included.
            var tracking = new[] { Tracking("TripProcessor2", Stamp) };
            var statuses = new[] { Status("TripProcessor2", Stamp, enabled: false) };
            Assert.Empty(SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void ACopyWithTheSwitchOff_OrNoWriterStatus_IsUnannounced()
        {
            var switchedOff = Tracking("StatusDataProcessor2", Stamp.AddMinutes(1), "ADAPTER-3");
            var noStatus = Tracking("DatabaseMaintenanceService2", Stamp);
            var tracking = new[] { switchedOff, noStatus, Tracking("LogRecordProcessor2", Stamp) };
            var statuses = new[] { Status("StatusDataProcessor2", Stamp), Status("LogRecordProcessor2", Stamp) };
            Assert.Equal([noStatus, switchedOff], SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void ServicesAreMatchedOrdinally_AndOnlyTheCoveredOnesCount()
        {
            var tracking = new[] { Tracking("LogRecordProcessor2", Stamp), Tracking("ControllerProcessor2", Stamp.AddDays(1)) };
            var statuses = new[] { Status("logrecordprocessor2", Stamp) };
            Assert.Equal([tracking[0]], SeamPrecondition.FindUnannounced(tracking, statuses));
        }

        [Fact]
        public void TheStampsMustBeEqual_ToTheTick()
        {
            var tracking = new[] { Tracking("LogRecordProcessor2", Stamp.AddTicks(1)) };
            Assert.Single(SeamPrecondition.FindUnannounced(tracking, [Status("LogRecordProcessor2", Stamp)]));
            Assert.Single(SeamPrecondition.FindUnannounced(tracking, [Status("LogRecordProcessor2", null)]));
        }

        [Fact]
        public async Task CheckAsync_RefusesNamingTheServices_OrPasses()
        {
            var source = new InMemorySourceState();
            var state = new InMemoryPublisherState();
            source.TrackingRows.Add(Tracking("FaultDataProcessor2", Stamp, "ADAPTER-7"));
            var precondition = new SeamPrecondition(source, state);

            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => precondition.CheckAsync(Token));
            Assert.Contains("FaultDataProcessor2 (written 2026-10-22T09:00:00.0000000Z by ADAPTER-7)", refusal.Message);
            Assert.Contains("Turn the switch on in every copy of the adapter and restart it", refusal.Message);

            state.AddWriterStatus(Status("FaultDataProcessor2", Stamp, "ADAPTER-7"));
            await precondition.CheckAsync(Token);
        }

        [Fact]
        public async Task CheckAsync_ReadsAgain_WhenAnAnnouncedWriteLandsBetweenItsReads()
        {
            // The statuses announce a write committed after the tracking rows were read: the stamp read first can't be
            // judged against them, and the reads that follow are quiet.
            var source = new InMemorySourceState();
            var state = new InMemoryPublisherState();
            source.TrackingRows.Add(Tracking("LogRecordProcessor2", Stamp));
            state.AddWriterStatus(Status("LogRecordProcessor2", Stamp));

            await new SeamPrecondition(new BusyWriterSource(source, state) { Writes = 1 }, state).CheckAsync(Token);
        }

        [Fact]
        public async Task CheckAsync_JudgesItsLastRead_WhenWritesKeepLandingBetweenItsReads()
        {
            var source = new InMemorySourceState();
            var state = new InMemoryPublisherState();
            source.TrackingRows.Add(Tracking("LogRecordProcessor2", Stamp));
            state.AddWriterStatus(Status("LogRecordProcessor2", Stamp));
            var busy = new BusyWriterSource(source, state);

            await Assert.ThrowsAsync<StartupRefusedException>(() => new SeamPrecondition(busy, state).CheckAsync(Token));
            // Two reads of the tracking rows an attempt, but the last attempt's second, which nothing would follow.
            Assert.Equal(int.MaxValue - (2 * SeamPrecondition.ReadAttempts - 1), busy.Writes);
        }
    }
}
