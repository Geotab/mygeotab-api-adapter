using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A restore of <c>gcap</c> from a backup taken mid-run, over a world in memory: an export spread over cycles, two rows
    /// a cycle, the state backed up after its first cycle and a second cycle published past the backup, then the state
    /// restored, the destination keeping everything. The next start finds gcap behind the marker and registers the export
    /// again under a new number, so no published name is used again: the new run reads on from the period the backup left
    /// the old one in, from that period's start, at a tag no lower, and every row is published; the old run is abandoned
    /// and the new one done, each run's start logged and the new one's completion. The same when a start crashed after the
    /// registration's reservation or its insert: the next start, still behind, registers the export again.
    /// </summary>
    public sealed class PublishRestoreTests : IDisposable
    {
        static readonly IReadOnlyList<DateTime> Boundaries = [Utc(2025, 1, 1), Utc(2025, 2, 1), Utc(2025, 3, 1)];

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-restore-tests", Guid.NewGuid().ToString("N"));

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

        // Two rows a cycle: a row a second, over a two-second cadence.
        static Publisher Start(PublishWorld world) => world.Start(maxRowsPerSecond: 1, runCadence: TimeSpan.FromSeconds(2));

        static async Task RunUntilIdleAsync(PublishWorld world, Publisher publisher)
        {
            var cycles = 0;
            while (await publisher.Cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 20, "The publisher kept finding work.");
                world.Clock.Advance(TimeSpan.FromSeconds(2));
            }
        }

        // An export chunk's run number, period date and chunk number, from its file's name.
        static string Chunk(string filePath)
        {
            var parts = Path.GetFileNameWithoutExtension(filePath).Split('_');
            return $"{int.Parse(parts[4], CultureInfo.InvariantCulture)} {parts[5]} {int.Parse(parts[6], CultureInfo.InvariantCulture)}";
        }

        // A world whose first cycle started the generation and consumed LogRecords2's empty batch, whose id is the export's
        // tag; then rows before the first boundary, in two periods and in the last, and an export of them all.
        async Task<(PublishWorld World, int Number, long Tag)> RegisteredAsync()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.PartitionBoundaries["LogRecords2"] = Boundaries;
            world.AddEmptyBatch("LogRecords2");
            Assert.Equal(CycleOutcome.Published, await world.Start().Cycle.RunAsync(Token));
            foreach (var (id, key) in new[] { (1L, Utc(2024, 12, 15, 10)), (2L, Utc(2025, 1, 5)), (3L, Utc(2025, 1, 6)), (4L, Utc(2025, 2, 10)), (5L, Utc(2025, 3, 20)) })
            {
                world.Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(id, PublishWorld.DeviceId, key, PublishWorld.Stamp));
            }
            var markers = new MarkerStore(world.Destination, PublishWorld.Identity.PublisherVersion, world.Clock);
            var registrar = new RunRegistrar(world.State, world.State, markers, NoCycleFaults.Instance);
            var run = (await registrar.RegisterAsync(await markers.ReadAsync(Token), [new RunRequest("LogRecords2", RunKind.Export, RunReasons.FirstStart, NextPeriodStart: Utc(2024, 12, 15))], Token)).Runs[0];
            return (world, run.RunNumber, run.PositionTag);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(FaultPoint.RunsReserved)]
        [InlineData(FaultPoint.RunsRegistered)]
        public async Task ARestoreFromMidRun_RegistersTheRunAgainUnderANewNumber_SoNoNameIsUsedTwice_AndEveryRowIsPublished(FaultPoint? crashAt)
        {
            var (world, number, tag) = await RegisteredAsync();
            // The first cycle publishes two rows, leaving the second period's chunk at its second row; the backup is taken
            // after it, and the second cycle, past the backup, publishes two more.
            var publisher = Start(world);
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var backup = world.State.Backup();
            world.Clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var pastBackup = world.PublishedLog().Where(logged => logged.Event == "file").Select(logged => Chunk(logged.FilePath)).ToList();
            Assert.Equal([$"{number} 20241215 1", $"{number} 20250101 2", $"{number} 20250101 3", $"{number} 20250201 4"], pastBackup);
            world.State.Restore(backup);
            world.Clock.Advance(TimeSpan.FromSeconds(2));

            if (crashAt is FaultPoint point)
            {
                var crashed = Start(world);
                crashed.Faults.CrashAt = point;
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashed.Cycle.RunAsync(Token))).Point);
            }
            await RunUntilIdleAsync(world, Start(world));

            // Registered again at each start that found gcap behind: the old runs abandoned, the last done, reading the
            // period the backup left the export in from its start, at the old tag, the stream not having moved.
            var runs = world.State.ExportRuns.OrderBy(run => run.RunNumber).ToList();
            var renewed = runs[^1];
            Assert.Equal(number + (crashAt == null ? 1 : 2), renewed.RunNumber);
            Assert.All(runs[..^1], run => Assert.Equal(RunState.Abandoned, run.State));
            Assert.Equal((RunState.Done, 4L, tag), (renewed.State, renewed.RecordsWritten, renewed.PositionTag));
            var files = world.PublishedLog().Where(logged => logged.Event == "file").Select(logged => logged.FilePath).ToList();
            Assert.Equal(files.Count, files.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal([.. pastBackup, $"{renewed.RunNumber} 20250101 1", $"{renewed.RunNumber} 20250201 2", $"{renewed.RunNumber} 20250301 3"], files.Select(Chunk));
            // Every row published, those past the backup twice, all at the export's tag.
            Assert.Equal([(1L, tag), (2, tag), (2, tag), (3, tag), (3, tag), (4, tag), (4, tag), (5, tag)], world.PublishedRows("LogRecords2"));
            var log = world.PublishedLog();
            Assert.Equal(2, log.Count(logged => logged.Event == "export_started"));
            Assert.Single(log, logged => logged.Event == "export_completed");
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
        }
    }
}
