using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's <c>gcap</c> state, the same cases on the tests' in-memory state and on each engine: the instance
    /// row, the cursors, a pending cycle and its files, applying and discarding it, a generation's start, the writer
    /// statuses, the runs and the purge summaries they consume, the tables they switch, and the manifest's pages, ids and
    /// purge. Each write is all or nothing; a cursor and a run only move forward.
    /// </summary>
    public abstract class PublisherStateContractTests
    {
        protected const string TableA = "ContractTest2";
        protected const string ServiceA = "ContractTestProcessor2";
        protected const string TableB = "ContractTest3";
        protected const string ServiceB = "ContractTestProcessor3";

        protected static readonly GcapStream StreamA = new(TableA, ServiceA, GcapTableClass.InsertOnlyFeed, "DateTime", GcapKeyPrecision.OneMicrosecond, "RecordCreationTimeUtc", GcapLocatorPolicy.DeviceFeed);
        protected static readonly GcapStream StreamB = new(TableB, ServiceB, GcapTableClass.InsertOnlyFeed, "DateTime", GcapKeyPrecision.OneMicrosecond, "RecordCreationTimeUtc", GcapLocatorPolicy.DeviceFeed);

        protected static CancellationToken Token => TestContext.Current.CancellationToken;

        protected abstract IPublisherStateStore State { get; }

        protected abstract IManifestStore Manifest { get; }

        /// <summary>Prepares the state for one test: an instance row as the script leaves it, and no test rows.</summary>
        protected abstract Task PrepareAsync();

        protected abstract Task<long> AddManifestEntryAsync(ManifestEntry entry);

        protected abstract Task AddExportRunAsync(string tableName, int runNumber, short state);

        protected abstract Task<short> ReadExportRunStateAsync(string tableName, int runNumber);

        // A published-table row, switched on unless said otherwise, its switch's time now unless given.
        protected abstract Task SetPublishedTableAsync(string tableName, DateTime? skippedKeyMin, bool enabled = true, DateTime? enabledChangedUtc = null);

        protected abstract Task<DateTime?> ReadSkippedKeyMinAsync(string tableName);

        protected abstract Task AddWriterStatusAsync(WriterStatusRow row);

        protected abstract Task SetResetPendingAsync(bool resetPending);

        protected abstract Task<DateTime?> ReadExportRunCompletedUtcAsync(string tableName, int runNumber);

        /// <summary>Adds <paramref name="summary"/> under a new id, which it returns.</summary>
        protected abstract Task<long> AddPurgeSummaryAsync(PurgeSummaryRow summary);

        /// <summary>
        /// A summary of two batches, 400 rows and an hour of stamps, with a day of keys from <paramref name="keyMin"/>.
        /// </summary>
        protected Task<long> AddPurgeSummaryAsync(string tableName, string serviceId, long firstId, long lastId, DateTime? keyMin = null)
        {
            return AddPurgeSummaryAsync(new PurgeSummaryRow(0, tableName, serviceId, firstId, lastId, 2, 400, Utc(2026, 10, 1), Utc(2026, 10, 1, 1), keyMin, keyMin?.AddDays(1), null));
        }

        /// <summary>The test tables' purge summaries, by their first manifest id.</summary>
        protected abstract Task<IReadOnlyList<(string Table, string Service, long FirstId)>> ReadPurgeSummariesAsync();

        /// <summary>Adds <paramref name="row"/> under a new id, which it returns, as the adapter inserts one.</summary>
        protected abstract Task<long> AddWriterGapAsync(WriterGapRow row);

        protected static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0, int microsecond = 0)
        {
            return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).AddTicks(microsecond * 10L);
        }

        protected static ManifestEntry Entry(string tableName, string serviceId, int recordCount = 100, byte[] locator = null, GcapLocatorKind locatorKind = GcapLocatorKind.Window)
        {
            return new ManifestEntry(0, tableName, serviceId, GcapManifestEntry.BatchEntryKind, 4200, recordCount,
                Utc(2026, 10, 22, 9, 15, 0, 123456), Utc(2026, 10, 22, 9, 15, 2, 654321),
                Utc(2026, 10, 22, 9, 14, 58, 1), Utc(2026, 10, 22, 9, 15, 3, 999999),
                Utc(2026, 10, 22, 8, 0, 0, 10), Utc(2026, 10, 22, 9, 15, 0, 20),
                locatorKind, locator, default);
        }

        static ManifestFingerprint At(long id) => new(id, Utc(2026, 10, 22, 9, 0, 0), Utc(2026, 10, 22, 9, 0, 1), 10);

        static PendingCycleRow Cycle(long cycleNumber, CycleEffects effects = null) => new(
            cycleNumber, Guid.NewGuid(), cycleNumber + 1, 20261022091500, "3f9a1c0e7b2d", "\"0x8DD1234567890AB\"", (effects ?? CycleEffects.None).ToJson(), "{\"events\":[]}");

        static PendingFileRow DataFile(long cycleNumber, string name = "LogRecords2_20261022091500_3f9a1c0e7b2d_stream_0000000000000000101-0000000000000000140_000001.parquet") => new(
            0, cycleNumber, PendingFileRole.Data, $"LogRecords2/2026/10/22/{name}", "LogRecords2", OutputKind.Stream, "LogRecordProcessor2",
            101, 140, null, null, 1, Utc(2026, 10, 21, 23, 59, 59, 999999), Utc(2026, 10, 22, 9, 15, 0, 1), "{\"groups\":[]}",
            12000, 345678, new string('a', 64), new string('b', 32), PendingFileState.Recorded);

        static PendingFileRow LogFile(long cycleNumber) => new(
            0, cycleNumber, PendingFileRole.Log, "publication_log/2026/10/22/publication_log_20261022091500_3f9a1c0e7b2d_0000000000000000042.parquet", null, null, null,
            null, null, null, null, null, null, null, null, 3, 4096, new string('c', 64), new string('d', 32), PendingFileState.Recorded);

        async Task<IReadOnlyDictionary<(string, string), long>> TestCursorsAsync()
        {
            return (await State.ReadStreamProgressAsync(Token)).Where(row => row.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
        }

        async Task<List<PublishedTableRow>> TestPublishedTablesAsync()
        {
            return (await State.ReadPublishedTablesAsync(Token)).Where(row => row.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).OrderBy(row => row.TableName, StringComparer.Ordinal).ToList();
        }

        static NewExportRun IntervalSnapshot(string tableName, int runNumber) => new(new RunRequest(tableName, RunKind.Snapshot, RunReasons.Interval), runNumber, 20261022091500, runNumber);

        [Fact]
        public async Task Instance_ReadsAsTheScriptLeftIt()
        {
            await PrepareAsync();
            var instance = await State.ReadInstanceAsync(Token);
            Assert.NotEqual(Guid.Empty, instance.InstanceId);
            Assert.Null(instance.DestinationId);
            Assert.Null(instance.SourceName);
            Assert.Null(instance.ClearFingerprintUtc);
            Assert.Null(instance.PendingGeneration);
            Assert.False(instance.ResetPending);
            Assert.Null(instance.LastAppliedLogNumber);
        }

        [Fact]
        public async Task EnsureStreamProgress_AddsMissingCursorsAtZero_AndKeepsTheOthers()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA], Token);
            Assert.Equal(new Dictionary<(string, string), long> { [(TableA, ServiceA)] = 0 }, await TestCursorsAsync());

            await State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(5))], []), Token);
            await State.EnsureStreamProgressAsync([StreamA, StreamB], Token);
            Assert.Equal(new Dictionary<(string, string), long> { [(TableA, ServiceA)] = 5, [(TableB, ServiceB)] = 0 }, await TestCursorsAsync());
        }

        [Fact]
        public async Task RecordCycle_ThenReadPending_GivesBackTheCycleAndItsFiles()
        {
            await PrepareAsync();
            var cycle = Cycle(41, new CycleEffects([new StreamEffect(TableA, ServiceA, At(140))], []));
            var recorded = await State.RecordCycleAsync(cycle, [DataFile(41), LogFile(41)], Token);
            Assert.Equal(2, recorded.Count);
            Assert.All(recorded, file => Assert.True(file.Id > 0));
            Assert.NotEqual(recorded[0].Id, recorded[1].Id);

            var pending = await State.ReadPendingAsync(Token);
            Assert.Empty(pending.StrayFiles);
            var only = Assert.Single(pending.Cycles);
            Assert.Equal(cycle, only.Cycle);
            Assert.Equal(recorded.OrderBy(file => file.Id), only.Files.OrderBy(file => file.Id));
            Assert.Equal(cycle.Effects, only.Cycle.Effects);
        }

        [Fact]
        public async Task RecordCycle_RefusesASecondPendingCycle_AndRecordsNothingOfIt()
        {
            await PrepareAsync();
            var first = Cycle(41);
            await State.RecordCycleAsync(first, [DataFile(41)], Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.RecordCycleAsync(Cycle(42), [DataFile(42), LogFile(42)], Token));

            var pending = await State.ReadPendingAsync(Token);
            Assert.Equal(first, Assert.Single(pending.Cycles).Cycle);
            Assert.Single(pending.Cycles[0].Files);
            Assert.Empty(pending.StrayFiles);
        }

        [Fact]
        public async Task MarkFileWritten_AndUpdateRebuiltFile_ChangeOnlyThatFile()
        {
            await PrepareAsync();
            var recorded = await State.RecordCycleAsync(Cycle(41), [DataFile(41), DataFile(41, "LogRecords2_20261022091500_3f9a1c0e7b2d_stream_0000000000000000141-0000000000000000150_000001.parquet"), LogFile(41)], Token);

            await State.MarkFileWrittenAsync(recorded[0].Id, Token);
            var rebuilt = recorded[1] with { RecordCount = 11999, ByteSize = 345000, Sha256 = new string('e', 64), Md5 = new string('f', 32), KeyFrom = Utc(2026, 10, 22, 0, 0, 0, 5), KeyTo = Utc(2026, 10, 22, 9, 0, 0, 6) };
            await State.UpdateRebuiltFileAsync(rebuilt, Token);

            var files = (await State.ReadPendingAsync(Token)).Cycles.Single().Files.ToDictionary(file => file.Id);
            Assert.Equal(recorded[0] with { State = PendingFileState.Written }, files[recorded[0].Id]);
            Assert.Equal(rebuilt, files[recorded[1].Id]);
            Assert.Equal(recorded[2], files[recorded[2].Id]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.MarkFileWrittenAsync(recorded.Max(file => file.Id) + 1000, Token));
        }

        [Fact]
        public async Task CompleteCycle_AppliesTheEffects_RecordsTheLogNumber_AndDeletesThePendingRows()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA, StreamB], Token);
            var effects = new CycleEffects([new StreamEffect(TableA, ServiceA, At(140))], []);
            await State.RecordCycleAsync(Cycle(41, effects), [DataFile(41), LogFile(41)], Token);

            Assert.True(await State.CompleteCycleAsync(41, effects, 42, Token));
            Assert.Equal(new Dictionary<(string, string), long> { [(TableA, ServiceA)] = 140, [(TableB, ServiceB)] = 0 }, await TestCursorsAsync());
            Assert.Equal(42, (await State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
            var pending = await State.ReadPendingAsync(Token);
            Assert.Empty(pending.Cycles);
            Assert.Empty(pending.StrayFiles);

            // Applied already, as after a commit whose response was lost: nothing changes.
            Assert.False(await State.CompleteCycleAsync(41, new CycleEffects([new StreamEffect(TableA, ServiceA, At(150))], []), 43, Token));
            Assert.Equal(140, (await TestCursorsAsync())[(TableA, ServiceA)]);
            Assert.Equal(42, (await State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
        }

        [Fact]
        public async Task CompleteCycle_ThatWouldMoveACursorBack_ChangesNothing()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA, StreamB], Token);
            await State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(140))], []), Token);
            var backwards = new CycleEffects([new StreamEffect(TableB, ServiceB, At(9)), new StreamEffect(TableA, ServiceA, At(139))], []);
            await State.RecordCycleAsync(Cycle(41, backwards), [DataFile(41)], Token);

            await Assert.ThrowsAsync<InvalidOperationException>(() => State.CompleteCycleAsync(41, backwards, 42, Token));
            Assert.Equal(new Dictionary<(string, string), long> { [(TableA, ServiceA)] = 140, [(TableB, ServiceB)] = 0 }, await TestCursorsAsync());
            Assert.Null((await State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
            Assert.Single((await State.ReadPendingAsync(Token)).Cycles);
        }

        [Fact]
        public async Task ApplyEffects_MovesCursorsForwardOrNowhere_AndKeepsTheLowestSkippedKey()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA], Token);
            await SetPublishedTableAsync(TableB, null);

            await State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(3))], [new TableEffect(TableB, Utc(2025, 3, 1, 0, 0, 0, 7))]), Token);
            await State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(3))], [new TableEffect(TableB, Utc(2025, 4, 1))]), Token);
            Assert.Equal(3, (await TestCursorsAsync())[(TableA, ServiceA)]);
            Assert.Equal(Utc(2025, 3, 1, 0, 0, 0, 7), await ReadSkippedKeyMinAsync(TableB));
            await State.ApplyEffectsAsync(new CycleEffects([], [new TableEffect(TableB, Utc(2025, 2, 1))]), Token);
            Assert.Equal(Utc(2025, 2, 1), await ReadSkippedKeyMinAsync(TableB));

            // Back, unknown or partly unknown: refused whole.
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(2))], []), Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(9)), new StreamEffect(TableB, ServiceB, At(9))], []), Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(9))], [new TableEffect(TableA, Utc(2020, 1, 1))]), Token));
            Assert.Equal(new Dictionary<(string, string), long> { [(TableA, ServiceA)] = 3 }, await TestCursorsAsync());
            Assert.Equal(Utc(2025, 2, 1), await ReadSkippedKeyMinAsync(TableB));
        }

        [Fact]
        public async Task EnsurePublishedTables_AddsEachMissingRow_SwitchedAsGiven_AndKeepsTheRowsThere()
        {
            await PrepareAsync();
            await SetPublishedTableAsync(TableB, Utc(2025, 3, 1, 0, 0, 0, 7));

            await State.EnsurePublishedTablesAsync(new Dictionary<string, bool>(StringComparer.Ordinal) { [TableA] = false, [TableB] = false }, Token);
            // Again, switched otherwise: the rows stay as they are.
            await State.EnsurePublishedTablesAsync(new Dictionary<string, bool>(StringComparer.Ordinal) { [TableA] = true, [TableB] = false }, Token);

            var rows = await TestPublishedTablesAsync();
            Assert.Equal(
                [(TableA, false, (DateTime?)null, (DateTime?)null), (TableB, true, (DateTime?)Utc(2025, 3, 1, 0, 0, 0, 7), (DateTime?)null)],
                rows.Select(row => (row.TableName, row.Enabled, row.SkippedKeyMin, row.LastSnapshotStartedUtc)));
            Assert.All(rows, row => Assert.Equal(DateTimeKind.Utc, row.EnabledChangedUtc.Kind));
            Assert.All(rows, row => Assert.True(row.EnabledChangedUtc > Utc(2026, 1, 1)));
        }

        [Fact]
        public async Task ASnapshotsStart_RaisesItsTablesLastStart_NeverLowersIt_AndLeavesItsSkippedKey()
        {
            await PrepareAsync();
            await SetPublishedTableAsync(TableA, Utc(2025, 3, 1));
            await State.RegisterRunsAsync([IntervalSnapshot(TableA, 1), IntervalSnapshot(TableA, 2)], Token);
            var first = new RunEffect(TableA, 1, RunState.Running, "{\"after\":[1]}", 2, null, 10, 1, null, Utc(2026, 10, 22, 9, 15, 0, 7));

            await State.ApplyEffectsAsync(new CycleEffects([], [], [first]), Token);
            Assert.Equal(Utc(2026, 10, 22, 9, 15, 0, 7), (await TestPublishedTablesAsync()).Single().LastSnapshotStartedUtc);

            // An earlier start leaves it, though its run moves on; a later one raises it; a read with none leaves it.
            await State.ApplyEffectsAsync(new CycleEffects([], [], [new RunEffect(TableA, 2, RunState.Running, "{\"after\":[1]}", 2, null, 10, 2, null, Utc(2026, 10, 22, 9, 0))]), Token);
            Assert.Equal(Utc(2026, 10, 22, 9, 15, 0, 7), (await TestPublishedTablesAsync()).Single().LastSnapshotStartedUtc);
            Assert.Equal([(1, RunState.Running), (2, RunState.Running)], (await TestRunsAsync()).Select(run => (run.RunNumber, run.State)));
            await State.ApplyEffectsAsync(new CycleEffects([], [], [first with { NextChunkNumber = 3, RecordsWritten = 20, SnapshotStartedUtc = Utc(2026, 10, 22, 10, 0) }]), Token);
            Assert.Equal(Utc(2026, 10, 22, 10, 0), (await TestPublishedTablesAsync()).Single().LastSnapshotStartedUtc);
            await State.ApplyEffectsAsync(new CycleEffects([], [], [first with { State = RunState.Done, NextChunkNumber = 4, RecordsWritten = 30, SnapshotStartedUtc = null }]), Token);
            Assert.Equal(Utc(2026, 10, 22, 10, 0), (await TestPublishedTablesAsync()).Single().LastSnapshotStartedUtc);
            Assert.Equal(Utc(2025, 3, 1), await ReadSkippedKeyMinAsync(TableA));
        }

        [Fact]
        public async Task ASnapshotsStart_WithoutItsTablesRow_ChangesNothing()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA], Token);
            await State.RegisterRunsAsync([IntervalSnapshot(TableB, 1)], Token);
            var started = new RunEffect(TableB, 1, RunState.Running, "{\"after\":[1]}", 2, null, 10, 1, null, Utc(2026, 10, 22, 9, 15));

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(7))], [], [started]), Token));

            Assert.Contains($"Table {TableB} has no row in gcap.PublishedTable.", refused.Message);
            Assert.Equal(RunState.Registered, (await TestRunsAsync()).Single().State);
            Assert.Equal(0, (await TestCursorsAsync())[(TableA, ServiceA)]);
            Assert.Empty(await TestPublishedTablesAsync());
        }

        [Fact]
        public async Task DiscardPendingCycle_DeletesItAndItsFiles_AndAppliesNothing()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA], Token);
            var effects = new CycleEffects([new StreamEffect(TableA, ServiceA, At(140))], []);
            await State.RecordCycleAsync(Cycle(41, effects), [DataFile(41), LogFile(41)], Token);

            await State.DiscardPendingCycleAsync(41, Token);
            var pending = await State.ReadPendingAsync(Token);
            Assert.Empty(pending.Cycles);
            Assert.Empty(pending.StrayFiles);
            Assert.Equal(0, (await TestCursorsAsync())[(TableA, ServiceA)]);
            Assert.Null((await State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
        }

        [Fact]
        public async Task AGenerationsStart_IsRecorded_ThenClearedOrCompleted_AbandoningUnfinishedRuns()
        {
            await PrepareAsync();
            await SetResetPendingAsync(true);
            await AddExportRunAsync(TableA, 1, 0);
            await AddExportRunAsync(TableA, 2, 1);
            await AddExportRunAsync(TableA, 3, 2);

            await State.RecordPendingGenerationAsync(20261022091500, "3f9a1c0e7b2d", "first publish", Token);
            var recorded = await State.ReadInstanceAsync(Token);
            Assert.Equal(20261022091500, recorded.PendingGeneration);
            Assert.Equal("3f9a1c0e7b2d", recorded.PendingGenerationToken);
            Assert.Equal("first publish", recorded.PendingGenerationReason);

            await State.ClearPendingGenerationAsync(Token);
            var cleared = await State.ReadInstanceAsync(Token);
            Assert.Null(cleared.PendingGeneration);
            Assert.Null(cleared.PendingGenerationToken);
            Assert.Null(cleared.PendingGenerationReason);
            Assert.True(cleared.ResetPending);

            await State.RecordPendingGenerationAsync(20261022100000, "0a1b2c3d4e5f", "reset", Token);
            var destination = Guid.NewGuid();
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.CompleteGenerationStartAsync(new GenerationStartRecord(20261022091500, destination, "demo_fleet", null, 0, [], []), Token));
            Assert.Equal(0, await ReadExportRunStateAsync(TableA, 1));

            await State.CompleteGenerationStartAsync(new GenerationStartRecord(20261022100000, destination, "demo_fleet", Utc(2026, 1, 5, 10, 30, 0, 250), 41, [], []), Token);
            var started = await State.ReadInstanceAsync(Token);
            Assert.Equal(destination, started.DestinationId);
            Assert.Equal("demo_fleet", started.SourceName);
            Assert.Equal(Utc(2026, 1, 5, 10, 30, 0, 250), started.ClearFingerprintUtc);
            Assert.Equal(41, started.LastAppliedLogNumber);
            Assert.False(started.ResetPending);
            Assert.Null(started.PendingGeneration);
            Assert.Null(started.PendingGenerationToken);
            Assert.Null(started.PendingGenerationReason);
            Assert.Equal(3, await ReadExportRunStateAsync(TableA, 1));
            Assert.Equal(3, await ReadExportRunStateAsync(TableA, 2));
            Assert.Equal(2, await ReadExportRunStateAsync(TableA, 3));
            Assert.NotNull(await ReadExportRunCompletedUtcAsync(TableA, 1));
        }

        [Fact]
        public async Task AGenerationsStart_RegistersItsFirstRuns_AndDropsTheSummariesTheyCover_AllOrNothing()
        {
            await PrepareAsync();
            await AddExportRunAsync(TableA, 2, 1);
            // TableA's covered from a cutoff: the summary below it stays, the one at it and the one without keys go.
            // TableB's stream covered whole: its summary goes, another service's stays.
            await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2025, 6, 30, 23, 59, 59, 999999));
            await AddPurgeSummaryAsync(TableA, ServiceA, 141, 175, Utc(2025, 7, 1));
            await AddPurgeSummaryAsync(TableA, ServiceA, 176, 180);
            await AddPurgeSummaryAsync(TableB, ServiceB, 500, 900, Utc(2024, 3, 1));
            await AddPurgeSummaryAsync(TableB, ServiceA, 901, 950, Utc(2024, 3, 1));
            (string, string, long)[] summaries = [(TableA, ServiceA, 101), (TableA, ServiceA, 141), (TableA, ServiceA, 176), (TableB, ServiceB, 500), (TableB, ServiceA, 901)];
            Assert.Equal(summaries, await ReadPurgeSummariesAsync());
            await State.RecordPendingGenerationAsync(20261022100000, "0a1b2c3d4e5f", "first publish", Token);
            var export = new NewExportRun(new RunRequest(TableA, RunKind.Export, RunReasons.FirstStart, CutoffFrom: Utc(2025, 7, 1), NextPeriodStart: Utc(2025, 7, 1)), 3, 20261022100000, 180);
            var snapshot = new NewExportRun(new RunRequest(TableB, RunKind.Snapshot, RunReasons.FirstStart), 1, 20261022100000, 900);
            PurgeCover[] covers = [new(TableA, ServiceA, Utc(2025, 7, 1)), new(TableB, ServiceB, null)];
            var destination = Guid.NewGuid();

            // A run numbered at or below its table's last fails the whole start.
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.CompleteGenerationStartAsync(new GenerationStartRecord(20261022100000, destination, "demo_fleet", null, 41, [export with { RunNumber = 2 }, snapshot], covers), Token));
            Assert.Equal(20261022100000, (await State.ReadInstanceAsync(Token)).PendingGeneration);
            Assert.Equal([(TableA, 2, RunState.Running)], (await TestRunsAsync()).Select(run => (run.TableName, run.RunNumber, run.State)));
            Assert.Equal(summaries, await ReadPurgeSummariesAsync());

            await State.CompleteGenerationStartAsync(new GenerationStartRecord(20261022100000, destination, "demo_fleet", null, 41, [export, snapshot], covers), Token);
            Assert.Null((await State.ReadInstanceAsync(Token)).PendingGeneration);
            Assert.Equal(3, await ReadExportRunStateAsync(TableA, 2));
            var registered = await TestRunsAsync();
            (string, int, RunKind, long, DateTime?, DateTime?)[] runs = [(TableA, 3, RunKind.Export, 180, Utc(2025, 7, 1), Utc(2025, 7, 1)), (TableB, 1, RunKind.Snapshot, 900, null, null)];
            Assert.Equal(runs, registered.Select(run => (run.TableName, run.RunNumber, run.Kind, run.PositionTag, run.CutoffFrom, run.NextPeriodStart)));
            Assert.All(registered, run => Assert.Equal((RunState.Registered, RunReasons.FirstStart, 20261022100000L), (run.State, run.Reason, run.Generation)));
            Assert.Equal([(TableA, ServiceA, 101L), (TableB, ServiceA, 901L)], await ReadPurgeSummariesAsync());
        }

        [Fact]
        public async Task Runs_AreRegisteredAsAsked_ThenReadUnfinished_InTableAndNumberOrder()
        {
            await PrepareAsync();
            await AddExportRunAsync(TableA, 3, 2);
            var before = DateTime.UtcNow;
            var export = new NewExportRun(new RunRequest(TableA, RunKind.Export, RunReasons.Reexport, "request-17", CutoffFrom: Utc(2025, 3, 1, 0, 0, 0, 1), NextPeriodStart: Utc(2025, 3, 1)), 4, 20261022091500, 140);
            var repair = new NewExportRun(new RunRequest(TableB, RunKind.Repair, RunReasons.WriterGap, KeyMin: Utc(2026, 9, 1, 0, 0, 0, 7), KeyMax: Utc(2026, 9, 2), StampMin: Utc(2026, 10, 1), StampMax: Utc(2026, 10, 1, 0, 15)), 1, 20261022091500, 0);
            var snapshot = new NewExportRun(new RunRequest(TableA, RunKind.Snapshot, RunReasons.Interval), 5, 20261022091500, 5);
            await State.RegisterRunsAsync([repair, export, snapshot], Token);

            var unfinished = await TestRunsAsync();
            Assert.Equal([(TableA, 4), (TableA, 5), (TableB, 1)], unfinished.Select(run => (run.TableName, run.RunNumber)));
            var read = unfinished[0];
            Assert.Equal(new ExportRunRow(TableA, 4, RunKind.Export, RunReasons.Reexport, "request-17", 20261022091500, 140, Utc(2025, 3, 1, 0, 0, 0, 1), null, null, null, null, Utc(2025, 3, 1), null, 1, 0, RunState.Registered, read.RegisteredUtc, null), read);
            Assert.Equal(DateTimeKind.Utc, read.RegisteredUtc.Kind);
            Assert.InRange(read.RegisteredUtc, before.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5));
            Assert.Equal((RunKind.Snapshot, RunReasons.Interval, 5L), (unfinished[1].Kind, unfinished[1].Reason, unfinished[1].PositionTag));
            Assert.Equal((Utc(2026, 9, 1, 0, 0, 0, 7), Utc(2026, 9, 2), Utc(2026, 10, 1), Utc(2026, 10, 1, 0, 15)), (unfinished[2].KeyMin.Value, unfinished[2].KeyMax.Value, unfinished[2].StampMin.Value, unfinished[2].StampMax.Value));

            var last = await State.ReadLastRunNumbersAsync(Token);
            Assert.Equal(5, last[TableA]);
            Assert.Equal(1, last[TableB]);
        }

        [Fact]
        public async Task RegisterRuns_RefusesANumberNotAboveItsTables_AndInsertsNothing()
        {
            await PrepareAsync();
            await AddExportRunAsync(TableA, 5, 2);
            var fresh = new NewExportRun(new RunRequest(TableB, RunKind.Snapshot, RunReasons.Interval), 1, 20261022091500, 1);
            foreach (var taken in new[] { 5, 4 })
            {
                var reused = new NewExportRun(new RunRequest(TableA, RunKind.Snapshot, RunReasons.Interval), taken, 20261022091500, taken);
                Assert.Contains("only rise", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([fresh, reused], Token))).Message);
            }
            var twice = new NewExportRun(new RunRequest(TableA, RunKind.Snapshot, RunReasons.Interval), 6, 20261022091500, 6);
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([twice, twice], Token));

            var last = await State.ReadLastRunNumbersAsync(Token);
            Assert.Equal(5, last[TableA]);
            Assert.False(last.ContainsKey(TableB));
            Assert.Empty(await TestRunsAsync());
        }

        [Fact]
        public async Task RunEffects_MoveARunForward_AndADoneRunTakesNoMore()
        {
            await PrepareAsync();
            await State.RegisterRunsAsync([new NewExportRun(new RunRequest(TableA, RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Utc(2025, 1, 1)), 1, 20261022091500, 140)], Token);

            var running = new RunEffect(TableA, 1, RunState.Running, "{\"after\":[1]}", 3, Utc(2025, 2, 1, 0, 0, 0, 3), 20000, 140, null);
            // No cycle registers or abandons a run.
            foreach (var other in new[] { RunState.Registered, RunState.Abandoned })
            {
                await Assert.ThrowsAsync<ArgumentException>(() => State.ApplyEffectsAsync(new CycleEffects([], [], [running with { State = other }]), Token));
            }
            Assert.Equal(RunState.Registered, (await TestRunsAsync()).Single().State);
            await State.ApplyEffectsAsync(new CycleEffects([], [], [running]), Token);
            var read = (await TestRunsAsync()).Single();
            Assert.Equal((RunState.Running, "{\"after\":[1]}", 3, Utc(2025, 2, 1, 0, 0, 0, 3), 20000L, 140L), (read.State, read.ResumeAfter, read.NextChunkNumber, read.NextPeriodStart.Value, read.RecordsWritten, read.PositionTag));
            Assert.Null(read.CompletedUtc);

            // The same progress again moves nothing back; then the run's end.
            await State.ApplyEffectsAsync(new CycleEffects([], [], [running]), Token);
            var done = running with { State = RunState.Done, ResumeAfter = "{\"after\":[9]}", NextChunkNumber = 5, RecordsWritten = 31000 };
            await State.ApplyEffectsAsync(new CycleEffects([], [], [done]), Token);
            Assert.Empty(await TestRunsAsync());
            Assert.Equal(2, await ReadExportRunStateAsync(TableA, 1));
            Assert.Equal(DateTimeKind.Utc, (await ReadExportRunCompletedUtcAsync(TableA, 1)).Value.Kind);

            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([], [], [done]), Token));
        }

        [Fact]
        public async Task RunEffects_ThatWouldMoveARunBack_OrChangeItsTag_ChangeNothing()
        {
            await PrepareAsync();
            await State.EnsureStreamProgressAsync([StreamA], Token);
            await State.RegisterRunsAsync([new NewExportRun(new RunRequest(TableA, RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Utc(2025, 2, 1)), 1, 20261022091500, 140)], Token);
            var running = new RunEffect(TableA, 1, RunState.Running, "{\"after\":[1]}", 3, Utc(2025, 2, 1), 20000, 140, null);
            await State.ApplyEffectsAsync(new CycleEffects([], [], [running]), Token);

            foreach (var wrong in new[]
            {
                running with { NextChunkNumber = 2 },
                running with { RecordsWritten = 19999 },
                running with { NextPeriodStart = Utc(2025, 1, 31, 23, 59, 59, 999999) },
                running with { NextPeriodStart = null },
                running with { PositionTag = 141 },
                running with { PositionTag = 0 },
                running with { RunNumber = 2 },
                running with { TableName = TableB },
            })
            {
                // A stream's move in the same effects is undone with it.
                await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, At(7))], [], [wrong]), Token));
            }
            Assert.Equal(0, (await TestCursorsAsync())[(TableA, ServiceA)]);
            var read = (await TestRunsAsync()).Single();
            Assert.Equal((3, 20000L, Utc(2025, 2, 1), 140L, RunState.Running), (read.NextChunkNumber, read.RecordsWritten, read.NextPeriodStart.Value, read.PositionTag, read.State));
        }

        [Fact]
        public async Task AWriterGapRepair_TakesItsTagAtItsFirstRead_AndKeepsIt()
        {
            await PrepareAsync();
            await State.RegisterRunsAsync(
            [
                new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.WriterGap, StampMin: Utc(2026, 10, 1)), 1, 20261022091500, 0),
                new NewExportRun(new RunRequest(TableB, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 1), KeyMax: Utc(2026, 9, 2)), 1, 20261022091500, 0),
            ], Token);
            var first = new RunEffect(TableA, 1, RunState.Running, null, 1, null, 0, 99, null);
            await State.ApplyEffectsAsync(new CycleEffects([], [], [first]), Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([], [], [first with { PositionTag = 100 }]), Token));
            // Only a writer-gap repair's tag waits: any other run's 0 is its tag.
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.ApplyEffectsAsync(new CycleEffects([], [], [new RunEffect(TableB, 1, RunState.Running, null, 1, null, 0, 5, null)]), Token));
            Assert.Equal([99L, 0L], (await TestRunsAsync()).Select(run => run.PositionTag));
        }

        [Fact]
        public async Task Manifest_GivesAStreamsHighestPurgedId()
        {
            await PrepareAsync();
            Assert.Null(await Manifest.ReadHighestPurgedIdAsync(TableA, ServiceA, Token));
            await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140);
            await AddPurgeSummaryAsync(TableA, ServiceA, 141, 175);
            await AddPurgeSummaryAsync(TableB, ServiceB, 500, 900);
            Assert.Equal(175, await Manifest.ReadHighestPurgedIdAsync(TableA, ServiceA, Token));
            Assert.Null(await Manifest.ReadHighestPurgedIdAsync(TableA, ServiceB, Token));
        }

        [Fact]
        public async Task PurgeSummaries_AreReadWhole_InIdOrder_AsUtc()
        {
            await PrepareAsync();
            var keyed = new PurgeSummaryRow(0, TableA, ServiceA, 101, 140, 7, 12_345_678_901, Utc(2026, 10, 1, 8, 0, 0, 1), Utc(2026, 10, 1, 9, 30, 0, 999999), Utc(2026, 9, 1, 0, 0, 0, 7), Utc(2026, 9, 9, 23, 59, 59, 999999),
                "[{\"KeyMin\":\"2026-09-01T00:00:00.0000070Z\",\"KeyMax\":\"2026-09-09T23:59:59.9999990Z\"}]");
            var keyless = new PurgeSummaryRow(0, TableB, ServiceB, 500, 500, 1, 0, Utc(2026, 10, 2), Utc(2026, 10, 2), null, null, null);
            var first = await AddPurgeSummaryAsync(keyed);
            var second = await AddPurgeSummaryAsync(keyless);

            var read = (await State.ReadPurgeSummariesAsync(Token)).Where(summary => summary.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).ToList();

            Assert.True(first < second);
            Assert.Equal([keyed with { Id = first }, keyless with { Id = second }], read);
            Assert.All(read, summary => Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (summary.StampMin.Kind, summary.StampMax.Kind)));
            Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (read[0].KeyMin.Value.Kind, read[0].KeyMax.Value.Kind));
        }

        [Fact]
        public async Task RegisteringRuns_DeletesTheSummariesTheyConsume_WithTheRuns()
        {
            await PrepareAsync();
            var a1 = await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2026, 9, 1));
            var a2 = await AddPurgeSummaryAsync(TableA, ServiceA, 141, 175, Utc(2026, 9, 3));
            await AddPurgeSummaryAsync(TableB, ServiceB, 500, 900, Utc(2026, 9, 5));
            // Longer than any fixed-length text column, so it shows the column holds a gap of any length.
            var gap = "{\"source\":\"purge summary\",\"note\":\"" + new string('x', 5000) + "\"}";
            var first = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 1), KeyMax: Utc(2026, 9, 2), StampMin: Utc(2026, 10, 1), StampMax: Utc(2026, 10, 1, 1), GapDetail: gap), 1, 20261023093000, 175);
            var second = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 3), KeyMax: Utc(2026, 9, 4), StampMin: Utc(2026, 10, 1), StampMax: Utc(2026, 10, 1, 1)), 2, 20261023093000, 175);

            await State.RegisterRunsAsync([first, second], [a1, a2], Token);

            Assert.Equal([(TableB, ServiceB, 500L)], await ReadPurgeSummariesAsync());
            var runs = await TestRunsAsync();
            Assert.Equal([(1, gap), (2, null)], runs.Select(run => (run.RunNumber, run.GapDetail)));
            Assert.Equal((RunKind.Repair, RunReasons.PurgeSummary, Utc(2026, 9, 1), Utc(2026, 9, 2), Utc(2026, 10, 1), Utc(2026, 10, 1, 1), 175L), (runs[0].Kind, runs[0].Reason, runs[0].KeyMin.Value, runs[0].KeyMax.Value, runs[0].StampMin.Value, runs[0].StampMax.Value, runs[0].PositionTag));
        }

        [Fact]
        public async Task RegisteringRuns_ThatConsumeASummaryThatsGone_OrThatCantBeRegistered_ChangesNothing()
        {
            await PrepareAsync();
            var kept = await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2026, 9, 1));
            var gone = await AddPurgeSummaryAsync(TableA, ServiceA, 141, 175, Utc(2026, 9, 3));
            await State.RegisterRunsAsync([], [gone], Token);
            var repair = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 1), KeyMax: Utc(2026, 9, 2)), 1, 20261023093000, 175);

            Assert.Contains("is gone", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([repair], [kept, gone], Token))).Message);
            Assert.Equal([(TableA, ServiceA, 101L)], await ReadPurgeSummariesAsync());
            Assert.Empty(await TestRunsAsync());

            await AddExportRunAsync(TableA, 1, 2);
            Assert.Contains("only rise", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([repair], [kept], Token))).Message);
            Assert.Equal([(TableA, ServiceA, 101L)], await ReadPurgeSummariesAsync());
        }

        [Fact]
        public async Task RegisteringNoRuns_DeletesTheSummariesAlone()
        {
            await PrepareAsync();
            var dropped = await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2026, 9, 1));
            await AddPurgeSummaryAsync(TableB, ServiceB, 500, 900);

            await State.RegisterRunsAsync([], [dropped, dropped], Token);
            Assert.Equal([(TableB, ServiceB, 500L)], await ReadPurgeSummariesAsync());
            Assert.Empty(await TestRunsAsync());

            await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([], [dropped], Token));
            await State.RegisterRunsAsync([], [], Token);
            Assert.Equal([(TableB, ServiceB, 500L)], await ReadPurgeSummariesAsync());
        }

        async Task<IReadOnlyList<ExportRunRow>> TestRunsAsync() => (await State.ReadUnfinishedRunsAsync(Token)).Where(run => run.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).ToList();

        async Task<List<WriterGapRow>> TestWriterGapsAsync() => (await State.ReadWriterGapsAsync(Token)).Where(row => row.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).ToList();

        static RunRequest OpenWriterGapRepair(string tableName, DateTime stampMin, bool keyed = true) =>
            new(tableName, RunKind.Repair, RunReasons.WriterGap, KeyMin: keyed ? stampMin.AddDays(-30) : null, StampMin: stampMin, GapDetail: "{\"open\":1}");

        [Fact]
        public async Task WriterGaps_AreReadWhole_InIdOrder_AsUtc()
        {
            await PrepareAsync();
            var announced = new WriterGapRow(0, ServiceA, TableA, "ADAPTER-7", Utc(2026, 10, 23, 8, 0, 0, 123456), Utc(2026, 10, 23, 8, 20, 0, 999999));
            var never = new WriterGapRow(0, ServiceB, TableB, "", null, Utc(2026, 10, 23, 9));
            var first = await AddWriterGapAsync(announced);
            var second = await AddWriterGapAsync(never);

            var read = await TestWriterGapsAsync();

            Assert.True(first < second);
            Assert.Equal([announced with { Id = first }, never with { Id = second }], read);
            Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (read[0].AnnouncedUtc.Value.Kind, read[0].UnannouncedUtc.Kind));
        }

        [Fact]
        public async Task RegisteringRuns_DeletesTheWriterGapsTheyConsume_AndChangesTheOpenRepairsBounds_WithTheRuns()
        {
            await PrepareAsync();
            await State.RegisterRunsAsync([new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1, 8)), 1, 20261023093000, 0), new NewExportRun(OpenWriterGapRepair(TableB, Utc(2026, 10, 1, 8), keyed: false), 1, 20261023093000, 0)], Token);
            var consumed = await AddWriterGapAsync(new WriterGapRow(0, ServiceA, TableA, "ADAPTER-7", Utc(2026, 10, 1, 7), Utc(2026, 10, 1, 9)));
            var kept = await AddWriterGapAsync(new WriterGapRow(0, ServiceA, TableA, "ADAPTER-7", null, Utc(2026, 10, 1, 10)));
            var ended = new RepairBoundsChange(TableA, 1, Utc(2026, 10, 1, 6, 45), Utc(2026, 9, 1, 6, 45), Utc(2026, 10, 1, 9, 15), Utc(2026, 10, 1, 9, 15, 0, 1), "{\"ended\":1}");
            var lowered = new RepairBoundsChange(TableB, 1, Utc(2026, 10, 1, 7), null, null, null, "{\"lowered\":1}");
            var purge = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 1), KeyMax: Utc(2026, 9, 2)), 2, 20261023093000, 175);

            await State.RegisterRunsAsync([purge], new RunConsumption([], [consumed, consumed], [ended, lowered]), Token);

            Assert.Equal([kept], (await TestWriterGapsAsync()).Select(row => row.Id));
            var runs = await TestRunsAsync();
            Assert.Equal([(TableA, 1), (TableA, 2), (TableB, 1)], runs.Select(run => (run.TableName, run.RunNumber)));
            Assert.Equal((ended.StampMin, ended.KeyMin, ended.StampMax, ended.KeyMax, ended.GapDetail), (runs[0].StampMin.Value, runs[0].KeyMin, runs[0].StampMax, runs[0].KeyMax, runs[0].GapDetail));
            Assert.Equal((lowered.StampMin, (DateTime?)null, (DateTime?)null, (DateTime?)null, lowered.GapDetail), (runs[2].StampMin.Value, runs[2].KeyMin, runs[2].StampMax, runs[2].KeyMax, runs[2].GapDetail));
            Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (runs[0].StampMax.Value.Kind, runs[0].KeyMax.Value.Kind));
            Assert.Equal((RunState.Registered, 0L), (runs[0].State, runs[0].PositionTag));
        }

        [Fact]
        public async Task NewBounds_ForARunThatIsntAnOpenWriterGapRepair_OrThatWouldRaiseItsStart_ChangeNothing()
        {
            await PrepareAsync();
            var start = Utc(2026, 10, 1, 8);
            var keys = start.AddDays(-30);
            await State.RegisterRunsAsync(
            [
                new NewExportRun(OpenWriterGapRepair(TableA, start), 1, 20261023093000, 0),
                // Tagged 0 and open-ended like a writer gap's: only its reason tells it apart.
                new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: keys, StampMin: start), 2, 20261023093000, 0),
                new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.WriterGap, KeyMin: keys, KeyMax: start.AddHours(2), StampMin: start, StampMax: start.AddHours(2), GapDetail: "{}"), 3, 20261023093000, 0),
                new NewExportRun(OpenWriterGapRepair(TableB, start, keyed: false), 1, 20261023093000, 0),
                new NewExportRun(OpenWriterGapRepair(TableB, start), 2, 20261023093000, 0),
            ], Token);
            // TableB's run 2 has started reading, under the tag its first read fixed.
            await State.ApplyEffectsAsync(new CycleEffects([], [], [new RunEffect(TableB, 2, RunState.Running, null, 1, null, 0, 99, null)]), Token);
            var kept = await AddWriterGapAsync(new WriterGapRow(0, ServiceA, TableA, "ADAPTER-7", start, start.AddHours(1)));
            var end = start.AddHours(1);
            RepairBoundsChange Change(string table, int run, DateTime stampMin, DateTime? keyMin) => new(table, run, stampMin, keyMin, end, keyMin == null ? null : end, "{\"ended\":1}");
            var fresh = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: start, KeyMax: start), 4, 20261023093000, 175);
            var before = await TestRunsAsync();

            foreach (var refused in new[]
            {
                Change(TableA, 2, start, keys),
                Change(TableA, 3, start, keys),
                Change(TableA, 1, start.AddTicks(10), keys),
                Change(TableA, 1, start, keys.AddTicks(10)),
                Change(TableA, 1, start, null),
                Change(TableB, 1, start, keys),
                Change(TableB, 2, start, keys),
                Change(TableA, 9, start, keys),
            })
            {
                Assert.Contains("can't take new bounds", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [kept], [refused]), Token))).Message);
            }
            Assert.Contains("is gone", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [kept, kept + 1000], []), Token))).Message);
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [kept], [Change(TableA, 1, start, keys), Change(TableA, 1, start, keys)]), Token));
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [kept], [new RepairBoundsChange(TableA, 1, start, keys, start.AddTicks(-10), start, "{}")]), Token));
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [kept], [new RepairBoundsChange(TableA, 1, start, keys, end, keys.AddTicks(-10), "{}")]), Token));
            Assert.Equal([kept], (await TestWriterGapsAsync()).Select(row => row.Id));
            Assert.Equal(before, await TestRunsAsync());

            // The start and keys as they are, and an end: taken.
            await State.RegisterRunsAsync([fresh], new RunConsumption([], [kept], [Change(TableA, 1, start, keys)]), Token);
            Assert.Empty(await TestWriterGapsAsync());
            var taken = (await TestRunsAsync()).Single(run => run.TableName == TableA && run.RunNumber == 1);
            Assert.Equal((end, end), (taken.StampMax.Value, taken.KeyMax.Value));
        }

        [Fact]
        public async Task RegisteringRuns_LowersTheSkippedKeysItNames_NeverRaisingOne_WithTheDeletes()
        {
            await PrepareAsync();
            await SetPublishedTableAsync(TableA, null);
            await SetPublishedTableAsync(TableB, Utc(2026, 9, 5));
            var first = await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2026, 9, 3));
            var second = await AddPurgeSummaryAsync(TableB, ServiceB, 500, 900, Utc(2026, 9, 7));

            // A table without its published-table row: refused whole, the summary kept. One twice: refused before anything
            // is written.
            Assert.Contains("has no row in gcap.PublishedTable", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([], new RunConsumption([first], [], [], [new TableEffect(TableA, Utc(2026, 9, 3)), new TableEffect("ContractTestNoRow", Utc(2026, 9, 1))]), Token))).Message);
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([], new RunConsumption([first], [], [], [new TableEffect(TableA, Utc(2026, 9, 3)), new TableEffect(TableA, Utc(2026, 9, 4))]), Token));
            Assert.Equal(((DateTime?)null, 2), (await ReadSkippedKeyMinAsync(TableA), (await ReadPurgeSummariesAsync()).Count));

            await State.RegisterRunsAsync([], new RunConsumption([first, second], [], [], [new TableEffect(TableA, Utc(2026, 9, 3, 0, 0, 0, 7)), new TableEffect(TableB, Utc(2026, 9, 7))]), Token);
            Assert.Empty(await ReadPurgeSummariesAsync());
            Assert.Equal(((DateTime?)Utc(2026, 9, 3, 0, 0, 0, 7), (DateTime?)Utc(2026, 9, 5)), (await ReadSkippedKeyMinAsync(TableA), await ReadSkippedKeyMinAsync(TableB)));

            // Keys alone are a registration too.
            await State.RegisterRunsAsync([], new RunConsumption([], [], [], [new TableEffect(TableB, Utc(2026, 9, 4))]), Token);
            Assert.Equal(Utc(2026, 9, 4), await ReadSkippedKeyMinAsync(TableB));
        }

        const string TableC = "ContractTest4";
        const string TableD = "ContractTest5";

        static NewExportRun Export(string tableName, int runNumber, DateTime nextPeriodStart, string reason = RunReasons.FirstStart, DateTime? cutoffFrom = null) =>
            new(new RunRequest(tableName, RunKind.Export, reason, CutoffFrom: cutoffFrom, NextPeriodStart: nextPeriodStart), runNumber, 20261023093000, 175);

        [Fact]
        public async Task RegisteringRuns_SwitchesTheTablesItNames_ASwitchedOffTablesRunsAbandoned_WithTheRuns()
        {
            await PrepareAsync();
            var changed = Utc(2026, 10, 1);
            // Switched off: TableA, its export and its open writer-gap repair abandoned, its done run left, and the key they
            // hadn't read below the one kept; TableC, its run's key above the one kept; TableD, with no run and no key to
            // fold. TableB switched back on, with its run.
            await SetPublishedTableAsync(TableA, Utc(2026, 9, 20), enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableB, Utc(2026, 9, 5), enabled: false, enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableC, Utc(2026, 8, 1), enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableD, Utc(2026, 7, 1), enabledChangedUtc: changed);
            await State.RegisterRunsAsync([Export(TableA, 1, Utc(2026, 9, 1)), new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1, 8)), 2, 20261023093000, 0), Export(TableC, 1, Utc(2026, 9, 1))], Token);
            await AddExportRunAsync(TableA, 3, 2);
            var switchedOn = Export(TableB, 1, Utc(2026, 9, 1), RunReasons.SwitchedOn, Utc(2026, 9, 5));
            var off = new[] { new TableSwitchOff(TableA, [1, 2, 2], Utc(2026, 8, 31)), new TableSwitchOff(TableC, [1], Utc(2026, 9, 1)), new TableSwitchOff(TableD, [], null) };

            await State.RegisterRunsAsync([switchedOn], new RunConsumption([], [], [], [], off, [new TableSwitchOn(TableB, Utc(2026, 9, 5))]), Token);

            Assert.Equal([(TableB, 1, RunReasons.SwitchedOn, (DateTime?)Utc(2026, 9, 5))], (await TestRunsAsync()).Select(run => (run.TableName, run.RunNumber, run.Reason, run.CutoffFrom)));
            Assert.Equal(((short)3, (short)3, (short)2, (short)3), (await ReadExportRunStateAsync(TableA, 1), await ReadExportRunStateAsync(TableA, 2), await ReadExportRunStateAsync(TableA, 3), await ReadExportRunStateAsync(TableC, 1)));
            Assert.All(new[] { await ReadExportRunCompletedUtcAsync(TableA, 1), await ReadExportRunCompletedUtcAsync(TableA, 2) }, completed => Assert.True(completed > changed));
            var rows = await TestPublishedTablesAsync();
            Assert.Equal(
                [(TableA, false, (DateTime?)Utc(2026, 8, 31)), (TableB, true, null), (TableC, false, Utc(2026, 8, 1)), (TableD, false, Utc(2026, 7, 1))],
                rows.Select(row => (row.TableName, row.Enabled, row.SkippedKeyMin)));
            Assert.All(rows, row => Assert.True(row.EnabledChangedUtc > changed));

            // A switch alone is a registration.
            await State.RegisterRunsAsync([], new RunConsumption([], [], [], [], [], [new TableSwitchOn(TableD, Utc(2026, 7, 1))]), Token);
            Assert.Equal((TableD, true, (DateTime?)null), (await TestPublishedTablesAsync()).Select(row => (row.TableName, row.Enabled, row.SkippedKeyMin)).Last());
        }

        [Fact]
        public async Task ASwitch_OfARowOrRunsThatArentAsRead_ChangesNothing()
        {
            await PrepareAsync();
            await SetPublishedTableAsync(TableA, null);
            await SetPublishedTableAsync(TableB, Utc(2026, 9, 5), enabled: false);
            await State.RegisterRunsAsync([Export(TableA, 1, Utc(2026, 9, 1)), new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1, 8)), 2, 20261023093000, 0)], Token);
            await AddExportRunAsync(TableA, 3, 2);
            var fresh = Export(TableB, 1, Utc(2026, 9, 1), RunReasons.SwitchedOn, Utc(2026, 9, 5));
            var runs = await TestRunsAsync();
            var rows = await TestPublishedTablesAsync();

            foreach (var (inserted, off, on, refusal) in new (NewExportRun[], TableSwitchOff, TableSwitchOn, string)[]
            {
                // A run that's done, one that's gone, and an unfinished one the switch doesn't name.
                ([fresh], new TableSwitchOff(TableA, [1, 2, 3], null), null, "isn't unfinished any more"),
                ([fresh], new TableSwitchOff(TableA, [1, 2, 9], null), null, "isn't unfinished any more"),
                ([fresh], new TableSwitchOff(TableA, [1], null), null, "doesn't abandon"),
                // Switched off already; no row.
                ([], new TableSwitchOff(TableB, [], null), null, "switches it off"),
                ([], new TableSwitchOff("ContractTestNoRow", [], null), null, "switches it off"),
                // Switched on already; a key other than the one read, or none; no row.
                ([fresh], null, new TableSwitchOn(TableA, null), "switches it on"),
                ([fresh], null, new TableSwitchOn(TableB, Utc(2026, 9, 6)), "switches it on"),
                ([fresh], null, new TableSwitchOn(TableB, null), "switches it on"),
                ([fresh], null, new TableSwitchOn("ContractTestNoRow", null), "switches it on"),
            })
            {
                var consumption = new RunConsumption([], [], [], [], off == null ? [] : [off], on == null ? [] : [on]);
                Assert.Contains(refusal, (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync(inserted, consumption, Token))).Message);
            }
            // A run of a table it switches off; a table switched twice; one switched on whose key it lowers: refused before
            // anything is written.
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([fresh], new RunConsumption([], [], [], [], [new TableSwitchOff(TableB, [], null)], []), Token));
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([], new RunConsumption([], [], [], [], [new TableSwitchOff(TableA, [1, 2], null)], [new TableSwitchOn(TableA, null)]), Token));
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([], new RunConsumption([], [], [], [new TableEffect(TableB, Utc(2026, 9, 1))], [], [new TableSwitchOn(TableB, Utc(2026, 9, 5))]), Token));

            Assert.Equal(runs, await TestRunsAsync());
            Assert.Equal(rows, await TestPublishedTablesAsync());
            Assert.Equal((short)2, await ReadExportRunStateAsync(TableA, 3));
        }

        [Fact]
        public async Task AGenerationsStart_SwitchesEachRowAsItsRecordSets_ClearingASwitchedOnTablesKey()
        {
            await PrepareAsync();
            var changed = Utc(2026, 10, 1);
            // TableA switched off, its key kept; TableB switched back on, its key cleared; TableC kept on, its key cleared
            // too; TableD kept off, its key kept. Only a switch changes a row's time, and a table with no row gets none.
            await SetPublishedTableAsync(TableA, Utc(2026, 9, 20), enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableB, Utc(2026, 9, 5), enabled: false, enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableC, Utc(2026, 8, 1), enabledChangedUtc: changed);
            await SetPublishedTableAsync(TableD, Utc(2026, 7, 1), enabled: false, enabledChangedUtc: changed);
            await State.RecordPendingGenerationAsync(20261023100000, "0a1b2c3d4e5f", "reset", Token);
            var switches = new Dictionary<string, bool>(StringComparer.Ordinal) { [TableA] = false, [TableB] = true, [TableC] = true, [TableD] = false, ["ContractTestNoRow"] = true };

            await State.CompleteGenerationStartAsync(new GenerationStartRecord(20261023100000, Guid.NewGuid(), "demo_fleet", null, 41, [], [], switches), Token);

            Assert.Null((await State.ReadInstanceAsync(Token)).PendingGeneration);
            var rows = await TestPublishedTablesAsync();
            Assert.Equal(
                [(TableA, false, (DateTime?)Utc(2026, 9, 20)), (TableB, true, null), (TableC, true, null), (TableD, false, Utc(2026, 7, 1))],
                rows.Select(row => (row.TableName, row.Enabled, row.SkippedKeyMin)));
            Assert.All(rows.Take(2), row => Assert.True(row.EnabledChangedUtc > changed));
            Assert.Equal([changed, changed], rows.Skip(2).Select(row => row.EnabledChangedUtc));
        }

        [Fact]
        public async Task AGenerationsStart_LowersTheSkippedKeysItsRecordNames_AfterItsSwitches_NeverRaisingOne_AllOrNothing()
        {
            await PrepareAsync();
            // TableA switched off by the start, its key above the one the record names: lowered. TableB kept off, its
            // key below: kept.
            await SetPublishedTableAsync(TableA, Utc(2026, 9, 20));
            await SetPublishedTableAsync(TableB, Utc(2026, 8, 1), enabled: false);
            await AddExportRunAsync(TableA, 1, 0);
            var switches = new Dictionary<string, bool>(StringComparer.Ordinal) { [TableA] = false, [TableB] = false };
            var start = new GenerationStartRecord(20261023100000, Guid.NewGuid(), "demo_fleet", null, 41, [], [], switches)
            {
                SkippedKeys = [new TableEffect(TableA, Utc(2026, 9, 1, 0, 0, 0, 7)), new TableEffect(TableB, Utc(2026, 9, 1))],
            };
            await State.RecordPendingGenerationAsync(20261023100000, "0a1b2c3d4e5f", "confirmed", Token);
            var before = await TestPublishedTablesAsync();

            // For another generation than the pending one, or naming a table without its row: nothing is written.
            await Assert.ThrowsAsync<InvalidOperationException>(() => State.CompleteGenerationStartAsync(start with { Generation = 20261023090000 }, Token));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => State.CompleteGenerationStartAsync(start with { SkippedKeys = [.. start.SkippedKeys, new TableEffect("ContractTestNoRow", Utc(2026, 9, 1))] }, Token));
            Assert.Contains("has no row in gcap.PublishedTable", refused.Message);
            Assert.Equal(20261023100000, (await State.ReadInstanceAsync(Token)).PendingGeneration);
            Assert.Equal(0, await ReadExportRunStateAsync(TableA, 1));
            Assert.Equal(before, await TestPublishedTablesAsync());

            await State.CompleteGenerationStartAsync(start, Token);

            Assert.Null((await State.ReadInstanceAsync(Token)).PendingGeneration);
            Assert.Equal(3, await ReadExportRunStateAsync(TableA, 1));
            Assert.Equal(
                [(TableA, false, (DateTime?)Utc(2026, 9, 1, 0, 0, 0, 7)), (TableB, false, (DateTime?)Utc(2026, 8, 1))],
                (await TestPublishedTablesAsync()).Select(row => (row.TableName, row.Enabled, row.SkippedKeyMin)));
        }

        [Fact]
        public async Task RegisteringRuns_AbandonsTheRunsTheyReplace_WithTheirInsert_AndOneNoLongerUnfinishedRefusesItAll()
        {
            await PrepareAsync();
            var before = Utc(2026, 10, 1);
            // TableA's export and open writer-gap repair, and its run 3, done; TableB's snapshot.
            await State.RegisterRunsAsync([Export(TableA, 1, Utc(2026, 9, 1)), new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1, 8)), 2, 20261023093000, 0), IntervalSnapshot(TableB, 1)], Token);
            await AddExportRunAsync(TableA, 3, 2);
            var runs = await TestRunsAsync();

            // A run that's done, and one that's gone: nothing inserted or abandoned.
            foreach (var number in new[] { 3, 9 })
            {
                var consumption = RunConsumption.None with { Replaced = [new RunKey(TableA, 1), new RunKey(TableA, number)] };
                Assert.Contains("isn't unfinished any more", (await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([Export(TableA, 4, Utc(2026, 9, 1))], consumption, Token))).Message);
            }
            // A run replaced twice, or one of a table switched off: refused before anything is written.
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([Export(TableA, 4, Utc(2026, 9, 1))], RunConsumption.None with { Replaced = [new RunKey(TableA, 1), new RunKey(TableA, 1)] }, Token));
            await Assert.ThrowsAsync<ArgumentException>(() => State.RegisterRunsAsync([], new RunConsumption([], [], [], [], [new TableSwitchOff(TableB, [1], null)], []) with { Replaced = [new RunKey(TableB, 1)] }, Token));
            Assert.Equal(runs, await TestRunsAsync());

            // Each run replaced is abandoned in its replacements' insert, at the database's time.
            await State.RegisterRunsAsync(
                [Export(TableA, 4, Utc(2026, 9, 1)), new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1, 8)), 5, 20261023093000, 0), IntervalSnapshot(TableB, 2)],
                RunConsumption.None with { Replaced = [new RunKey(TableA, 1), new RunKey(TableA, 2), new RunKey(TableB, 1)] },
                Token);

            Assert.Equal([(TableA, 4), (TableA, 5), (TableB, 2)], (await TestRunsAsync()).Select(run => (run.TableName, run.RunNumber)));
            Assert.Equal(((short)3, (short)3, (short)2, (short)3), (await ReadExportRunStateAsync(TableA, 1), await ReadExportRunStateAsync(TableA, 2), await ReadExportRunStateAsync(TableA, 3), await ReadExportRunStateAsync(TableB, 1)));
            Assert.All(new[] { await ReadExportRunCompletedUtcAsync(TableA, 1), await ReadExportRunCompletedUtcAsync(TableA, 2), await ReadExportRunCompletedUtcAsync(TableB, 1) }, completed => Assert.True(completed > before));

            // A replacement alone is a registration too.
            await State.RegisterRunsAsync([], RunConsumption.None with { Replaced = [new RunKey(TableA, 4)] }, Token);
            Assert.Equal([(TableA, 5), (TableB, 2)], (await TestRunsAsync()).Select(run => (run.TableName, run.RunNumber)));
        }

        [Fact]
        public async Task AReexportRequest_IsRecordedWithItsRuns_OnlyOnce_AndAGenerationsStartKeepsIt()
        {
            await PrepareAsync();
            var export = new NewExportRun(new RunRequest(TableA, RunKind.Export, RunReasons.Reexport, "r-7", NextPeriodStart: Utc(2026, 9, 1)), 1, 20261023093000, 175);
            var snapshot = new NewExportRun(new RunRequest(TableB, RunKind.Snapshot, RunReasons.Reexport, "r-7"), 1, 20261023093000, 1);

            await State.RegisterRunsAsync([export, snapshot], RunConsumption.None with { ReexportRequestId = "r-7" }, Token);

            Assert.Equal([(TableA, "r-7"), (TableB, "r-7")], (await TestRunsAsync()).Select(run => (run.TableName, run.RequestId)));
            Assert.Equal("r-7", (await State.ReadInstanceAsync(Token)).LastReexportRequestId);

            // The same id again registers nothing.
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => State.RegisterRunsAsync([export with { RunNumber = 2 }], RunConsumption.None with { ReexportRequestId = "r-7" }, Token));
            Assert.Equal("Re-export request 'r-7' is registered already, so nothing is registered again.", refusal.Message);
            Assert.Equal([(TableA, 1), (TableB, 1)], (await TestRunsAsync()).Select(run => (run.TableName, run.RunNumber)));

            // An id alone is a registration too, and a generation's start keeps the last.
            await State.RegisterRunsAsync([], RunConsumption.None with { ReexportRequestId = "r-8" }, Token);
            Assert.Equal("r-8", (await State.ReadInstanceAsync(Token)).LastReexportRequestId);
            await State.RecordPendingGenerationAsync(20261023100000, "0a1b2c3d4e5f", "reset", Token);
            await State.CompleteGenerationStartAsync(new GenerationStartRecord(20261023100000, Guid.NewGuid(), "demo_fleet", null, 41, [], []), Token);
            Assert.Equal("r-8", (await State.ReadInstanceAsync(Token)).LastReexportRequestId);
        }

        [Fact]
        public async Task WriterGapRepairs_AreTheGenerationsOwn_WhateverTheirState()
        {
            await PrepareAsync();
            await State.RegisterRunsAsync(
            [
                new NewExportRun(OpenWriterGapRepair(TableB, Utc(2026, 10, 1)), 1, 20261023093000, 0),
                new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 1)), 1, 20261023093000, 0),
                new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: Utc(2026, 9, 1), KeyMax: Utc(2026, 9, 2)), 2, 20261023093000, 175),
                new NewExportRun(OpenWriterGapRepair(TableA, Utc(2026, 10, 2)), 3, 20261024000000, 0),
            ], Token);
            await State.ApplyEffectsAsync(new CycleEffects([], [], [new RunEffect(TableB, 1, RunState.Done, null, 2, null, 10, 99, null)]), Token);

            var read = (await State.ReadWriterGapRepairsAsync(20261023093000, Token)).Where(run => run.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).ToList();

            Assert.Equal([(TableA, 1, RunState.Registered), (TableB, 1, RunState.Done)], read.Select(run => (run.TableName, run.RunNumber, run.State)));
            Assert.Equal(("{\"open\":1}", Utc(2026, 10, 1), Utc(2026, 10, 1).AddDays(-30)), (read[0].GapDetail, read[0].StampMin.Value, read[0].KeyMin.Value));
            Assert.Equal([3], (await State.ReadWriterGapRepairsAsync(20261024000000, Token)).Where(run => run.TableName.StartsWith("ContractTest", StringComparison.Ordinal)).Select(run => run.RunNumber));
        }

        [Fact]
        public async Task ClearFingerprint_IsRecordedAsGiven()
        {
            await PrepareAsync();
            await State.RecordClearFingerprintAsync(Utc(2026, 1, 5, 10, 30, 0, 123456), Token);
            Assert.Equal(Utc(2026, 1, 5, 10, 30, 0, 123456), (await State.ReadInstanceAsync(Token)).ClearFingerprintUtc);
            Assert.Equal(DateTimeKind.Utc, (await State.ReadInstanceAsync(Token)).ClearFingerprintUtc.Value.Kind);
            await State.RecordClearFingerprintAsync(null, Token);
            Assert.Null((await State.ReadInstanceAsync(Token)).ClearFingerprintUtc);
        }

        [Fact]
        public async Task WriterStatuses_ReadAsTheAdapterWroteThem()
        {
            await PrepareAsync();
            var running = new WriterStatusRow("ContractTestProcessor2", "ADAPTER-A", true, Utc(2026, 10, 22, 9, 0, 0, 1), Utc(2026, 10, 22, 9, 1, 0), null, Utc(2026, 10, 22, 9, 0, 0));
            var stopped = new WriterStatusRow("ContractTestProcessor2", "ADAPTER-B", false, null, Utc(2026, 10, 22, 8, 0, 0), Utc(2026, 10, 22, 8, 30, 0), Utc(2026, 10, 22, 7, 0, 0));
            await AddWriterStatusAsync(running);
            await AddWriterStatusAsync(stopped);

            var read = (await State.ReadWriterStatusesAsync(Token)).Where(row => row.ServiceId == "ContractTestProcessor2").OrderBy(row => row.MachineName, StringComparer.Ordinal).ToList();
            Assert.Equal([running, stopped], read);
        }

        [Fact]
        public async Task RemovingAWriterStatus_DeletesItOnlyWhileItsHeartbeatIsTheOneRead_WithTheRegistration()
        {
            await PrepareAsync();
            var silent = new WriterStatusRow("ContractTestProcessor2", "ADAPTER-A", true, Utc(2026, 10, 1), Utc(2026, 10, 2, 9, 0, 0, 7), null, Utc(2026, 10, 1));
            var moved = new WriterStatusRow("ContractTestProcessor2", "ADAPTER-B", true, Utc(2026, 10, 1), Utc(2026, 10, 22, 9, 0, 0, 1), null, Utc(2026, 10, 1));
            await AddWriterStatusAsync(silent);
            await AddWriterStatusAsync(moved);

            // ADAPTER-B's heartbeat moved since it was read: it stays, and no error.
            await State.RegisterRunsAsync([], RunConsumption.None with { RemovedStatuses = [new WriterStatusKey(silent.ServiceId, silent.MachineName, silent.HeartbeatUtc), new WriterStatusKey(moved.ServiceId, moved.MachineName, Utc(2026, 10, 2))] }, Token);

            Assert.Equal([moved], (await State.ReadWriterStatusesAsync(Token)).Where(row => row.ServiceId == "ContractTestProcessor2").ToList());
        }

        [Fact]
        public async Task Manifest_PagesAStreamsEntriesInIdOrder_AboveAnId()
        {
            await PrepareAsync();
            var locator = new byte[] { 1, 2, 3, 4, 5 };
            var a = new List<long>();
            var b = new List<long>();
            for (var index = 0; index < 5; index++)
            {
                a.Add(await AddManifestEntryAsync(Entry(TableA, ServiceA, 100 + index, locator, GcapLocatorKind.MergedWindows)));
                if (index % 2 == 0)
                {
                    b.Add(await AddManifestEntryAsync(Entry(TableB, ServiceB)));
                }
            }

            var first = await Manifest.ReadPageAsync(TableA, ServiceA, 0, 3, Token);
            Assert.Equal(a.Take(3), first.Select(entry => entry.Id));
            var rest = await Manifest.ReadPageAsync(TableA, ServiceA, first[^1].Id, 10, Token);
            Assert.Equal(a.Skip(3), rest.Select(entry => entry.Id));
            Assert.Equal(b, (await Manifest.ReadPageAsync(TableB, ServiceB, 0, 10, Token)).Select(entry => entry.Id));
            Assert.Empty(await Manifest.ReadPageAsync(TableA, ServiceA, a[^1], 10, Token));

            var entry = first[1];
            var expected = Entry(TableA, ServiceA, 101, locator, GcapLocatorKind.MergedWindows) with { Id = a[1], RecordCreationTimeUtc = entry.RecordCreationTimeUtc };
            Assert.Equal(expected with { Locator = null }, entry with { Locator = null });
            Assert.Equal(locator, entry.Locator);
            Assert.Equal(DateTimeKind.Utc, entry.StampMin.Kind);
            Assert.Equal(entry with { Locator = null }, (await Manifest.ReadEntryAsync(a[1], Token)) with { Locator = null });
            Assert.Null(await Manifest.ReadEntryAsync(a.Concat(b).Max() + 1000, Token));

            Assert.Equal(a[^1], await Manifest.ReadHighestIdAsync(TableA, ServiceA, Token));
            Assert.Equal(b[^1], await Manifest.ReadHighestIdAsync(TableB, ServiceB, Token));
            Assert.Null(await Manifest.ReadHighestIdAsync("ContractTest4", "ContractTestProcessor4", Token));
            Assert.Equal(a.Concat(b).Max(), await Manifest.ReadIssuedIdentityAsync(Token));
        }

        [Fact]
        public async Task Manifest_PurgeDeletesOneStreamsEntriesAtOrBelowAnId_InChunks()
        {
            await PrepareAsync();
            var a = new List<long>();
            for (var index = 0; index < 5; index++)
            {
                a.Add(await AddManifestEntryAsync(Entry(TableA, ServiceA)));
            }
            var b = await AddManifestEntryAsync(Entry(TableB, ServiceB));

            Assert.Equal(2, await Manifest.PurgeConsumedAsync(TableA, ServiceA, a[3], 2, Token));
            Assert.Equal(2, await Manifest.PurgeConsumedAsync(TableA, ServiceA, a[3], 2, Token));
            Assert.Equal(0, await Manifest.PurgeConsumedAsync(TableA, ServiceA, a[3], 2, Token));
            Assert.Equal([a[4]], (await Manifest.ReadPageAsync(TableA, ServiceA, 0, 10, Token)).Select(entry => entry.Id));
            Assert.Equal([b], (await Manifest.ReadPageAsync(TableB, ServiceB, 0, 10, Token)).Select(entry => entry.Id));
        }
    }

    /// <summary>
    /// The contract on the tests' in-memory state.
    /// </summary>
    public sealed class InMemoryPublisherStateContractTests : PublisherStateContractTests
    {
        readonly InMemoryPublisherState state = new();

        protected override IPublisherStateStore State => state;

        protected override IManifestStore Manifest => state;

        protected override Task PrepareAsync() => Task.CompletedTask;

        protected override Task<long> AddManifestEntryAsync(ManifestEntry entry)
        {
            return Task.FromResult(state.AddManifestEntry(entry with { RecordCreationTimeUtc = DateTime.SpecifyKind(new DateTime(2026, 10, 22, 9, 15, 5), DateTimeKind.Utc) }));
        }

        protected override Task AddExportRunAsync(string tableName, int runNumber, short runState)
        {
            state.AddExportRun(tableName, runNumber, runState);
            return Task.CompletedTask;
        }

        protected override Task<short> ReadExportRunStateAsync(string tableName, int runNumber)
        {
            return Task.FromResult((short)state.ExportRuns.Single(run => run.TableName == tableName && run.RunNumber == runNumber).State);
        }

        protected override Task SetPublishedTableAsync(string tableName, DateTime? skippedKeyMin, bool enabled = true, DateTime? enabledChangedUtc = null)
        {
            state.SetPublishedTable(tableName, enabled, skippedKeyMin, enabledChangedUtc: enabledChangedUtc);
            return Task.CompletedTask;
        }

        protected override Task<DateTime?> ReadSkippedKeyMinAsync(string tableName) => Task.FromResult(state.PublishedTable(tableName).SkippedKeyMin);

        protected override Task AddWriterStatusAsync(WriterStatusRow row)
        {
            state.AddWriterStatus(row);
            return Task.CompletedTask;
        }

        protected override Task SetResetPendingAsync(bool resetPending)
        {
            state.Instance = state.Instance with { ResetPending = resetPending };
            return Task.CompletedTask;
        }

        protected override Task<DateTime?> ReadExportRunCompletedUtcAsync(string tableName, int runNumber)
        {
            return Task.FromResult(state.ExportRuns.Single(run => run.TableName == tableName && run.RunNumber == runNumber).CompletedUtc);
        }

        protected override Task<long> AddPurgeSummaryAsync(PurgeSummaryRow summary) => Task.FromResult(state.AddPurgeSummary(summary));

        protected override Task<long> AddWriterGapAsync(WriterGapRow row) => Task.FromResult(state.AddWriterGap(row));

        protected override Task<IReadOnlyList<(string Table, string Service, long FirstId)>> ReadPurgeSummariesAsync()
        {
            return Task.FromResult<IReadOnlyList<(string Table, string Service, long FirstId)>>(state.PurgeSummaries
                .Where(summary => summary.Table.StartsWith("ContractTest", StringComparison.Ordinal))
                .OrderBy(summary => summary.FirstId)
                .Select(summary => (summary.Table, summary.Service, summary.FirstId))
                .ToList());
        }

        [Fact]
        public async Task Faults_BeforeACallChangeNothing_AndAfterOneLoseOnlyTheResponse()
        {
            await state.EnsureStreamProgressAsync([StreamA], Token);
            state.Before = name => throw new InvalidOperationException($"before {name}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, new ManifestFingerprint(7, Utc(2026, 1, 1), Utc(2026, 1, 1), 1))], []), Token));
            state.Before = null;
            Assert.Equal(0, state.Progress[(TableA, ServiceA)]);

            state.After = name => throw new TimeoutException($"after {name}");
            await Assert.ThrowsAsync<TimeoutException>(() => state.ApplyEffectsAsync(new CycleEffects([new StreamEffect(TableA, ServiceA, new ManifestFingerprint(7, Utc(2026, 1, 1), Utc(2026, 1, 1), 1))], []), Token));
            state.After = null;
            Assert.Equal(7, state.Progress[(TableA, ServiceA)]);
            Assert.Equal([nameof(state.EnsureStreamProgressAsync), nameof(state.ApplyEffectsAsync), nameof(state.ApplyEffectsAsync)], state.Calls);
        }
    }
}
