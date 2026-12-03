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
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Start-up step 12 after a restore, on recorded states: every unfinished run is abandoned and registered again in one
    /// registration, under a new number above the marker's from one swap, reading what it would have read on (the same
    /// table, kind, reason, request, cutoff, keys, stamps, next period and gap), registered, from its first chunk with
    /// nothing to resume after, at a tag no lower than any its table's runs used; a done or abandoned run is left alone,
    /// and with no unfinished run nothing is written. A crash after the reservation leaves the runs to the next start,
    /// under newer numbers; one after the registration leaves the new runs, which the next start, still behind, registers
    /// again. A run that finished after the read registers nothing.
    /// </summary>
    public sealed class RestoredRunsTests : IDisposable
    {
        static readonly DateTime Now = new(2026, 10, 23, 15, 0, 0, DateTimeKind.Utc);
        const long Generation = 20260923150000;
        const string PurgeDetail = "{\"source\":\"purge summary\",\"summary\":7}";
        const string GapDetail = "{\"source\":\"writer gap\",\"service\":\"StatusDataProcessor2\"}";
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-restored-runs-tests", Guid.NewGuid().ToString("N"));
        readonly FakeTimeProvider clock = new(new DateTimeOffset(Now));
        readonly InMemoryPublisherState state = new();
        readonly MarkerStore markers;
        TestCycleFaults faults = new();

        public RestoredRunsTests()
        {
            state.Clock = clock;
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

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        // As the backup left them: LogRecords2's earlier export done, and its re-export mid-period at its third chunk; a
        // snapshot of DiagnosticIds2 abandoned, and another registered; a purge summary's repair of StatusData2 running, and
        // a writer gap's still open.
        static readonly ExportRunRow[] Recorded =
        [
            new("LogRecords2", 3, RunKind.Export, RunReasons.FirstStart, null, Generation, 30, null, null, null, null, null, Utc(2026, 9, 1), null, 5, 300, RunState.Done, Now.AddDays(-30), Now.AddDays(-25)),
            new("LogRecords2", 4, RunKind.Export, RunReasons.Reexport, "r-2", Generation, 50, Utc(2026, 8, 15), null, null, null, null, Utc(2026, 9, 1), "{\"DateTime\":\"2026-09-12T08:00:00Z\",\"id\":1200}", 3, 200, RunState.Running, Now.AddDays(-2), null),
            new("DiagnosticIds2", 1, RunKind.Snapshot, RunReasons.FirstStart, null, Generation, 1, null, null, null, null, null, null, null, 1, 0, RunState.Abandoned, Now.AddDays(-30), Now.AddDays(-29)),
            new("DiagnosticIds2", 2, RunKind.Snapshot, RunReasons.Interval, null, Generation, 2, null, null, null, null, null, null, null, 1, 0, RunState.Registered, Now.AddDays(-1), null),
            new("StatusData2", 5, RunKind.Repair, RunReasons.PurgeSummary, null, Generation, 40, null, Utc(2026, 10, 20), Utc(2026, 10, 21), Utc(2026, 10, 21, 3), Utc(2026, 10, 21, 4), null, "{\"DateTime\":\"2026-10-20T06:00:00Z\",\"id\":88}", 2, 15, RunState.Running, Now.AddDays(-1), null, PurgeDetail),
            new("StatusData2", 6, RunKind.Repair, RunReasons.WriterGap, null, Generation, 0, null, Utc(2026, 10, 22), null, Utc(2026, 10, 22, 9), null, null, null, 1, 0, RunState.Registered, Now.AddHours(-5), null, GapDetail),
        ];

        static IEnumerable<ExportRunRow> Unfinished(IEnumerable<ExportRunRow> runs) => runs.Where(run => run.State is RunState.Registered or RunState.Running);

        // What a run reads.
        static (string, RunKind, string, string, DateTime?, DateTime?, DateTime?, DateTime?, DateTime?, DateTime?, string) Reads(ExportRunRow run) =>
            (run.TableName, run.Kind, run.Reason, run.RequestId, run.CutoffFrom, run.KeyMin, run.KeyMax, run.StampMin, run.StampMax, run.NextPeriodStart, run.GapDetail);

        RestoredRuns Restored() => new(state, new RunRegistrar(state, state, markers, faults));

        // StatusData2's stream consumed through 40 and the runs recorded; the marker, past the backup, holds numbers and
        // published tags above gcap's.
        async Task<MarkerRead> BackupStateAsync()
        {
            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, Token);
            var stream = GcapStreamCatalog.GetByTableName("StatusData2");
            await state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(stream.TableName, stream.ServiceId, new ManifestFingerprint(40, Now.AddMinutes(-10), Now.AddMinutes(-9), 10))], []), Token);
            foreach (var run in Recorded)
            {
                state.AddExportRun(run);
            }
            var runs = new Dictionary<string, MarkerRuns>(StringComparer.Ordinal)
            {
                ["LogRecords2"] = new MarkerRuns(6, 90, null),
                ["DiagnosticIds2"] = new MarkerRuns(3, null, null),
                ["StatusData2"] = new MarkerRuns(8, 45, null),
            };
            return await markers.CreateAsync(GenerationStarter.NewMarker(Guid.NewGuid(), "demo_fleet", Generation, GenerationTokens.Create(), "first publish", Now.AddDays(-30)) with { Runs = runs }, Token);
        }

        [Fact]
        public async Task EveryUnfinishedRun_IsAbandoned_AndRegisteredAgainUnderANewNumber_ReadingWhatItWouldHaveReadOn_FromOneSwap()
        {
            var marker = await BackupStateAsync();

            var registered = await Restored().ApplyAsync(marker, Token);

            Assert.Equal([FaultPoint.RunsReserved, FaultPoint.RunsRegistered], faults.Points);
            Assert.Single(state.Calls, call => call == nameof(IPublisherStateStore.RegisterRunsAsync));
            Assert.Equal((marker.Content.Version + 1, registered.StoreVersion), (registered.Content.Version, (await markers.ReadAsync(Token)).StoreVersion));
            // The old ones abandoned now; the done and the abandoned left alone.
            foreach (var old in Recorded)
            {
                var stored = state.ExportRuns.Single(run => run.TableName == old.TableName && run.RunNumber == old.RunNumber);
                Assert.Equal(Unfinished([old]).Any() ? old with { State = RunState.Abandoned, CompletedUtc = Now } : old, stored);
            }
            // Each in its old one's place, in table and number order, numbered above the marker's and gcap's numbers, which
            // the marker holds now.
            var renewed = state.ExportRuns.Where(run => Recorded.Any(old => old.TableName == run.TableName && old.RunNumber == run.RunNumber) == false).ToList();
            Assert.Equal(Unfinished(Recorded).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).Select(Reads), renewed.OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).Select(Reads));
            Assert.Equal([("DiagnosticIds2", 4), ("LogRecords2", 7), ("StatusData2", 9), ("StatusData2", 10)], renewed.Select(run => (run.TableName, run.RunNumber)).Order());
            Assert.Equal((7, 4, 10), (registered.Content.Runs["LogRecords2"].LastRunNumber, registered.Content.Runs["DiagnosticIds2"].LastRunNumber, registered.Content.Runs["StatusData2"].LastRunNumber));
            Assert.All(renewed, run => Assert.Equal((Generation, RunState.Registered, (string)null, 1, 0L, (DateTime?)null), (run.Generation, run.State, run.ResumeAfter, run.NextChunkNumber, run.RecordsWritten, run.CompletedUtc)));
            // Tags fixed afresh, none below the old ones': a stream's the highest position its table used (the marker's
            // published tag), class S's its new number, and a writer gap's repair's at its first read.
            Assert.Equal(
                [("DiagnosticIds2", 4L), ("LogRecords2", 90L), ("StatusData2", 45L), ("StatusData2", 0L)],
                renewed.OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).Select(run => (run.TableName, run.PositionTag)));
        }

        [Fact]
        public async Task WithNoUnfinishedRun_NothingIsWritten()
        {
            var marker = await BackupStateAsync();
            foreach (var run in Unfinished(Recorded))
            {
                state.ReplaceExportRun(run with { State = RunState.Done, CompletedUtc = Now });
            }
            var calls = state.Calls.Count;

            Assert.Same(marker, await Restored().ApplyAsync(marker, Token));

            Assert.Equal([nameof(IPublisherStateStore.ReadUnfinishedRunsAsync)], state.Calls.Skip(calls));
            Assert.Empty(faults.Points);
            Assert.Equal(Recorded.Length, state.ExportRuns.Count);
        }

        [Theory]
        [InlineData(FaultPoint.RunsReserved)]
        [InlineData(FaultPoint.RunsRegistered)]
        public async Task ACrash_LeavesTheRunsToTheNextStart_WhichRegistersThemAgain_UnderNewerNumbers(FaultPoint point)
        {
            var marker = await BackupStateAsync();
            faults = new TestCycleFaults { CrashAt = point };
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => Restored().ApplyAsync(marker, Token))).Point);
            faults = new TestCycleFaults();

            await Restored().ApplyAsync(await markers.ReadAsync(Token), Token);

            // One unfinished run in each old one's place, above the numbers the crashed registration took; the old ones,
            // and the crashed registration's runs if it inserted them, abandoned.
            var unfinished = Unfinished(state.ExportRuns).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).ToList();
            Assert.Equal([("DiagnosticIds2", 5), ("LogRecords2", 8), ("StatusData2", 11), ("StatusData2", 12)], unfinished.Select(run => (run.TableName, run.RunNumber)));
            Assert.Equal(Unfinished(Recorded).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).Select(Reads), unfinished.Select(Reads));
            Assert.Equal(1 + 4 + (point == FaultPoint.RunsRegistered ? 4 : 0), state.ExportRuns.Count(run => run.State == RunState.Abandoned));
            Assert.Equal(Recorded.Length + 4 + (point == FaultPoint.RunsRegistered ? 4 : 0), state.ExportRuns.Count);
        }

        [Fact]
        public async Task ARunThatFinishedAfterTheRead_RegistersNothing()
        {
            var marker = await BackupStateAsync();
            state.Before = name =>
            {
                if (name == nameof(IPublisherStateStore.RegisterRunsAsync))
                {
                    state.ReplaceExportRun(Recorded[1] with { State = RunState.Done, CompletedUtc = Now });
                }
            };

            Assert.Contains("isn't unfinished any more", (await Assert.ThrowsAsync<InvalidOperationException>(() => Restored().ApplyAsync(marker, Token))).Message);

            // Nothing inserted or abandoned: the runs as recorded, but the export done since.
            Assert.Equal(Recorded.Select((run, index) => index == 1 ? run with { State = RunState.Done, CompletedUtc = Now } : run), state.ExportRuns.OrderBy(run => Array.FindIndex(Recorded, old => old.TableName == run.TableName && old.RunNumber == run.RunNumber)));
        }
    }
}
