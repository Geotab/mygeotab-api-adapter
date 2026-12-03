using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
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
    /// A clear of the adapter database while a cycle is pending, over a world in memory: the adapter's tables emptied, the
    /// reset the clear script calls, then a fresh start. The pending cycle is finished without reading the emptied tables
    /// and without its effects: each data file already written, or still writable from an intact local copy, is logged
    /// under the old generation; every other is dropped, with a <c>gap</c> event, cleared before publication; nothing
    /// stops and asks; and the reset's generation starts, its first log numbered one above the old cycle's. A crash while
    /// that cycle is finished leaves it to be finished the same way, its gap logged once.
    /// </summary>
    public sealed class PublishClearedCycleTests : IDisposable
    {
        static readonly string[] Tables = ["LogRecords2", "StatusData2"];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-cleared-cycle-tests", Guid.NewGuid().ToString("N"));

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

        static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

        // Before the cycle's data files, after the first of its two, and after both; the working directory lost with the
        // clear or not.
        public static TheoryData<FaultPoint, int, bool> Clears
        {
            get
            {
                var data = new TheoryData<FaultPoint, int, bool>();
                foreach (var (point, occurrence) in new[] { (FaultPoint.CycleAnnounced, 1), (FaultPoint.DataFileMarkedWritten, 1), (FaultPoint.DataFileMarkedWritten, 2) })
                {
                    foreach (var copiesLost in new[] { false, true })
                    {
                        data.Add(point, occurrence, copiesLost);
                    }
                }
                return data;
            }
        }

        static async Task<int> RunUntilIdleAsync(Publisher publisher)
        {
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 10, "The publisher kept finding work.");
            }
            return cycles;
        }

        static (string Path, string Kind) Detail(string detail)
        {
            using var document = JsonDocument.Parse(detail);
            return (document.RootElement.GetProperty("file_path").GetString(), document.RootElement.GetProperty("kind").GetString());
        }

        static long? Micros(DateTime? time) => time is DateTime value ? (value - DateTime.UnixEpoch).Ticks / 10 : null;

        // The gap events of a log, in event order: their table, positions, rows, keys in microseconds since the epoch and
        // reason, and their detail's path and kind.
        static List<(string, long?, long?, long?, long?, long?, string, string, string)> Gaps(PublishWorld world, long logNumber) =>
            world.Query(OutputNames.PublicationLogFolder + "/", $"SELECT table_name, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), reason, detail FROM read_parquet({{0}}) WHERE log_number = {logNumber.ToString(CultureInfo.InvariantCulture)} AND event = 'gap' ORDER BY event_number")
                .Select(row => ((string)row[0], (long?)row[1], (long?)row[2], (long?)row[3], (long?)row[4], (long?)row[5], (string)row[6], Detail((string)row[7]).Path, Detail((string)row[7]).Kind))
                .ToList();

        // How many recorded times a log's events have.
        static long RecordedTimes(PublishWorld world, long logNumber) =>
            (long)world.Query(OutputNames.PublicationLogFolder + "/", $"SELECT COUNT(DISTINCT recorded_utc) FROM read_parquet({{0}}) WHERE log_number = {logNumber.ToString(CultureInfo.InvariantCulture)}").Single()[0];

        // A world whose first cycle, of a file of two LogRecords2 batches and one of a StatusData2 batch, crashed at the
        // point given: the cycle and its two data files, and those the destination holds.
        static async Task<(PublishWorld World, PendingCycleRecord Pending, List<string> Published)> CrashedAsync(string root, FaultPoint point, int occurrence)
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(3, Utc(2025, 1, 5));
            world.AddBatch(2, Utc(2025, 1, 6));
            world.AddRow("StatusData2", new Dictionary<string, object> { ["id"] = 11L, ["GeotabId"] = "s11", ["Data"] = 1.5, ["DateTime"] = Utc(2025, 2, 10), ["DeviceId"] = PublishWorld.DeviceId, ["DiagnosticId"] = 7L, ["RecordCreationTimeUtc"] = PublishWorld.Stamp });
            world.AddStreamEntry("StatusData2", 1, PublishWorld.Stamp, PublishWorld.Stamp, Utc(2025, 2, 10), Utc(2025, 2, 10));
            var crashed = world.Start(tables: Tables);
            crashed.Faults.CrashAt = point;
            crashed.Faults.CrashAtOccurrence = occurrence;
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token))).Point);
            var pending = (await world.State.ReadPendingAsync(Token)).Cycles.Single();
            Assert.Equal(2, pending.Files.Count(file => file.Role == PendingFileRole.Data));
            var published = pending.Files.Where(file => file.Role == PendingFileRole.Data && world.Published.ContainsKey(file.FilePath)).Select(file => file.FilePath).ToList();
            return (world, pending, published);
        }

        // The clear: the adapter's tables emptied, so no step may read them again, its tracking rows with them, and the
        // reset; the working directory lost too, or not.
        static void Clear(PublishWorld world, bool copiesLost)
        {
            world.BeforeRead = statement => throw new InvalidOperationException($"A read of {statement.Table.TableName} after the clear emptied it.");
            world.Source.TrackingRows.Clear();
            world.State.ResetForAdapterClear();
            if (copiesLost)
            {
                Directory.Delete(world.WorkingDirectory, recursive: true);
            }
        }

        [Theory]
        [MemberData(nameof(Clears))]
        public async Task AClearWhileACycleIsPending_LogsWhatsWrittenOrWritable_DropsTheRestWithGaps_ThenTheResetsGenerationStarts(FaultPoint point, int occurrence, bool copiesLost)
        {
            var (world, pending, published) = await CrashedAsync(root, point, occurrence);
            Assert.Equal(point == FaultPoint.CycleAnnounced ? 0 : occurrence, published.Count);
            Clear(world, copiesLost);

            var publisher = world.Start(tables: Tables);
            await RunUntilIdleAsync(publisher);

            var dataFiles = pending.Files.Where(file => file.Role == PendingFileRole.Data).ToList();
            var dropped = copiesLost ? dataFiles.Where(file => published.Contains(file.FilePath) == false).OrderBy(file => file.FilePath, StringComparer.Ordinal).ToList() : [];
            var kept = dataFiles.Except(dropped).Select(file => file.FilePath).Order(StringComparer.Ordinal).ToList();
            var log = world.PublishedLog();
            var old = log.Where(logged => logged.LogNumber == pending.Cycle.LogNumber).ToList();
            Assert.Equal(kept, old.Where(logged => logged.Event == "file").Select(logged => logged.FilePath));
            Assert.All(kept, path => Assert.True(world.Published.ContainsKey(path), $"{path} isn't published."));
            Assert.All(dropped, file => Assert.False(world.Published.ContainsKey(file.FilePath), $"{file.FilePath} is published."));
            Assert.Equal(
                dropped.Select(file => (file.TableName, file.PositionFirst, file.PositionLast, (long?)file.RecordCount, Micros(file.KeyFrom), Micros(file.KeyTo), PendingCycleFinisher.ClearedGapReason, file.FilePath, file.Kind.Value.ToOutputName())),
                Gaps(world, pending.Cycle.LogNumber));
            // The gaps follow the cycle's other events; the two LogRecords2 batches' file spans two positions, so a gap of it
            // shows which is which.
            Assert.All(old.TakeLast(dropped.Count), logged => Assert.Equal("gap", logged.Event));
            Assert.Single(dataFiles, file => file.PositionFirst < file.PositionLast);
            // Every event of the old log, its gaps included, at the cycle's recorded time.
            Assert.Equal(1L, RecordedTimes(world, pending.Cycle.LogNumber));

            // The reset's generation follows, its first log one above the old cycle's.
            Assert.Equal("reset", (await publisher.Markers.ReadAsync(Token)).Content.GenerationReason);
            Assert.Equal(pending.Cycle.LogNumber + 1, log.Single(logged => logged.Event == "generation_started" && logged.Reason == "reset").LogNumber);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
            // The cycle's effects weren't applied: its streams start again from nothing.
            Assert.All(Tables, table => Assert.Equal(0L, world.State.Progress[(table, GcapStreamCatalog.GetByTableName(table).ServiceId)]));
        }

        [Theory]
        [InlineData(FaultPoint.LogRegeneratedRecorded)]
        [InlineData(FaultPoint.LogUploaded)]
        [InlineData(FaultPoint.LogMarkedWritten)]
        [InlineData(FaultPoint.MarkerSwapped)]
        [InlineData(FaultPoint.CycleApplied)]
        public async Task AClearsCycle_CrashedWhileItsFinished_IsFinishedTheSameWay_ItsGapLoggedOnce(FaultPoint point)
        {
            // One file written before the crash; the other's copy lost with the clear, so it's dropped.
            var (world, pending, published) = await CrashedAsync(root, FaultPoint.DataFileMarkedWritten, 1);
            Clear(world, copiesLost: true);
            var markers = new MarkerStore(world.Destination, PublishWorld.Identity.PublisherVersion, world.Clock);
            var before = (await markers.ReadAsync(Token)).Content.MaxPosition;
            var crashed = world.Start(tables: Tables);
            crashed.Faults.CrashAt = point;
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token))).Point);
            var kept = pending.Files.Single(file => file.FilePath == published.Single());
            var dropped = pending.Files.Single(file => file.Role == PendingFileRole.Data && published.Contains(file.FilePath) == false);
            if (point == FaultPoint.MarkerSwapped)
            {
                // The swap carries the written file's position, not the dropped one's, which is higher.
                Assert.True(dropped.PositionLast > kept.PositionLast, "The dropped file's position isn't the higher one.");
                Assert.Equal(Math.Max(before ?? 0, kept.PositionLast.Value), (await markers.ReadAsync(Token)).Content.MaxPosition);
            }

            await RunUntilIdleAsync(world.Start(tables: Tables));

            var old = world.PublishedLog().Where(logged => logged.LogNumber == pending.Cycle.LogNumber).ToList();
            Assert.Equal(published, old.Where(logged => logged.Event == "file").Select(logged => logged.FilePath));
            Assert.Equal([dropped.FilePath], old.Where(logged => logged.Event == "gap").Select(gap => Detail(gap.Detail).Path));
            Assert.Single(world.Published.Keys, path => path.StartsWith(OutputNames.PublicationLogFolder + "/", StringComparison.Ordinal) && path.Contains(LogNumberText(pending.Cycle.LogNumber), StringComparison.Ordinal));
            Assert.Equal("reset", (await markers.ReadAsync(Token)).Content.GenerationReason);
        }

        static string LogNumberText(long logNumber) => logNumber.ToString("D19", CultureInfo.InvariantCulture);
    }
}
