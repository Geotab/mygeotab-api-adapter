using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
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
    /// Exports and snapshots published over a world in memory: snapshots before exports, each export's periods in turn
    /// with the others', every row once at its run's tag, each run's events once and the marker's run tags; the budget
    /// spreading a run over cycles, which resumes where it stopped, across a restart too, and a cycle's runs taking only
    /// what it held as they started, though it refills while they read, for about a cadence at most; the window holding
    /// exports only, and its end mid-period stopping the export where it is; the caps stopping the runs between pages; a
    /// table's snapshots in run-number order; a writer gap's repair, which waits while its gap is open and then for a later
    /// batch of its stream, whose id it keeps as its tag; a switched-off table's run, abandoned at the start, and another
    /// generation's, which the cycle refuses; and a crash after any write of each of a run's cycles, finished by a fresh
    /// publisher.
    /// </summary>
    public sealed class PublishRunsTests : IDisposable
    {
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];
        static readonly string[] RunTables = ["StatusData2", "DiagnosticIds2"];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-runs-tests", Guid.NewGuid().ToString("N"));

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        // A world whose first cycle started the generation and consumed LogRecords2's empty batch; StatusData2's stays,
        // unread, its table switched on but its stream not built, so each streamed table's tag is its batch's id. Then
        // rows: LogRecords2's before the first boundary, in two periods and in the last, StatusData2's in three, and
        // DiagnosticIds2's.
        async Task<(PublishWorld World, MarkerRead Marker, long LogRecordsBatch, long StatusDataBatch)> StartedAsync()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.PartitionBoundaries["LogRecords2"] = Boundaries;
            world.Source.PartitionBoundaries["StatusData2"] = Boundaries;
            var logRecordsBatch = world.AddEmptyBatch("LogRecords2");
            var statusDataBatch = world.AddEmptyBatch("StatusData2");
            var first = world.Start(runTables: ["StatusData2"]);
            Assert.Equal(CycleOutcome.Published, await first.Cycle.RunAsync(Token));
            // DiagnosticIds2 is on as the later starts set it, as if its snapshot were taken, so none switches it on and
            // registers one: the tests register their own runs.
            world.State.SetPublishedTable("DiagnosticIds2", true);
            foreach (var (id, key) in new[] { (1L, Utc(2024, 12, 15, 10)), (2L, Utc(2025, 1, 5)), (3L, Utc(2025, 1, 6)), (4L, Utc(2025, 2, 10)), (5L, Utc(2025, 3, 20)) })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, PublishWorld.Stamp));
            }
            foreach (var (id, key) in new[] { (11L, Utc(2025, 1, 7)), (12L, Utc(2025, 2, 11)), (13L, Utc(2025, 3, 21)) })
            {
                world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = id, ["GeotabId"] = $"s{id}", ["Data"] = 1.5, ["DateTime"] = key, ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            }
            foreach (var id in new[] { 21L, 22L })
            {
                world.AddRow("DiagnosticIds2", new Dictionary<string, object> { ["id"] = id, ["GeotabGUIDString"] = $"g{id}", ["GeotabId"] = $"d{id}", ["HasShimId"] = false, ["RecordLastChangedUtc"] = PublishWorld.Stamp });
            }
            return (world, await first.Markers.ReadAsync(Token), logRecordsBatch, statusDataBatch);
        }

        static async Task<RegisteredRuns> RegisterAsync(PublishWorld world, MarkerRead marker, params RunRequest[] requests)
        {
            var markers = new MarkerStore(world.Destination, PublishWorld.Identity.PublisherVersion, world.Clock);
            return await new RunRegistrar(world.State, world.State, markers, NoCycleFaults.Instance).RegisterAsync(marker, requests, Token);
        }

        static RunRequest Export(string table, DateTime nextPeriodStart) => new(table, RunKind.Export, RunReasons.FirstStart, NextPeriodStart: nextPeriodStart);

        static RunRequest Snapshot(string table, string reason = RunReasons.FirstStart) => new(table, RunKind.Snapshot, reason);

        // Cycles until one finds nothing to do; returns those that did something.
        static async Task<int> RunUntilIdleAsync(Publisher publisher, Action betweenCycles = null)
        {
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 20, "The publisher kept finding work.");
                betweenCycles?.Invoke();
            }
            return cycles;
        }

        static IEnumerable<(long Id, long Position)> Rows(long tag, params long[] ids) => ids.Select(id => (id, tag));

        // A run file's name: an export chunk's period date and number, or a snapshot's part.
        static string Chunk(string filePath)
        {
            var parts = Path.GetFileNameWithoutExtension(filePath).Split('_');
            return parts[3] == "snapshot"
                ? $"part {int.Parse(parts[5], System.Globalization.CultureInfo.InvariantCulture)}"
                : $"{parts[5]} {int.Parse(parts[6], System.Globalization.CultureInfo.InvariantCulture)}";
        }

        [Fact]
        public async Task SnapshotsGoFirst_ThenEachExportReadsItsPeriodsInTurn_EveryRowOnceAtItsRunsTag()
        {
            var (world, marker, logRecordsBatch, statusDataBatch) = await StartedAsync();
            var registered = await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)), Export("StatusData2", Utc(2025, 1, 7)), Snapshot("DiagnosticIds2"));
            var tags = registered.Runs.ToDictionary(run => run.Request.TableName, run => run.PositionTag);
            var snapshot = registered.Runs.Single(run => run.Request.TableName == "DiagnosticIds2").RunNumber;
            Assert.Equal((logRecordsBatch, statusDataBatch, (long)snapshot), (tags["LogRecords2"], tags["StatusData2"], tags["DiagnosticIds2"]));

            var publisher = world.Start(runTables: RunTables);
            Assert.Equal(1, await RunUntilIdleAsync(publisher));

            Assert.Equal(Rows(tags["LogRecords2"], 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
            Assert.Equal(Rows(tags["StatusData2"], 11, 12, 13), world.PublishedRows("StatusData2"));
            Assert.Equal(Rows(snapshot, 21, 22), world.PublishedRows("DiagnosticIds2"));

            // A log lists its files by path.
            var log = world.PublishedLog();
            var files = log.Where(logged => logged.Event == "file").ToList();
            Assert.Equal(["part 1"], files.Where(file => file.TableName == "DiagnosticIds2").Select(file => Chunk(file.FilePath)));
            Assert.Equal(["20241215 1", "20250101 2", "20250201 3", "20250301 4"], files.Where(file => file.TableName == "LogRecords2").Select(file => Chunk(file.FilePath)));
            Assert.Equal(["20250107 1", "20250201 2", "20250301 3"], files.Where(file => file.TableName == "StatusData2").Select(file => Chunk(file.FilePath)));
            Assert.All(files, file => Assert.Equal((tags[file.TableName], tags[file.TableName]), (file.PositionFirst.Value, file.PositionLast.Value)));

            var events = log.Where(logged => logged.Event is "export_started" or "export_completed" or "snapshot_completed").Select(logged => $"{logged.Event} {logged.TableName} {logged.PositionFirst} {logged.RowCount}");
            Assert.Equal(
            [
                $"snapshot_completed DiagnosticIds2 {snapshot} 2",
                $"export_started LogRecords2 {tags["LogRecords2"]} ",
                $"export_completed LogRecords2 {tags["LogRecords2"]} 5",
                $"export_started StatusData2 {tags["StatusData2"]} ",
                $"export_completed StatusData2 {tags["StatusData2"]} 3",
            ], events);

            var runs = world.State.ExportRuns.ToDictionary(run => run.TableName);
            Assert.All(runs.Values, run => Assert.Equal((RunState.Done, true, (string)null), (run.State, run.CompletedUtc != null, run.ResumeAfter)));
            Assert.Equal((5L, 3L, 2L), (runs["LogRecords2"].RecordsWritten, runs["StatusData2"].RecordsWritten, runs["DiagnosticIds2"].RecordsWritten));
            Assert.Equal((5, 4, 2), (runs["LogRecords2"].NextChunkNumber, runs["StatusData2"].NextChunkNumber, runs["DiagnosticIds2"].NextChunkNumber));

            // Each streamed table's highest run tag, with its manifest row's fingerprint while the row is there; class S's
            // run numbers count in neither.
            var content = (await publisher.Markers.ReadAsync(Token)).Content;
            Assert.Equal((tags["LogRecords2"], tags["StatusData2"]), (content.Runs["LogRecords2"].MaxTag.Value, content.Runs["StatusData2"].MaxTag.Value));
            Assert.Equal(world.State.ManifestEntries.SingleOrDefault(entry => entry.Id == tags["LogRecords2"])?.Fingerprint, content.Runs["LogRecords2"].MaxTagFingerprint);
            Assert.Equal(world.State.ManifestEntries.Single(entry => entry.Id == tags["StatusData2"]).Fingerprint, content.Runs["StatusData2"].MaxTagFingerprint);
            Assert.Null(content.Runs["DiagnosticIds2"].MaxTag);
        }

        [Fact]
        public async Task CycleByCycle_TheSnapshotGoesFirst_ThenTheExportsFinishEachPeriodBeforeAnyStartsTheNext()
        {
            var (world, marker, _, _) = await StartedAsync();
            await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)), Export("StatusData2", Utc(2025, 1, 7)), Snapshot("DiagnosticIds2"));

            // Three files a cycle, so each cycle's log holds the next three in the order the runs were served.
            var publisher = world.Start(runTables: RunTables, caps: CycleCaps.Default with { MaxFiles = 3 });
            Assert.Equal(3, await RunUntilIdleAsync(publisher));
            var cycles = world.PublishedLog()
                .Where(logged => logged.Event == "file")
                .GroupBy(logged => logged.LogNumber)
                .Select(cycle => string.Join(", ", cycle.Select(file => $"{file.TableName} {Chunk(file.FilePath)}")))
                .ToList();
            Assert.Equal(
            [
                "DiagnosticIds2 part 1, LogRecords2 20241215 1, LogRecords2 20250101 2",
                "LogRecords2 20250201 3, StatusData2 20250107 1, StatusData2 20250201 2",
                "LogRecords2 20250301 4, StatusData2 20250301 3",
            ], cycles);
        }

        [Fact]
        public async Task TheBudget_SpreadsARunOverCycles_WhichResumesWhereItStopped_AcrossARestartToo()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;

            // Two rows a cycle: a row a second, over a two-second cadence.
            var publisher = world.Start(maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(2));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var run = world.State.ExportRuns.Single();
            Assert.Equal((RunState.Running, 2L, 3, Utc(2025, 1, 1)), (run.State, run.RecordsWritten, run.NextChunkNumber, run.NextPeriodStart.Value));
            Assert.NotNull(run.ResumeAfter);
            // An empty budget reads nothing and changes nothing.
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(run, world.State.ExportRuns.Single());

            world.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(4L, world.State.ExportRuns.Single().RecordsWritten);

            var restarted = world.Start(maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(2));
            await RunUntilIdleAsync(restarted, () => world.Clock.Advance(TimeSpan.FromSeconds(2)));

            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
            var files = world.PublishedLog().Where(logged => logged.Event == "file").Select(logged => Chunk(logged.FilePath));
            Assert.Equal(["20241215 1", "20250101 2", "20250101 3", "20250201 4", "20250301 5"], files);
            Assert.Equal((RunState.Done, 5L), (world.State.ExportRuns.Single().State, world.State.ExportRuns.Single().RecordsWritten));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "export_started");
            Assert.Single(world.PublishedLog(), logged => logged.Event == "export_completed");
        }

        // The budget refills while the runs read. A cycle's runs still take only what it held as they started, so the cycle
        // ends and waits for its cadence; were they to read on at the rate, only a cap would end the cycle, and the streams
        // it carries would wait for it.
        [Fact]
        public async Task ACyclesRuns_TakeWhatTheBudgetHeldAsTheyStarted_ThoughItRefillsWhileTheyRead()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;

            // Two rows a second over a one-second cadence, and a quarter of a second a read: each page refills half a row,
            // which the budget would let a third page take, and the runs stay within their cadence.
            world.BeforeRead = _ => world.Clock.Advance(TimeSpan.FromMilliseconds(250));
            var publisher = world.Start(maxRowsPerSecond: 2, runCadence: TimeSpan.FromSeconds(1));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var run = world.State.ExportRuns.Single();
            Assert.Equal(Rows(tag, 1, 2), world.PublishedRows("LogRecords2"));
            Assert.Equal((RunState.Running, 2L, Utc(2025, 1, 1)), (run.State, run.RecordsWritten, run.NextPeriodStart.Value));

            // The rest over three cycles: January's last row with the one the budget kept; then, a cadence later, February's
            // and March's; then March's end.
            Assert.Equal(3, await RunUntilIdleAsync(publisher, () => world.Clock.Advance(TimeSpan.FromSeconds(1))));
            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
        }

        // A database slower than the rate: the runs read for about a cadence, and the cycle ends with its share left, so
        // its streams wait for about a cadence of runs, not for the export.
        [Fact]
        public async Task ACyclesRuns_ReadForACadenceAtMost_ThoughTheirShareIsLeft()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;

            // A million rows a second over a one-second cadence, and six tenths of a second a read: December's page and
            // January's take the runs past their cadence.
            world.BeforeRead = _ => world.Clock.Advance(TimeSpan.FromMilliseconds(600));
            var publisher = world.Start(runCadence: TimeSpan.FromSeconds(1));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var run = world.State.ExportRuns.Single();
            Assert.Equal(Rows(tag, 1, 2, 3), world.PublishedRows("LogRecords2"));
            Assert.Equal((RunState.Running, 3L, Utc(2025, 2, 1)), (run.State, run.RecordsWritten, run.NextPeriodStart.Value));

            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
        }

        // An empty page counts against the cadence too, so an export's empty periods, or a repair's empty slices, take a
        // cadence a cycle at most, not every one of them before the first row.
        [Fact]
        public async Task ACyclesRuns_StopAtTheirCadence_ThoughTheirPagesFoundNoRows()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("StatusData2", Utc(2024, 12, 15)))).Runs[0].PositionTag;

            // December holds no status data, and each page takes longer than the cadence: a period a cycle.
            world.BeforeRead = _ => world.Clock.Advance(TimeSpan.FromMilliseconds(1200));
            var publisher = world.Start(runTables: ["StatusData2"], runCadence: TimeSpan.FromSeconds(1));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.PublishedRows("StatusData2"));
            Assert.Equal(Utc(2025, 1, 1), world.State.ExportRuns.Single().NextPeriodStart.Value);

            Assert.Equal(3, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(tag, 11, 12, 13), world.PublishedRows("StatusData2"));
        }

        // The runs' time starts with them: streams that took longer than the cadence leave the runs theirs.
        [Fact]
        public async Task ACyclesRuns_HaveTheirCadence_HoweverLongItsStreamsTook()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("StatusData2", Utc(2024, 12, 15)))).Runs[0].PositionTag;
            world.AddBatch(3, Utc(2025, 6, 1));

            // The stream's read takes five seconds and a page a fifth of one, over a one-second cadence.
            world.BeforeRead = statement => world.Clock.Advance(statement.Shape == ReadShape.Paged ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5));
            var publisher = world.Start(runTables: ["StatusData2"], runCadence: TimeSpan.FromSeconds(1));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(3, world.PublishedRows("LogRecords2").Count);
            Assert.Equal(Rows(tag, 11, 12, 13), world.PublishedRows("StatusData2"));
            Assert.Equal(RunState.Done, world.State.ExportRuns.Single().State);
        }

        [Fact]
        public async Task TheExportWindow_HoldsTheExports_AndNotTheSnapshots()
        {
            var (world, marker, _, _) = await StartedAsync();
            await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)), Snapshot("DiagnosticIds2"));

            // The world's clock reads 12:00 UTC; the window opens at 14:00 for an hour.
            var publisher = world.Start(runTables: RunTables, window: new ExportWindow(true, TimeSpan.FromHours(14), 60));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(2, world.PublishedRows("DiagnosticIds2").Count);
            Assert.Empty(world.PublishedRows("LogRecords2"));
            Assert.Equal(RunState.Registered, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2").State);
            Assert.DoesNotContain(world.PublishedLog(), logged => logged.Event == "export_started");
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));

            world.Clock.Advance(TimeSpan.FromHours(2));
            await RunUntilIdleAsync(publisher);
            Assert.Equal(5, world.PublishedRows("LogRecords2").Count);
            Assert.Equal(RunState.Done, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2").State);
        }

        [Fact]
        public async Task TheWindowShuttingMidPeriod_StopsTheExportForTheCycle_ItsChunkClosedWhereItStopped()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2025, 1, 1)))).Runs[0].PositionTag;

            // A row a page and half an hour a read, in a window of 12:00 to 13:00 UTC: it shuts after January's second page,
            // with the period's rows not yet known to be all read. The cadence is two hours, so the window ends the runs,
            // not their time.
            var pages = 0;
            world.BeforeRead = _ =>
            {
                pages++;
                world.Clock.Advance(TimeSpan.FromMinutes(30));
            };
            var publisher = world.Start(runCadence: TimeSpan.FromHours(2), runPageSize: 1, window: new ExportWindow(true, TimeSpan.FromHours(12), 60));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(2, pages);
            var run = world.State.ExportRuns.Single();
            Assert.Equal((RunState.Running, 2L, 2, Utc(2025, 1, 1)), (run.State, run.RecordsWritten, run.NextChunkNumber, run.NextPeriodStart.Value));
            Assert.NotNull(run.ResumeAfter);
            Assert.Equal(Rows(tag, 2, 3), world.PublishedRows("LogRecords2"));

            // The rest at the next start, the window open.
            world.BeforeRead = null;
            await RunUntilIdleAsync(world.Start());
            Assert.Equal(Rows(tag, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
            Assert.Equal(["20250101 1", "20250201 2", "20250301 3"], world.PublishedLog().Where(logged => logged.Event == "file").Select(logged => Chunk(logged.FilePath)));
            Assert.Equal(RunState.Done, world.State.ExportRuns.Single().State);
        }

        [Fact]
        public async Task TheCaps_StopTheRunsBetweenPages_AndTheNextCycleGoesOn()
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;

            // Two files a cycle; each period's chunk is one.
            var publisher = world.Start(caps: CycleCaps.Default with { MaxFiles = 2 });
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(2, world.PublishedLog().Count(logged => logged.Event == "file"));
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
        }

        // Before each page: the files built and the open chunk as one more, the bytes built and the open chunk's estimate,
        // and the read bounds of the files built. A row a page.
        [Theory]
        [InlineData("files")]
        [InlineData("bytes")]
        [InlineData("bounds")]
        public async Task TheCaps_CountTheOpenChunk_AsAFileWithItsEstimate_AndTheBoundsBuilt_BeforeEachPage(string cap)
        {
            var (world, marker, _, _) = await StartedAsync();
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;
            var caps = cap switch
            {
                "files" => CycleCaps.Default with { MaxFiles = 2 },
                "bytes" => CycleCaps.Default with { MaxBytes = 1 },
                _ => CycleCaps.Default with { MaxReadBoundsBytes = 1 },
            };
            var publisher = world.Start(caps: caps, runPageSize: 1);
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));

            // Two files cap December's, closed, and January's open chunk with its first row; a byte caps December's open
            // chunk with its row; a byte of bounds caps December's chunk once its period's end closed it.
            var (rows, next, resumes) = cap switch
            {
                "files" => (new long[] { 1, 2 }, Utc(2025, 1, 1), true),
                "bytes" => (new long[] { 1 }, Utc(2024, 12, 15), true),
                _ => (new long[] { 1 }, Utc(2025, 1, 1), false),
            };
            var run = world.State.ExportRuns.Single();
            Assert.Equal(Rows(tag, rows), world.PublishedRows("LogRecords2"));
            Assert.Equal((RunState.Running, (long)rows.Length, next, resumes), (run.State, run.RecordsWritten, run.NextPeriodStart.Value, run.ResumeAfter != null));

            await RunUntilIdleAsync(world.Start());
            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
        }

        [Fact]
        public async Task StreamsThatStopTheCycleAtACap_LeaveTheRunsForTheNextCycle_ThoughAPageWouldFit()
        {
            var (world, marker, _, _) = await StartedAsync();
            // LogRecords2's batch of a row is a file; StatusData2's sixty rows, at a kilobyte a file, are three files or
            // more, which a cap of three doesn't hold after the first, so the streams stop with room for a run's page.
            var batch = world.AddBatch(1, Utc(2025, 1, 10));
            var from = Utc(2025, 1, 12);
            for (var id = 101L; id <= 160; id++)
            {
                world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = id, ["GeotabId"] = $"s{id}", ["Data"] = 1.5, ["DateTime"] = from.AddMinutes(id), ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            }
            world.AddStreamEntry("StatusData2", 60, PublishWorld.Stamp, PublishWorld.Stamp, from.AddMinutes(101), from.AddMinutes(160));
            var tag = (await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)))).Runs[0].PositionTag;
            Assert.Equal(batch, tag);

            string[] tables = ["LogRecords2", "StatusData2"];
            var publisher = world.Start(tables: tables, targetBytes: 1000, caps: CycleCaps.Default with { MaxFiles = 3 });
            Assert.Equal(CycleOutcome.StoppedAtCap, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(RunState.Registered, world.State.ExportRuns.Single().State);
            Assert.Equal([(1_000_001L, batch)], world.PublishedRows("LogRecords2"));
            Assert.Empty(world.PublishedRows("StatusData2"));

            await RunUntilIdleAsync(world.Start(tables: tables));
            Assert.Equal([.. Rows(batch, 1, 2, 3, 4, 5), (1_000_001L, batch), (1_000_001L, batch)], world.PublishedRows("LogRecords2"));
            Assert.Equal(60, world.PublishedRows("StatusData2").Count);
            Assert.Equal(RunState.Done, world.State.ExportRuns.Single().State);
        }

        [Fact]
        public async Task ATablesSnapshots_RunInRunNumberOrder_EachTaggedWithItsNumber()
        {
            var (world, marker, _, _) = await StartedAsync();
            var numbers = (await RegisterAsync(world, marker, Snapshot("DiagnosticIds2", RunReasons.Reexport), Snapshot("DiagnosticIds2", RunReasons.Interval))).Runs.Select(run => (long)run.RunNumber).ToList();
            Assert.Equal(numbers[0] + 1, numbers[1]);

            // Both in one cycle: the next is the first once the first is done.
            var publisher = world.Start(runTables: RunTables);
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal([(21L, numbers[0]), (21L, numbers[1]), (22L, numbers[0]), (22L, numbers[1])], world.PublishedRows("DiagnosticIds2"));
            // The re-export's snapshot first, though the interval's ranks higher.
            Assert.Equal(numbers, world.PublishedLog().Where(logged => logged.Event == "file").Select(logged => logged.PositionFirst.Value));
        }

        // A writer gap's repair of LogRecords2 from January to March, within the stamps of the world's rows, open or ended,
        // carrying the details the rule writes. No tracking row is left for its service, so no cycle's start ends it.
        static RunRequest WriterGapRepair(PublishWorld world, bool ended)
        {
            world.Source.TrackingRows.RemoveAll(row => row.ServiceId == "LogRecordProcessor2");
            var detail = new WriterGapDetail("LogRecordProcessor2", "ADAPTER-2", WriterGapDetail.Observed, PublishWorld.Stamp, PublishWorld.Stamp, ended ? WriterGapDetail.EndedByQuiet : null, 30);
            return new RunRequest("LogRecords2", RunKind.Repair, RunReasons.WriterGap, KeyMin: Utc(2025, 1, 1), KeyMax: ended ? Utc(2025, 3, 1) : null, StampMin: PublishWorld.Stamp.AddMinutes(-15), StampMax: ended ? PublishWorld.Stamp.AddMinutes(15) : null, GapDetail: detail.ToJson());
        }

        [Fact]
        public async Task AWriterGapsRepair_WaitsWhileItsGapIsOpen_AndThenUntilItsStreamHasALaterBatch_WhileOtherRunsRead()
        {
            var (world, marker, _, statusDataBatch) = await StartedAsync();
            await RegisterAsync(world, marker, WriterGapRepair(world, ended: false), Export("StatusData2", Utc(2025, 1, 7)));
            var publisher = world.Start(runTables: RunTables);

            // The export reads; the open repair doesn't, nor does any later batch of its stream release it.
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(statusDataBatch, 11, 12, 13), world.PublishedRows("StatusData2"));
            world.AddEmptyBatch("LogRecords2");
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            var open = world.State.ExportRuns.Single(run => run.TableName == "LogRecords2");
            Assert.Equal((RunState.Registered, 0L), (open.State, open.PositionTag));
            Assert.Empty(world.PublishedRows("LogRecords2"));

            // Ended, it waits still: its stream has used every id it has, and a higher one of StatusData2's doesn't count.
            var ended = WriterGapRepair(world, ended: true);
            world.State.ReplaceExportRun(open with { KeyMax = ended.KeyMax, StampMax = ended.StampMax, GapDetail = ended.GapDetail });
            world.AddEmptyBatch("StatusData2");
            Assert.Equal(0, await RunUntilIdleAsync(publisher));
            Assert.Equal((RunState.Registered, 0L), (world.State.ExportRuns.Single(run => run.TableName == "LogRecords2").State, world.State.ExportRuns.Single(run => run.TableName == "LogRecords2").PositionTag));

            // Its stream's next batch releases it at that batch's id: the rows keyed within its keys, once.
            var next = world.AddEmptyBatch("LogRecords2");
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(next, 2, 3, 4), world.PublishedRows("LogRecords2"));
            var done = world.State.ExportRuns.Single(run => run.TableName == "LogRecords2");
            Assert.Equal((RunState.Done, next, 3L), (done.State, done.PositionTag, done.RecordsWritten));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        [Fact]
        public async Task AWriterGapsRepair_ReadOverCycles_KeepsTheTagItsFirstReadFixed_AndLogsItsGapOnce()
        {
            var (world, marker, _, _) = await StartedAsync();
            await RegisterAsync(world, marker, WriterGapRepair(world, ended: true));
            var first = world.AddEmptyBatch("LogRecords2");
            // A row a cycle.
            var publisher = world.Start(maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(1));
            var tags = new List<long>();
            for (var cycle = 0; tags.Count == 0 || world.State.ExportRuns.Single().State != RunState.Done; cycle++)
            {
                Assert.True(cycle < 10, "The repair hasn't ended after ten cycles.");
                await publisher.Cycle.RunAsync(Token);
                tags.Add(world.State.ExportRuns.Single().PositionTag);
                // Each cycle's stream consumes a later batch, which doesn't move the tag.
                world.AddEmptyBatch("LogRecords2");
                world.Clock.Advance(TimeSpan.FromSeconds(1));
            }

            // Its first cycle reads to the first row, each of the next two to the next, and the last to its end.
            Assert.Equal(Enumerable.Repeat(first, 4), tags);
            Assert.Equal(Rows(first, 2, 3, 4), world.PublishedRows("LogRecords2"));
            Assert.Single(world.PublishedLog(), logged => logged.Event == "gap");
        }

        [Fact]
        public async Task AWriterGapsRepair_WaitsForAnIdAboveAnUnfinishedRunsTag_ThoughNoFileCarriesItYet()
        {
            var (world, marker, _, statusDataBatch) = await StartedAsync();
            // StatusData2 has no stream here: its export's tag is its unread batch's id, and the window holds the export.
            world.Source.TrackingRows.RemoveAll(row => row.ServiceId == "StatusDataProcessor2");
            var detail = new WriterGapDetail("StatusDataProcessor2", "ADAPTER-2", WriterGapDetail.FromRow, PublishWorld.Stamp, PublishWorld.Stamp, WriterGapDetail.EndedByRow, 30);
            var repair = new RunRequest("StatusData2", RunKind.Repair, RunReasons.WriterGap, KeyMin: Utc(2025, 1, 1), KeyMax: Utc(2025, 3, 1), StampMin: PublishWorld.Stamp.AddMinutes(-15), StampMax: PublishWorld.Stamp.AddMinutes(15), GapDetail: detail.ToJson());
            Assert.Equal(statusDataBatch, (await RegisterAsync(world, marker, Export("StatusData2", Utc(2025, 1, 7)), repair)).Runs[0].PositionTag);
            var publisher = world.Start(runTables: RunTables, window: new ExportWindow(true, TimeSpan.FromHours(14), 60));

            Assert.Equal(0, await RunUntilIdleAsync(publisher));
            Assert.All(world.State.ExportRuns.Where(run => run.TableName == "StatusData2"), run => Assert.Equal((RunState.Registered, run.Kind == RunKind.Export ? statusDataBatch : 0L), (run.State, run.PositionTag)));

            // A later batch of its stream releases it, above the export's tag: the rows within its keys.
            var next = world.AddEmptyBatch("StatusData2");
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(Rows(next, 11, 12), world.PublishedRows("StatusData2"));
        }

        [Fact]
        public async Task AWriterGapsRepair_WaitsForAnIdAboveTheTagADoneRunPublished()
        {
            var (world, marker, _, statusDataBatch) = await StartedAsync();
            // StatusData2's export, tagged at its unread batch's id, is done: only the marker's run tags hold that id.
            world.Source.TrackingRows.RemoveAll(row => row.ServiceId == "StatusDataProcessor2");
            await RegisterAsync(world, marker, Export("StatusData2", Utc(2025, 1, 7)));
            var publisher = world.Start(runTables: RunTables);
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal(statusDataBatch, (await publisher.Markers.ReadAsync(Token)).Content.Runs["StatusData2"].MaxTag);

            var detail = new WriterGapDetail("StatusDataProcessor2", "ADAPTER-2", WriterGapDetail.FromRow, PublishWorld.Stamp, PublishWorld.Stamp, WriterGapDetail.EndedByRow, 30);
            await RegisterAsync(world, await publisher.Markers.ReadAsync(Token), new RunRequest("StatusData2", RunKind.Repair, RunReasons.WriterGap, KeyMin: Utc(2025, 1, 1), KeyMax: Utc(2025, 3, 1), StampMin: PublishWorld.Stamp.AddMinutes(-15), StampMax: PublishWorld.Stamp.AddMinutes(15), GapDetail: detail.ToJson()));
            // A fresh publisher: the registration swapped the marker under the last one.
            publisher = world.Start(runTables: RunTables);
            Assert.Equal(0, await RunUntilIdleAsync(publisher));
            Assert.Equal((RunState.Registered, 0L), (world.State.ExportRuns.Single(run => run.Kind == RunKind.Repair).State, world.State.ExportRuns.Single(run => run.Kind == RunKind.Repair).PositionTag));

            var next = world.AddEmptyBatch("StatusData2");
            Assert.Equal(1, await RunUntilIdleAsync(publisher));
            Assert.Equal([.. Rows(statusDataBatch, 11, 12, 13), .. Rows(next, 11, 12)], world.PublishedRows("StatusData2").OrderBy(row => row.Position).ThenBy(row => row.Id));
        }

        [Fact]
        public async Task ASwitchedOffTablesRun_IsAbandonedAtTheStart_AndAnotherGenerationsStopsTheCycle()
        {
            var (world, marker, _, _) = await StartedAsync();
            await RegisterAsync(world, marker, Export("StatusData2", Utc(2025, 1, 7)));
            // Switched off: its run is abandoned at the start, the keys it hadn't read kept as its skipped key, and its
            // stream's batch is consumed unread.
            var switchedOff = world.Start(runTables: ["DiagnosticIds2"]);
            Assert.Equal(CycleOutcome.Published, await switchedOff.Cycle.RunAsync(Token));
            Assert.Equal(RunState.Abandoned, world.State.ExportRuns.Single().State);
            Assert.Equal((false, Utc(2025, 1, 7)), (world.State.PublishedTable("StatusData2").Enabled, world.State.PublishedTable("StatusData2").SkippedKeyMin));
            Assert.Empty(world.PublishedRows("StatusData2"));

            // A run of another generation, of a table switched on, is a bug that stops the cycle.
            var snapshot = (await RegisterAsync(world, await switchedOff.Markers.ReadAsync(Token), Snapshot("DiagnosticIds2"))).Runs.Single();
            world.State.ReplaceExportRun(world.State.ExportRuns.Single(run => run.TableName == "DiagnosticIds2") with { Generation = snapshot.Generation - 1 });
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => world.Start(runTables: ["DiagnosticIds2"]).Cycle.RunAsync(Token));
            Assert.Contains("not the cycle's", refused.Message);
        }

        // Every write of each of a run's three cycles, each data file's in turn: three rows a cycle make the snapshot and
        // December's row the first cycle's files, January's and February's first row the second's, and March the third's.
        public static TheoryData<int, FaultPoint, int> Crashes
        {
            get
            {
                var data = new TheoryData<int, FaultPoint, int>();
                foreach (var (cycle, files) in new[] { (1, 2), (2, 2), (3, 1) })
                {
                    foreach (var point in new[] { FaultPoint.CycleBuilt, FaultPoint.CycleRecorded, FaultPoint.CycleAnnounced, FaultPoint.LogUploaded, FaultPoint.LogMarkedWritten, FaultPoint.MarkerSwapped, FaultPoint.CycleApplied })
                    {
                        data.Add(cycle, point, 1);
                    }
                    for (var file = 1; file <= files; file++)
                    {
                        data.Add(cycle, FaultPoint.DataFileUploaded, file);
                        data.Add(cycle, FaultPoint.DataFileMarkedWritten, file);
                    }
                }
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Crashes))]
        public async Task ARunsCycle_CrashedAfterAnyWrite_IsFinishedByAFreshPublisher_EveryRowAndEventOnce(int crashedCycle, FaultPoint point, int occurrence)
        {
            var (world, marker, _, _) = await StartedAsync();
            var registered = await RegisterAsync(world, marker, Export("LogRecords2", Utc(2024, 12, 15)), Snapshot("DiagnosticIds2"));
            var tag = registered.Runs.Single(run => run.Request.TableName == "LogRecords2").PositionTag;
            var snapshot = (long)registered.Runs.Single(run => run.Request.TableName == "DiagnosticIds2").RunNumber;

            // Three rows a second over a one-second cadence, and a second between cycles.
            Publisher Start() => world.Start(runTables: RunTables, maxRowsPerSecond: 3, runCadence: TimeSpan.FromSeconds(1));
            var crashed = Start();
            for (var cycle = 1; cycle < crashedCycle; cycle++)
            {
                Assert.Equal(CycleOutcome.Published, await crashed.Cycle.RunAsync(Token));
                world.Clock.Advance(TimeSpan.FromSeconds(1));
            }
            // The faults count each point over the publisher's life.
            crashed.Faults.CrashAt = point;
            crashed.Faults.CrashAtOccurrence = crashed.Faults.Points.Count(reached => reached == point) + occurrence;
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token))).Point);

            await RunUntilIdleAsync(Start(), () => world.Clock.Advance(TimeSpan.FromSeconds(1)));

            Assert.Equal(Rows(tag, 1, 2, 3, 4, 5), world.PublishedRows("LogRecords2"));
            Assert.Equal(Rows(snapshot, 21, 22), world.PublishedRows("DiagnosticIds2"));
            var log = world.PublishedLog();
            var files = log.Where(logged => logged.Event == "file").ToList();
            Assert.Equal(["20241215 1", "20250101 2", "20250201 3", "20250301 4"], files.Where(file => file.TableName == "LogRecords2").Select(file => Chunk(file.FilePath)));
            Assert.Equal(["part 1"], files.Where(file => file.TableName == "DiagnosticIds2").Select(file => Chunk(file.FilePath)));
            Assert.Equal(
                world.Published.Keys.Where(path => path.StartsWith("LogRecords2/", StringComparison.Ordinal) || path.StartsWith("DiagnosticIds2/", StringComparison.Ordinal)).Order(StringComparer.Ordinal),
                files.Select(file => file.FilePath).Order(StringComparer.Ordinal));
            var logNumbers = log.Select(logged => logged.LogNumber).Distinct().Order().ToList();
            Assert.Equal(Enumerable.Range(1, logNumbers.Count).Select(number => (long)number), logNumbers);
            Assert.Equal(
                ["snapshot_completed DiagnosticIds2", "export_started LogRecords2", "export_completed LogRecords2"],
                log.Where(logged => logged.Event is "export_started" or "export_completed" or "snapshot_completed").Select(logged => $"{logged.Event} {logged.TableName}"));
            var runs = world.State.ExportRuns.ToDictionary(run => run.TableName);
            Assert.Equal((RunState.Done, 5L, RunState.Done, 2L), (runs["LogRecords2"].State, runs["LogRecords2"].RecordsWritten, runs["DiagnosticIds2"].State, runs["DiagnosticIds2"].RecordsWritten));
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
        }

        [Fact]
        public async Task Zones2sFirstSnapshot_OfItsWidestRows_IsCutIntoSeveralFilesAtTheTarget_EachRowOnce()
        {
            // A zone's points are its widest value: 40 zones of 20,000 characters each against a 100,000-byte target, so a
            // file closes after the fifth row, the first to reach the target, and the snapshot takes 8 files.
            const int Zones = 40;
            var points = new string('7', 20_000);
            var world = PublishWorld.Create("Local", root);
            for (var id = 1L; id <= Zones; id++)
            {
                world.AddRow("Zones2", new Dictionary<string, object> { ["id"] = id, ["GeotabId"] = $"z{id}", ["Points"] = points, ["Displayed"] = true, ["MustIdentifyStops"] = false, ["Version"] = 1L, ["EntityStatus"] = 1, ["RecordLastChangedUtc"] = PublishWorld.Stamp });
            }

            await RunUntilIdleAsync(world.Start(runTables: ["Zones2"], targetBytes: 100_000));

            var files = world.Published.Keys.Where(path => path.StartsWith("Zones2/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(8, files.Count);
            Assert.All(files, path => Assert.Equal(5L, (long)Assert.Single(world.Query(path, "SELECT COUNT(*) FROM read_parquet({0})"))[0]));
            Assert.Equal(Enumerable.Range(1, Zones).Select(id => (long)id), world.PublishedRows("Zones2").Select(row => row.Id));
            Assert.Single(world.PublishedRows("Zones2").Select(row => row.Position).Distinct());
        }
    }
}
