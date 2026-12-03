using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publish cycle over a whole world in memory: every row published once, at its group's position, with one log
    /// per cycle and the marker, the progress and the manifest as published; the generation's start logged by its first
    /// cycle; a table that waits longer than the cadence; a clear while running; a fingerprint recorded as none, then
    /// recorded by the next start that reads one; a failed run followed by another preparation, at the first run and after
    /// a success; and a refusal in the preparation.
    /// </summary>
    public sealed class PublishCycleTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-tests", Guid.NewGuid().ToString("N"));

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

        public static TheoryData<string> Destinations => new() { "Local", "S3", "AdlsGen2" };

        [Theory]
        [MemberData(nameof(Destinations))]
        public async Task ACycle_PublishesEveryRowOnceAtItsGroupsPosition_ThenFindsNothing_ThenPublishesWhatFollows(string kind)
        {
            var world = PublishWorld.Create(kind, root);
            var first = world.AddBatch(10, ReadPlanScenario.At(1, 0));
            world.AddBatch(20, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1));
            var third = world.AddBatch(5, ReadPlanScenario.At(3, 0), PublishWorld.Stamp.AddSeconds(2));
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(world.SourceRowIds().Select(id => (id, third)), world.PublishedRows("LogRecords2"));
            var log = world.PublishedLog();
            Assert.Equal([(1L, "file"), (1L, "generation_started")], log.Select(logged => (logged.LogNumber, logged.Event)));
            Assert.Equal(("LogRecords2", first, third, 35L), (log[0].TableName, log[0].PositionFirst, log[0].PositionLast, log[0].RowCount));
            Assert.Equal(GenerationChecks.FirstPublishReason, log[1].Reason);
            var marker = (await publisher.Markers.ReadAsync(Token)).Content;
            Assert.Equal((1L, 1L, third, third), (marker.CycleNumber, marker.LogNumber, marker.Streams["LogRecords2"].LastConsumed.Id, marker.MaxPosition));
            Assert.NotNull(marker.CycleId);
            Assert.Equal(third, world.State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            Assert.Empty(world.State.ManifestEntries);
            Assert.Equal(1L, (await world.State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
            Assert.Empty(Directory.EnumerateDirectories(world.WorkingDirectory));

            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(2, world.PublishedLog().Count);

            var fourth = world.AddBatch(3, ReadPlanScenario.At(4, 0), PublishWorld.Stamp.AddSeconds(3));
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(world.SourceRowIds().Select((id, index) => (id, index < 35 ? third : fourth)), world.PublishedRows("LogRecords2"));
            var second = Assert.Single(world.PublishedLog(), logged => logged.LogNumber == 2);
            Assert.Equal(("file", fourth, fourth), (second.Event, second.PositionFirst, second.PositionLast));
        }

        [Fact]
        public async Task TheFirstCycleOfAGeneration_LogsItsStart_EvenWithNothingElseToPublish()
        {
            var world = PublishWorld.Create("Local", root);
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            var started = Assert.Single(world.PublishedLog());
            Assert.Equal(("generation_started", GenerationChecks.FirstPublishReason), (started.Event, started.Reason));
            Assert.False((await publisher.Markers.ReadAsync(Token)).Content.OwesGenerationStarted);

            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Single(world.PublishedLog());
        }

        [Fact]
        public async Task ATableWaitingLongerThanTheCadence_PublishesOnceItsOldestEntryIsOldEnough_ThenAllItHas()
        {
            var world = PublishWorld.Create("Local", root);
            var publisher = world.Start(extraDelay: TimeSpan.FromMinutes(5));
            await publisher.Cycle.RunAsync(Token);
            world.AddBatch(4, ReadPlanScenario.At(1, 0));
            var newer = world.AddBatch(4, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddMinutes(4));

            world.Source.DatabaseUtcNow = PublishWorld.Stamp.AddMinutes(5).AddTicks(-1);
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.PublishedRows("LogRecords2"));

            world.Source.DatabaseUtcNow = PublishWorld.Stamp.AddMinutes(5);
            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(world.SourceRowIds().Select(id => (id, newer)), world.PublishedRows("LogRecords2"));
        }

        [Fact]
        public async Task AtTheCadencesOwnDelay_AStreamPublishesEveryCycle_WhateverTheClocksSay()
        {
            var world = PublishWorld.Create("Local", root);
            var batch = world.AddBatch(3, ReadPlanScenario.At(1, 0));
            world.Source.DatabaseUtcNow = PublishWorld.Stamp.AddHours(-1);
            var publisher = world.Start();

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(world.SourceRowIds().Select(id => (id, batch)), world.PublishedRows("LogRecords2"));
        }

        [Fact]
        public async Task AClearWhileRunning_StopsThePublisher_ByTheResetOrByTheFingerprint()
        {
            var world = PublishWorld.Create("Local", root);
            var publisher = world.Start();
            await publisher.Cycle.RunAsync(Token);

            world.Source.OldestVersionRowUtc = world.Source.OldestVersionRowUtc!.Value.AddTicks(1);
            Assert.Contains("no longer the one recorded at the start", (await Assert.ThrowsAsync<PublisherStopException>(() => publisher.Cycle.RunAsync(Token))).Message);

            var reset = PublishWorld.Create("Local", root);
            var resetPublisher = reset.Start();
            await resetPublisher.Cycle.RunAsync(Token);
            reset.State.Instance = reset.State.Instance with { ResetPending = true };
            Assert.Contains("its clear script reset gcap", (await Assert.ThrowsAsync<PublisherStopException>(() => resetPublisher.Cycle.RunAsync(Token))).Message);
        }

        [Fact]
        public async Task AClearAfterAFailedRun_StopsThePublisher_RatherThanTheNextPreparationHandlingIt()
        {
            // A failed run makes the next one prepare again; a clear since then is still the running publisher's to stop
            // for, so that its next start handles it with every start-up step.
            async Task<(PublishWorld World, Publisher Publisher)> FailedRunAsync()
            {
                var world = PublishWorld.Create("Local", root);
                world.AddBatch(2, ReadPlanScenario.At(1, 0));
                var publisher = world.Start();
                await publisher.Cycle.RunAsync(Token);
                world.AddBatch(2, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1));
                publisher.Faults.CrashAt = FaultPoint.CycleBuilt;
                publisher.Faults.CrashAtOccurrence = publisher.Faults.Points.Count(point => point == FaultPoint.CycleBuilt) + 1;
                await Assert.ThrowsAsync<SimulatedCrashException>(() => publisher.Cycle.RunAsync(Token));
                return (world, publisher);
            }

            var (reset, resetPublisher) = await FailedRunAsync();
            reset.State.Instance = reset.State.Instance with { ResetPending = true };
            Assert.Contains("its clear script reset gcap", (await Assert.ThrowsAsync<PublisherStopException>(() => resetPublisher.Cycle.RunAsync(Token))).Message);
            Assert.True((await reset.State.ReadInstanceAsync(Token)).ResetPending, "The run after the failed one started the reset generation itself.");

            var (cleared, clearedPublisher) = await FailedRunAsync();
            cleared.Source.OldestVersionRowUtc = cleared.Source.OldestVersionRowUtc!.Value.AddTicks(1);
            Assert.Contains("no longer the one recorded at the start", (await Assert.ThrowsAsync<PublisherStopException>(() => clearedPublisher.Cycle.RunAsync(Token))).Message);
        }

        [Fact]
        public async Task AFingerprintRecordedAsNone_LetsTheAdaptersFirstVersionRowArrive()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.OldestVersionRowUtc = null;
            var publisher = world.Start();
            await publisher.Cycle.RunAsync(Token);
            Assert.Null((await world.State.ReadInstanceAsync(Token)).ClearFingerprintUtc);

            world.Source.OldestVersionRowUtc = PublishWorld.Stamp;
            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
        }

        [Fact]
        public async Task AFingerprintRecordedAsNone_IsRecordedByTheNextStartThatReadsOne_AndTheCyclesThenCheckIt()
        {
            var world = PublishWorld.Create("Local", root);
            world.Source.OldestVersionRowUtc = null;
            await world.Start().Cycle.RunAsync(Token);
            world.Source.OldestVersionRowUtc = PublishWorld.Stamp;

            // The next start carries on with the generation, and records the fingerprint its checks read.
            var restarted = world.Start();
            Assert.Equal(CycleOutcome.NothingToDo, await restarted.Cycle.RunAsync(Token));
            Assert.Equal(PublishWorld.Stamp, (await world.State.ReadInstanceAsync(Token)).ClearFingerprintUtc);

            world.Source.OldestVersionRowUtc = PublishWorld.Stamp.AddTicks(1);
            Assert.Contains("no longer the one recorded at the start", (await Assert.ThrowsAsync<PublisherStopException>(() => restarted.Cycle.RunAsync(Token))).Message);
        }

        [Fact]
        public async Task AFailedRun_IsFollowedByAnotherPreparation_ThenPublishesOnce()
        {
            var world = PublishWorld.Create("Local", root);
            world.AddBatch(6, ReadPlanScenario.At(1, 0));
            var publisher = world.Start();
            publisher.Faults.CrashAt = FaultPoint.CycleBuilt;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => publisher.Cycle.RunAsync(Token));

            Assert.Equal(CycleOutcome.Published, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(2, publisher.Faults.Points.Count(point => point == FaultPoint.StreamProgressEnsured));
            Assert.Equal(6, world.PublishedRows("LogRecords2").Count);

            // A successful run doesn't prepare again.
            await publisher.Cycle.RunAsync(Token);
            Assert.Equal(2, publisher.Faults.Points.Count(point => point == FaultPoint.StreamProgressEnsured));

            // A run failing after a success, once its cycle is recorded and announced, is followed by a preparation too,
            // which finishes that cycle: the marker the success left is stale.
            world.AddBatch(4, ReadPlanScenario.At(2, 0), PublishWorld.Stamp.AddSeconds(1));
            publisher.Faults.CrashAt = FaultPoint.CycleAnnounced;
            publisher.Faults.CrashAtOccurrence = publisher.Faults.Points.Count(point => point == FaultPoint.CycleAnnounced) + 1;
            await Assert.ThrowsAsync<SimulatedCrashException>(() => publisher.Cycle.RunAsync(Token));

            Assert.Equal(CycleOutcome.NothingToDo, await publisher.Cycle.RunAsync(Token));
            Assert.Equal(3, publisher.Faults.Points.Count(point => point == FaultPoint.StreamProgressEnsured));
            Assert.Equal(10, world.PublishedRows("LogRecords2").Count);
            Assert.Empty((await world.State.ReadPendingAsync(Token)).Cycles);
        }

        [Fact]
        public async Task ARefusalInThePreparation_EndsTheCycleAsARefusedStart_WritingNothing()
        {
            var world = PublishWorld.Create("Local", root, seamReady: false);
            world.AddBatch(2, ReadPlanScenario.At(1, 0));
            var publisher = world.Start();

            await Assert.ThrowsAsync<StartupRefusedException>(() => publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.Published);
            Assert.Null(await world.Destination.ReadMarkerAsync(Token));
        }

        [Fact]
        public async Task ThePreparation_DeletesTheDestinationsTemporaryFiles_AndEnsuresEveryStreamsProgressRow()
        {
            var world = PublishWorld.Create("Local", root);
            var temporary = Path.Combine(world.LocalRoot, DestinationPaths.ControlFolder, "tmp", "0123456789abcdef0123456789abcdef.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(temporary));
            await File.WriteAllTextAsync(temporary, "torn upload", Token);
            var publisher = world.Start();

            await publisher.Cycle.RunAsync(Token);
            Assert.False(File.Exists(temporary));
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => (stream.TableName, stream.ServiceId)).Order(), world.State.Progress.Keys.Order());
            Assert.Equal(world.Source.OldestVersionRowUtc, (await world.State.ReadInstanceAsync(Token)).ClearFingerprintUtc);
        }

        [Fact]
        public async Task AClearBetweenTheChecksAndTheRecord_IsCaughtByTheFirstCycle()
        {
            // The preparation records the fingerprint the checks passed, not a later read.
            var world = PublishWorld.Create("Local", root);
            world.State.Before = name =>
            {
                if (name == nameof(InMemoryPublisherState.EnsureStreamProgressAsync))
                {
                    world.Source.OldestVersionRowUtc = PublishWorld.Stamp;
                }
            };
            var publisher = world.Start();

            await Assert.ThrowsAsync<PublisherStopException>(() => publisher.Cycle.RunAsync(Token));
            Assert.Empty(world.Published);
        }
    }
}
