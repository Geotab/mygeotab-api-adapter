using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A restore of <c>gcap</c> from a backup taken mid-run, on a scratch adapter database, opt-in per engine: a first
    /// start's export of LogRecords2 spread over cycles, two rows a cycle, <c>gcap</c> backed up after the first cycle and
    /// a second published past the backup, then <c>gcap</c> restored, its identities included, the destination keeping
    /// everything. The next start finds <c>gcap</c> behind the marker and registers the export again under a new number,
    /// so no published name is used again: the new run reads on from the period the backup left the old one in, from that
    /// period's start, at the old tag, and every row is published; the old run is abandoned and the new one done, each
    /// run's start logged and the new one's completion. The same when a start crashed after the registration's
    /// reservation or its insert: the next start, still behind, registers the export again.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublishRestoreDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-restore-db-tests", Guid.NewGuid().ToString("N")[..8]);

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

        // LogRecords2 alone, all its history, two rows a cycle: a row a second, over a two-second cadence.
        static readonly IReadOnlyDictionary<string, string> TwoRowsACycle = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName == "LogRecords2" ? "true" : "false")
            .Concat(new Dictionary<string, string>
            {
                ["PublisherSettings:InitialExport:From"] = "All",
                ["PublisherSettings:Runs:MaxRowsPerSecond"] = "1",
                ["PublisherSettings:Files:MaxFileDelaySeconds"] = "2",
            })
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        public static TheoryData<string, string> Restores
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.RunsReserved), nameof(FaultPoint.RunsRegistered) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        static async Task RunUntilIdleAsync(PublishDatabaseWorld world, PublishCycle cycle)
        {
            var cycles = 0;
            while (await cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 10, "The publisher kept finding work.");
                world.Clock.Advance(TimeSpan.FromSeconds(2));
            }
        }

        // An export chunk's run number, period date and chunk number, from its file's name.
        static string Chunk(string filePath)
        {
            var parts = Path.GetFileNameWithoutExtension(filePath).Split('_');
            return $"{int.Parse(parts[4], CultureInfo.InvariantCulture)} {parts[5]} {int.Parse(parts[6], CultureInfo.InvariantCulture)}";
        }

        static List<string> RunFiles(PublishDatabaseWorld world) => world
            .Query(OutputNames.PublicationLogFolder, "SELECT file_path FROM read_parquet({0}) WHERE event = 'file' AND contains(file_path, '_export_') ORDER BY log_number, event_number")
            .Select(row => (string)row[0])
            .ToList();

        [Theory]
        [MemberData(nameof(Restores))]
        public async Task ARestoreFromMidRun_RegistersTheRunAgainUnderANewNumber_SoNoNameIsUsedTwice_AndEveryRowIsPublished(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            // A batch the stream consumes, whose id is the export's tag, in October; rows from before the stream, two in
            // August, one in September and one in November.
            world.AddBatch(1, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await world.InsertRowsAsync(Utc(2026, 8, 5, 10), Utc(2026, 8, 6, 10), Utc(2026, 9, 10, 10), Utc(2026, 11, 15, 10));
            Assert.Equal(world.RowIds.Count, (int)await world.CountAdapterRowsAsync("LogRecords2"));

            // The first cycle publishes August's two rows; gcap is backed up after it, and the second cycle, past the
            // backup, publishes September's and October's.
            var cycle = world.Start(new TestCycleFaults(), TwoRowsACycle);
            Assert.Equal(CycleOutcome.Published, await cycle.RunAsync(Token));
            var old = Assert.Single(await world.ReadRunsAsync());
            await world.BackupGcapAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(CycleOutcome.Published, await cycle.RunAsync(Token));
            var pastBackup = RunFiles(world).Select(Chunk).ToList();
            Assert.Equal([$"{old.RunNumber} 20260805 1", $"{old.RunNumber} 20260901 2", $"{old.RunNumber} 20261001 3"], pastBackup);
            await world.RestoreGcapAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(2));

            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, TwoRowsACycle).RunAsync(Token))).Point);
            }
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), TwoRowsACycle));

            // Registered again at each start that found gcap behind: the old runs abandoned, the last done, reading the
            // period the backup left the export in from its start, at the old tag, the stream not having moved.
            var runs = await world.ReadRunsAsync();
            var renewed = runs[^1];
            Assert.Equal(old.RunNumber + (crashAt == "none" ? 1 : 2), renewed.RunNumber);
            Assert.All(runs[..^1], run => Assert.Equal(RunState.Abandoned, run.State));
            Assert.Equal((RunState.Done, (long)world.RowIds.Count, true, old.PositionTag), (renewed.State, renewed.RecordsWritten, renewed.Completed, renewed.PositionTag));
            var files = RunFiles(world);
            Assert.Equal(files.Count, files.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal([.. pastBackup, $"{renewed.RunNumber} 20260805 1", $"{renewed.RunNumber} 20260901 2", $"{renewed.RunNumber} 20261001 3", $"{renewed.RunNumber} 20261101 4"], files.Select(Chunk));
            // Every row published: the batch's by the stream, and each by the new run at the export's tag.
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(world.RowIds.Order(), rows.Select(row => row.Item1).Distinct());
            Assert.All(rows, row => Assert.Equal(old.PositionTag, row.Item2));
            var events = world.Query(OutputNames.PublicationLogFolder, "SELECT event FROM read_parquet({0})").Select(row => (string)row[0]).ToList();
            Assert.Equal((2, 1), (events.Count(logged => logged == "export_started"), events.Count(logged => logged == "export_completed")));
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }

        public static TheoryData<string> Providers => new("PostgreSQL", "SQLServer");

        // LogRecords2 alone, none of its history.
        static readonly IReadOnlyDictionary<string, string> LogRecordsAlone = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName == "LogRecords2" ? "true" : "false");

        static IReadOnlyDictionary<string, string> Confirming(string code) =>
            new Dictionary<string, string>(LogRecordsAlone) { ["OverrideSettings:ConfirmNewGeneration"] = code };

        // The publication log's events: their log number, event and file path, in log and event order.
        static List<(long LogNumber, string Event, string Path)> Log(PublishDatabaseWorld world) => world
            .Query(OutputNames.PublicationLogFolder, "SELECT log_number, event, file_path FROM read_parquet({0}) ORDER BY log_number, event_number")
            .Select(row => ((long)row[0], (string)row[1], (string)row[2]))
            .ToList();

        [Theory]
        [MemberData(nameof(Providers))]
        public async Task ARestoreFromMidCycle_DiscardsTheStaleCycle_AndTheStreamTakesTheMarkersPosition_ForTheDatabaseHoldsItsEntry(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(1, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await world.InsertRowsAsync(Utc(2026, 8, 5, 10), Utc(2026, 8, 6, 10), Utc(2026, 9, 10, 10), Utc(2026, 11, 15, 10));

            // The first cycle, of the batch's stream file and August's chunk, crashed after its record; gcap backed up then,
            // the cycle pending and its batch's manifest row not yet purged. A fresh start finishes it, and a second cycle
            // publishes past the backup.
            Assert.Equal(FaultPoint.CycleRecorded, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = FaultPoint.CycleRecorded }, TwoRowsACycle).RunAsync(Token))).Point);
            var stale = Assert.Single((await world.ReadPendingAsync()).Cycles).Cycle;
            await world.BackupGcapAsync();
            Assert.Equal(CycleOutcome.Published, await world.Start(new TestCycleFaults(), TwoRowsACycle).RunAsync(Token));
            var marker = (await world.ReadMarkerAsync()).Content;
            Assert.True(marker.LogNumber > stale.LogNumber, "No cycle was published past the backup.");
            await world.RestoreGcapAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(2));

            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), TwoRowsACycle));

            // The stale cycle discarded and its batch not published again: the stream took the marker's position. The
            // export registered again, and every row published, no name twice, each file in one log, logs numbered on.
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
            Assert.Equal(marker.Streams["LogRecords2"].LastConsumed.Id, await world.ReadCursorAsync());
            var log = Log(world);
            var files = log.Where(logged => logged.Event == "file").Select(logged => logged.Path).ToList();
            Assert.Single(files, path => path.Contains("_stream_", StringComparison.Ordinal));
            Assert.Equal(files.Count, files.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(world.PublishedPaths("LogRecords2"), files.Order(StringComparer.Ordinal));
            Assert.Equal(Enumerable.Range(1, (int)log[^1].LogNumber).Select(number => (long)number), log.Select(logged => logged.LogNumber).Distinct());
            var runs = await world.ReadRunsAsync();
            Assert.Equal([RunState.Abandoned, RunState.Done], runs.Select(run => run.State));
            Assert.Equal((long)world.RowIds.Count, runs[^1].RecordsWritten);
            var rows = world.Query("LogRecords2", "SELECT DISTINCT id FROM read_parquet({0}) ORDER BY id").Select(row => (long)row[0]);
            Assert.Equal(world.RowIds.Order(), rows);
        }

        public static TheoryData<string, string> Confirmations
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.GenerationIntentRecorded), nameof(FaultPoint.GenerationReserved), nameof(FaultPoint.GenerationStartCompleted) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Confirmations))]
        public async Task ARestorePastAConsumedBatchAndARunTaggedAtIt_StopsAndAsks_AndOnceConfirmed_ANewGenerationPublishes_ThoughItsStartCrashed(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(1, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), LogRecordsAlone));
            await world.BackupGcapAsync();
            // Past the backup: a second batch, an export registered while it's unconsumed, so tagged at its id, above the
            // cursor; then a cycle consumes it and publishes the export.
            world.AddBatch(2, ReadPlanScenario.At(2, 0), ReadPlanScenario.Stamp.AddSeconds(1));
            await world.SeedAsync();
            var tag = (await world.RegisterAsync(new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: ReadPlanScenario.Day))).Runs[0].PositionTag;
            Assert.Equal(world.EntryIds[^1], tag);
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), LogRecordsAlone));
            Assert.Equal(tag, (await world.ReadMarkerAsync()).Content.Runs["LogRecords2"].MaxTag);
            // gcap restored, the adapter's rows with it, and the adapter writes another batch: the rewound identity gives it
            // the second batch's id.
            await world.RestoreGcapAsync();
            await world.DeleteRowsAsync(world.RowIds.Skip(1).ToList());
            world.AddBatch(1, ReadPlanScenario.At(3, 0), ReadPlanScenario.Stamp.AddSeconds(2));
            await world.SeedAsync();
            Assert.Equal(tag, world.EntryIds[^1]);

            // Both checks find it: the stream's entry and the run's tag both name a row that's another now.
            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => world.Start(new TestCycleFaults(), LogRecordsAlone).RunAsync(Token));
            Assert.Contains($"consumed through entry {tag.ToString(CultureInfo.InvariantCulture)}", refusal.Message);
            Assert.Contains($"runs published tag {tag.ToString(CultureInfo.InvariantCulture)}", refusal.Message);
            var code = Regex.Match(refusal.Message, @"ConfirmNewGeneration to (\S+) and restart").Groups[1].Value;
            Assert.NotEmpty(code);

            // Confirmed, a new generation starts over the streams the marker is ahead of, even after a crash in its start,
            // and publishes the new batch.
            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, Confirming(code)).RunAsync(Token))).Point);
            }
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), Confirming(code)));
            var content = (await world.ReadMarkerAsync()).Content;
            Assert.Equal("confirmed", content.GenerationReason);
            Assert.Equal(tag, content.Streams["LogRecords2"].LastConsumed.Id);
            var generation = content.Generation.ToString(CultureInfo.InvariantCulture);
            var newFiles = world.PublishedPaths("LogRecords2").Where(path => path.Contains($"_{generation}_", StringComparison.Ordinal)).ToList();
            var published = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Single(newFiles);
            Assert.Contains((world.RowIds[^1], tag), published);
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }

        [Theory]
        [MemberData(nameof(Providers))]
        public async Task ARestoreToWithinAnUnfinishedCycle_AfterItsFiles_StopsAndAsks_BeforeAnyNameIsUsedAgain(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(1, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), LogRecordsAlone));
            await world.BackupGcapAsync();
            // A second batch's cycle, announced, its data file written, crashed before the swap; then gcap restored.
            world.AddBatch(2, ReadPlanScenario.At(2, 0), ReadPlanScenario.Stamp.AddSeconds(1));
            await world.SeedAsync();
            Assert.Equal(FaultPoint.DataFileMarkedWritten, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = FaultPoint.DataFileMarkedWritten }, LogRecordsAlone).RunAsync(Token))).Point);
            var published = world.PublishedPaths("LogRecords2");
            await world.RestoreGcapAsync();

            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => world.Start(new TestCycleFaults(), LogRecordsAlone).RunAsync(Token));

            Assert.Contains("which gcap has no record of", refusal.Message);
            Assert.Equal(published, world.PublishedPaths("LogRecords2"));
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }

        [Theory]
        [MemberData(nameof(Providers))]
        public async Task ADestinationRolledBack_StopsAndAsks(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(1, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), LogRecordsAlone));
            var copy = Path.Combine(root, Guid.NewGuid().ToString("N")[..8]);
            CopyDirectory(world.LocalRoot, copy);
            world.AddBatch(2, ReadPlanScenario.At(2, 0), ReadPlanScenario.Stamp.AddSeconds(1));
            await world.SeedAsync();
            await RunUntilIdleAsync(world, world.Start(new TestCycleFaults(), LogRecordsAlone));
            // The destination put back as it was after the first cycle.
            Directory.Delete(world.LocalRoot, recursive: true);
            CopyDirectory(copy, world.LocalRoot);

            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => world.Start(new TestCycleFaults(), LogRecordsAlone).RunAsync(Token));

            Assert.Contains("the destination went back in time", refusal.Message);
        }

        static void CopyDirectory(string from, string to)
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target);
            }
        }
    }
}
