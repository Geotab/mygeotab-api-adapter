using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A clear of the adapter database while a cycle is pending, on a scratch adapter database, opt-in per engine: the
    /// adapter's LogRecords2 rows deleted and <c>gcap</c>'s real reset called, as the clear script calls it, then a fresh
    /// start with the same settings. The cycle, of the stream's file and the first start's export chunk, crashed before
    /// its data files, after the first of the two, or after both, the working directory lost with the clear or not: each
    /// file written or still writable from its copy is logged under the old generation, every other dropped with a
    /// <c>gap</c> event, cleared before publication; nothing stops and asks; and the reset's generation follows, its first
    /// log one above the old cycle's, with no cursor, run or pending row of the old generation left in <c>gcap</c>. A crash
    /// while that cycle is finished, after its log's row update, the log's record as written, or its apply, leaves it to
    /// be finished the same way, its gap logged once.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublishClearedCycleDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-cleared-db-tests", Guid.NewGuid().ToString("N")[..8]);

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

        // LogRecords2 alone, all its history: a first start exports it beside the stream.
        static readonly IReadOnlyDictionary<string, string> FirstStart = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName == "LogRecords2" ? "true" : "false")
            .Append(new KeyValuePair<string, string>("PublisherSettings:InitialExport:From", "All"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        // Before the cycle's data files, after the first of its two, and after both; the working directory lost with the
        // clear or not.
        public static TheoryData<string, FaultPoint, int, bool> Clears
        {
            get
            {
                var data = new TheoryData<string, FaultPoint, int, bool>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var (point, occurrence) in new[] { (FaultPoint.CycleAnnounced, 1), (FaultPoint.DataFileMarkedWritten, 1), (FaultPoint.DataFileMarkedWritten, 2) })
                    {
                        foreach (var copiesLost in new[] { false, true })
                        {
                            data.Add(provider, point, occurrence, copiesLost);
                        }
                    }
                }
                return data;
            }
        }

        public static TheoryData<string, FaultPoint> Finishes
        {
            get
            {
                var data = new TheoryData<string, FaultPoint>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var point in new[] { FaultPoint.LogRegeneratedRecorded, FaultPoint.LogMarkedWritten, FaultPoint.CycleApplied })
                    {
                        data.Add(provider, point);
                    }
                }
                return data;
            }
        }

        // A start with those settings, uploading one file at a time, so that a crash after the first data file's record
        // as written leaves the second not uploaded.
        static PublishCycle Start(PublishDatabaseWorld world, TestCycleFaults faults) => world.Start(faults, FirstStart, uploadParallelism: 1);

        // Cycles until one finds nothing to do.
        static async Task RunUntilIdleAsync(PublishCycle cycle)
        {
            var cycles = 0;
            while (await cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 6, "The publisher kept finding work.");
            }
        }

        static (string Path, string Kind) Detail(string detail)
        {
            using var document = JsonDocument.Parse(detail);
            return (document.RootElement.GetProperty("file_path").GetString(), document.RootElement.GetProperty("kind").GetString());
        }

        static long? Micros(DateTime? time) => time is DateTime value ? (value - DateTime.UnixEpoch).Ticks / 10 : null;

        // The published log's events, in log and event order; their keys and recorded times in microseconds since the epoch.
        static List<(long LogNumber, string Event, string Path, string Table, long? First, long? Last, long? Rows, long? KeyFrom, long? KeyTo, long Recorded, string Reason, string Detail)> ReadLog(PublishDatabaseWorld world) =>
            world.Query(OutputNames.PublicationLogFolder, "SELECT log_number, event, file_path, table_name, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), epoch_us(recorded_utc), reason, detail FROM read_parquet({0}) ORDER BY log_number, event_number")
                .Select(row => ((long)row[0], (string)row[1], (string)row[2], (string)row[3], (long?)row[4], (long?)row[5], (long?)row[6], (long?)row[7], (long?)row[8], (long)row[9], (string)row[10], (string)row[11]))
                .ToList();

        // The world's first cycle, of its two batches' stream file and the first start's export chunk, crashed at the
        // point given: the cycle, and the data files the destination holds.
        static async Task<(PendingCycleRecord Pending, List<string> Published)> CrashAsync(PublishDatabaseWorld world, FaultPoint point, int occurrence)
        {
            world.AddBatch(3, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            world.AddBatch(2, ReadPlanScenario.At(2, 0), ReadPlanScenario.Stamp.AddSeconds(1));
            await world.SeedAsync();
            // The export reads its whole table, so the table holds the test's rows only.
            Assert.Equal(world.RowIds.Count, (int)await world.CountAdapterRowsAsync("LogRecords2"));
            var faults = new TestCycleFaults { CrashAt = point, CrashAtOccurrence = occurrence };
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => Start(world, faults).RunAsync(Token))).Point);
            var pending = (await world.ReadPendingAsync()).Cycles.Single();
            Assert.Equal(2, pending.Files.Count(file => file.Role == PendingFileRole.Data));
            return (pending, world.PublishedPaths("LogRecords2"));
        }

        // The clear: the adapter's rows deleted and gcap's reset; the working directory lost too, or not.
        static async Task ClearAsync(PublishDatabaseWorld world, bool copiesLost)
        {
            await world.ClearAdapterDatabaseAsync();
            if (copiesLost)
            {
                Directory.Delete(world.WorkingDirectory, recursive: true);
            }
        }

        [Theory]
        [MemberData(nameof(Clears))]
        public async Task AClearWhileACycleIsPending_LogsWhatsWrittenOrWritable_DropsTheRestWithGaps_ThenTheResetsGenerationStarts(string provider, FaultPoint point, int occurrence, bool copiesLost)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            var (pending, published) = await CrashAsync(world, point, occurrence);
            Assert.Equal(point == FaultPoint.CycleAnnounced ? 0 : occurrence, published.Count);
            await ClearAsync(world, copiesLost);

            await RunUntilIdleAsync(Start(world, new TestCycleFaults()));

            var dataFiles = pending.Files.Where(file => file.Role == PendingFileRole.Data).ToList();
            var dropped = copiesLost ? dataFiles.Where(file => published.Contains(file.FilePath) == false).OrderBy(file => file.FilePath, StringComparer.Ordinal).ToList() : [];
            var kept = dataFiles.Except(dropped).Select(file => file.FilePath).Order(StringComparer.Ordinal).ToList();
            var log = ReadLog(world);
            var old = log.Where(logged => logged.LogNumber == pending.Cycle.LogNumber).ToList();
            Assert.Equal(kept, old.Where(logged => logged.Event == "file").Select(logged => logged.Path).Order(StringComparer.Ordinal));
            // The kept files are the table's only ones: the dropped never published, and the reset's export of the emptied
            // table has none.
            Assert.Equal(kept, world.PublishedPaths("LogRecords2").Order(StringComparer.Ordinal));
            Assert.Equal(
                dropped.Select(file => (file.TableName, file.PositionFirst, file.PositionLast, (long?)file.RecordCount, Micros(file.KeyFrom), Micros(file.KeyTo), PendingCycleFinisher.ClearedGapReason, file.FilePath, file.Kind.Value.ToOutputName())),
                old.Where(logged => logged.Event == "gap").Select(gap => (gap.Table, gap.First, gap.Last, gap.Rows, gap.KeyFrom, gap.KeyTo, gap.Reason, Detail(gap.Detail).Path, Detail(gap.Detail).Kind)));
            // The stream's file spans its two batches, so a gap of it shows which position is which; and every event of the
            // old log, its gaps included, is at the cycle's recorded time.
            Assert.Single(dataFiles, file => file.PositionFirst < file.PositionLast);
            Assert.Single(old.Select(logged => logged.Recorded).Distinct());

            // The reset's generation follows, its first log one above the old cycle's, applied; nothing pending, the cursor
            // from nothing, and the old generation's run gone with the reset: the only run is the reset's export, of none.
            Assert.Equal("reset", (await world.ReadMarkerAsync()).Content.GenerationReason);
            Assert.Equal(pending.Cycle.LogNumber + 1, log.Single(logged => logged.Event == "generation_started" && logged.Reason == "reset").LogNumber);
            Assert.Equal(log[^1].LogNumber, await world.ReadLastAppliedLogNumberAsync());
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
            Assert.Equal(0, await world.CountAsync("PendingFile"));
            Assert.Equal(1, await world.CountAsync("PublisherInstance", provider == "SQLServer" ? "[ResetPending] = 0" : "\"ResetPending\" = false"));
            Assert.Equal(0L, await world.ReadCursorAsync());
            Assert.True(await world.CountAsync("StreamProgress") >= GcapStreamCatalog.Streams.Count, "Step 12 left a stream without its progress row.");
            Assert.Equal([("LogRecords2", RunState.Done, 0L, true)], (await world.ReadRunsAsync()).Select(run => (run.TableName, run.State, run.RecordsWritten, run.Completed)));
        }

        [Theory]
        [MemberData(nameof(Finishes))]
        public async Task AClearsCycle_CrashedWhileItsFinished_IsFinishedTheSameWay_ItsGapLoggedOnce(string provider, FaultPoint point)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            // One file written before the crash; the other's copy lost with the clear, so it's dropped.
            var (pending, published) = await CrashAsync(world, FaultPoint.DataFileMarkedWritten, 1);
            await ClearAsync(world, copiesLost: true);
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => Start(world, new TestCycleFaults { CrashAt = point }).RunAsync(Token))).Point);

            await RunUntilIdleAsync(Start(world, new TestCycleFaults()));

            var old = ReadLog(world).Where(logged => logged.LogNumber == pending.Cycle.LogNumber).ToList();
            Assert.Equal(published, old.Where(logged => logged.Event == "file").Select(logged => logged.Path));
            var dropped = pending.Files.Single(file => file.Role == PendingFileRole.Data && published.Contains(file.FilePath) == false);
            Assert.Equal([dropped.FilePath], old.Where(logged => logged.Event == "gap").Select(gap => Detail(gap.Detail).Path));
            var number = pending.Cycle.LogNumber.ToString("D19", CultureInfo.InvariantCulture);
            Assert.Single(world.PublishedPaths(OutputNames.PublicationLogFolder), path => path.Contains(number, StringComparison.Ordinal));
            Assert.Equal("reset", (await world.ReadMarkerAsync()).Content.GenerationReason);
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }
    }
}
