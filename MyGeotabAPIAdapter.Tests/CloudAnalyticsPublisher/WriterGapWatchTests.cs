using Microsoft.Extensions.Time.Testing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The writer gaps' memory: a cycle's observations count only once its registration is made; only the marker's
    /// generation's repairs count; the lookback and the database's clock reach the rule; a standing warning is logged at
    /// once, then hourly, and at once again if it clears and comes back.
    /// </summary>
    public sealed class WriterGapWatchTests
    {
        const long Generation = 20261023093000;
        static readonly DateTime S0 = new(2026, 10, 23, 8, 0, 0, DateTimeKind.Utc);
        static readonly DateTime S1 = S0.AddMinutes(20);
        static readonly DateTime Now = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);
        static readonly IReadOnlyCollection<string> LogRecordsOn = ["LogRecords2"];
        readonly InMemoryPublisherState state = new();
        readonly InMemorySourceState source = new() { DatabaseUtcNow = Now };
        readonly FakeTimeProvider clock = new();

        static CancellationToken Token => TestContext.Current.CancellationToken;

        WriterGapWatch Watch(int lookbackDays = 30) => new(source, state, lookbackDays, clock);

        void UnannouncedWrite()
        {
            source.TrackingRows.Add(new TrackingRow("LogRecordProcessor2", "ADAPTER-2", S1));
            state.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, S0, Now, null, Now));
        }

        [Fact]
        public async Task AWriterStatusRemoved_IsLoggedAtItsCommit()
        {
            state.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, S1, Now.AddMinutes(-1), null, Now.AddMinutes(-1)));
            state.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-OLD", true, S0, Now.AddDays(-8), Now.AddDays(-8), Now.AddDays(-8)));
            var watch = Watch();
            var plan = await watch.PlanAsync(Generation, LogRecordsOn, Token);
            using var capture = new LogLineCapture(typeof(WriterGapWatch));

            watch.Commit(plan);

            Assert.Contains($"INFO|Removed LogRecordProcessor2's writer status on ADAPTER-OLD: its last heartbeat, {MarkerContent.FormatTime(Now.AddDays(-8))}, is more than 7 days old, and a later copy announced the service's writes.", capture.Lines);
        }

        [Fact]
        public async Task ACyclesObservations_CountOnlyOnceItsRegistrationIsMade()
        {
            UnannouncedWrite();
            var watch = Watch();
            Assert.Empty((await watch.PlanAsync(Generation, LogRecordsOn, Token)).Requests);
            // That cycle's registration failed, so it saw nothing: this one is the first again.
            Assert.Empty((await watch.PlanAsync(Generation, LogRecordsOn, Token)).Requests);
            watch.Commit(await watch.PlanAsync(Generation, LogRecordsOn, Token));

            Assert.Single((await watch.PlanAsync(Generation, LogRecordsOn, Token)).Requests);
        }

        [Fact]
        public async Task OnlyTheMarkersGenerationsRepairsCount_AndTheLookbackAndTheDatabasesClockReachTheRule()
        {
            UnannouncedWrite();
            // An open repair of the generation before, abandoned by this one's start.
            state.AddExportRun(new ExportRunRow("LogRecords2", 1, RunKind.Repair, RunReasons.WriterGap, null, Generation - 1, 0, null, S0.AddDays(-7), null, S0, null, null, null, 1, 0, RunState.Registered, Now, null, "{}"));
            state.AddWriterStatus(new WriterStatusRow("TripProcessor2", "ADAPTER-3", true, null, Now.AddMinutes(-11), null, Now.AddMinutes(-11)));
            var watch = Watch(lookbackDays: 7);
            watch.Commit(await watch.PlanAsync(Generation, LogRecordsOn, Token));

            var plan = await watch.PlanAsync(Generation, LogRecordsOn, Token);

            var request = Assert.Single(plan.Requests);
            Assert.Equal((S0.AddMinutes(-15), S0.AddMinutes(-15).AddDays(-7)), (request.StampMin.Value, request.KeyMin.Value));
            Assert.Contains(plan.Notices, notice => notice.Key == "stale:TripProcessor2:ADAPTER-3");
            Assert.Contains(nameof(IPublisherStateStore.ReadWriterGapsAsync), state.Calls);
        }

        [Fact]
        public async Task AnAnnouncedWrite_LandingRightAfterEachTrackingRead_IsNoGap()
        {
            // A busy copy of the adapter, every write announced in its own transaction, one landing right after each read
            // of the tracking rows: the statuses read next announce a later stamp than the one read.
            source.TrackingRows.Add(new TrackingRow("LogRecordProcessor2", "ADAPTER-1", S0));
            state.AddWriterStatus(new WriterStatusRow("LogRecordProcessor2", "ADAPTER-1", true, S0, Now, null, Now));
            var watch = new WriterGapWatch(new BusyWriterSource(source, state), state, 30, clock);

            for (var cycle = 0; cycle < 3; cycle++)
            {
                var plan = await watch.PlanAsync(Generation, LogRecordsOn, Token);
                Assert.Empty(plan.Requests);
                watch.Commit(plan);
            }
        }

        [Fact]
        public async Task ACycleWhoseStampMovedDuringItsReads_JudgesNothing_AndTheLastObservationStands()
        {
            UnannouncedWrite();
            var racing = new BusyWriterSource(source, state) { Writes = 0 };
            var watch = new WriterGapWatch(racing, state, 30, clock);
            watch.Commit(await watch.PlanAsync(Generation, LogRecordsOn, Token));
            racing.Writes = int.MaxValue;

            // The second unannounced sighting would open a gap, but this cycle's reads raced an announced write.
            var plan = await watch.PlanAsync(Generation, LogRecordsOn, Token);

            Assert.Empty(plan.Requests);
            var observation = plan.Observations["LogRecordProcessor2"];
            Assert.Equal((S1, true), (observation.StampUtc, observation.Unannounced));
        }

        [Fact]
        public void AStandingWarning_IsLoggedAtOnce_ThenHourly_AndAtOnceIfItClearsAndComesBack()
        {
            var watch = Watch();
            static WriterGapPlan Plan(params WriterGapNotice[] notices) => new([], [], [], [], notices, new Dictionary<string, TrackingObservation>(), [], []);
            var stale = new WriterGapNotice("stale:LogRecordProcessor2:ADAPTER-1", "stale");
            var open = new WriterGapNotice("open:LogRecords2", "open");

            Assert.Equal([stale, open], watch.Commit(Plan(stale, open)));
            clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));
            Assert.Empty(watch.Commit(Plan(stale, open)));
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal([stale, open], watch.Commit(Plan(stale, open)));

            Assert.Empty(watch.Commit(Plan(open)));
            Assert.Equal([stale], watch.Commit(Plan(stale, open)));
        }

        [Fact]
        public void TheLookback_IsADayAtLeast()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Watch(lookbackDays: 0));
        }
    }

    /// <summary>
    /// A busy copy of the adapter: while it has writes left, it writes LogRecordProcessor2's tracking row from ADAPTER-1,
    /// announced, a millisecond on, right after each read of the tracking rows.
    /// </summary>
    sealed class BusyWriterSource(InMemorySourceState inner, InMemoryPublisherState state) : ISourceStateReader
    {
        public int Writes { get; set; } = int.MaxValue;

        public async Task<IReadOnlyList<TrackingRow>> ReadTrackingRowsAsync(CancellationToken cancellationToken)
        {
            var rows = await inner.ReadTrackingRowsAsync(cancellationToken);
            if (Writes > 0)
            {
                Writes--;
                var index = inner.TrackingRows.FindIndex(row => row.ServiceId == "LogRecordProcessor2");
                var stamp = inner.TrackingRows[index].RecordLastChangedUtc.AddMilliseconds(1);
                inner.TrackingRows[index] = new TrackingRow("LogRecordProcessor2", "ADAPTER-1", stamp);
                state.AnnounceTrackingWrite("LogRecordProcessor2", "ADAPTER-1", stamp);
            }
            return rows;
        }

        public Task<DateTime?> ReadClearFingerprintAsync(CancellationToken cancellationToken) => inner.ReadClearFingerprintAsync(cancellationToken);

        public Task<string> ReadAdapterDatabaseVersionAsync(CancellationToken cancellationToken) => inner.ReadAdapterDatabaseVersionAsync(cancellationToken);

        public Task<DateTime> ReadDatabaseUtcNowAsync(CancellationToken cancellationToken) => inner.ReadDatabaseUtcNowAsync(cancellationToken);

        public Task<IReadOnlyList<DateTime>> ReadPartitionBoundariesAsync(string tableName, CancellationToken cancellationToken) => inner.ReadPartitionBoundariesAsync(tableName, cancellationToken);

        public Task<string> ReadPartitionIntervalAsync(CancellationToken cancellationToken) => inner.ReadPartitionIntervalAsync(cancellationToken);

        public Task<DateTime?> ReadLowestKeyAsync(TableDeclaration table, CancellationToken cancellationToken) => inner.ReadLowestKeyAsync(table, cancellationToken);
    }
}
