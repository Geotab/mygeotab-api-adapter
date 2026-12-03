using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A publisher's world for the cycle tests: its <c>gcap</c> state and manifest in memory, a destination, a working
    /// directory and a clock, with generation 1 started and three LogRecords2 batches waiting. A crash drops the
    /// <see cref="CyclePublisher"/>; the world survives it, as the database and the destination do.
    /// </summary>
    sealed class CycleWorld
    {
        public static readonly Guid InstanceId = Guid.Parse("4c1d2b3a-5e6f-4a7b-8c9d-0e1f2a3b4c5d");
        public static readonly PublishingIdentity Identity = new("5.3.0.0", "5.3.0.0", DataAccessProviderType.PostgreSQL, "fleet_db");
        static readonly DateTime Stamp = new(2026, 10, 14, 11, 0, 0, DateTimeKind.Utc);

        public InMemoryPublisherState State { get; } = new(InstanceId);

        public IDestination Destination { get; init; }

        public string WorkingDirectory { get; init; }

        public ObservableTimeProvider Clock { get; } = new();

        public FakeRebuilder Rebuilder { get; } = new();

        static CancellationToken Token => TestContext.Current.CancellationToken;

        public static Task<CycleWorld> CreateAsync(string kind, string root)
        {
            IDestination destination = kind switch
            {
                "Local" => new LocalDestination(Path.Combine(root, Guid.NewGuid().ToString("N")), LocalFileSystems.ForCurrentPlatform(), TimeProvider.System),
                "S3" => CreateS3(),
                "AdlsGen2" => new FakeAdlsGen2("gcapfakeaccount", "analytics").Destination("geotab/analytics"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            return CreateAsync(destination, root);

            static IDestination CreateS3()
            {
                var store = new FakeS3("amzn-s3-demo-gcap-cycle-tests", "us-east-2");
                return new S3Destination(store.Client(), store.Bucket, "geotab/analytics", TimeProvider.System);
            }
        }

        /// <summary>
        /// The world on <paramref name="destination"/>, for a test that watches the destination's fake itself.
        /// </summary>
        public static async Task<CycleWorld> CreateAsync(IDestination destination, string root)
        {
            var world = new CycleWorld { Destination = destination, WorkingDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"), "work") };
            var source = new InMemorySourceState();
            foreach (var service in SeamPrecondition.ServiceIds)
            {
                source.TrackingRows.Add(new TrackingRow(service, "ADAPTER-1", Stamp));
                world.State.AddWriterStatus(new WriterStatusRow(service, "ADAPTER-1", true, Stamp, Stamp, null, Stamp));
            }
            var starter = new GenerationStarter(world.State, new MarkerStore(destination, Identity.PublisherVersion, world.Clock), new SeamPrecondition(source, world.State), FirstStarts.None(world.State, source), NoCycleFaults.Instance, world.Clock, Identity.SourceName);
            await starter.StartAsync(new GenerationStart(GenerationChecks.FirstPublishReason, await world.State.ReadInstanceAsync(Token), null, null, null), Token);
            await world.State.EnsureStreamProgressAsync([GcapStreamCatalog.GetByTableName("LogRecords2")], Token);
            for (var batch = 0; batch < 3; batch++)
            {
                var stamp = ReadPlanScenario.Stamp.AddSeconds(batch);
                world.State.AddManifestEntry(ReadPlanScenario.Entry(0, 10, stamp, ReadPlanScenario.At(batch, 0), ReadPlanScenario.At(batch, 30), GcapLocator.Window));
            }
            return world;
        }

        /// <summary>
        /// A fresh publisher on the world: what a start builds, and a crash drops.
        /// </summary>
        public CyclePublisher Start(int uploadParallelism = 1)
        {
            var faults = new TestCycleFaults();
            var markers = new MarkerStore(Destination, Identity.PublisherVersion, Clock);
            var logWriter = new PublicationLogWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default));
            var settings = new CycleFinishSettings(WorkingDirectory, uploadParallelism);
            var finisher = new PendingCycleFinisher(State, State, markers, Destination, Rebuilder, logWriter, Identity, settings, faults);
            return new CyclePublisher(finisher, new CycleCommitter(State, finisher, logWriter, Identity, settings, faults, Clock), markers, faults);
        }

        /// <summary>
        /// A cycle of <paramref name="dataFiles"/> stream files over the waiting batches, built in its folder: each file's
        /// bytes are what a rebuild makes again, unless a test says otherwise.
        /// </summary>
        public async Task<CycleBuild> BuildAsync(CyclePublisher publisher, int dataFiles = 3)
        {
            var marker = await publisher.Markers.ReadAsync(Token);
            var cycleNumber = marker.Content.CycleNumber + 1;
            var directory = LocalCopies.CycleDirectory(WorkingDirectory, cycleNumber);
            Directory.CreateDirectory(directory);
            var entries = State.ManifestEntries;
            var files = new List<CycleDataFile>();
            for (var part = 1; part <= dataFiles; part++)
            {
                var name = OutputNames.StreamFile("LogRecords2", marker.Content.Generation, marker.Content.GenerationToken, entries[0].Id, entries[^1].Id, part);
                var bytes = Encoding.UTF8.GetBytes($"part {part} of cycle {cycleNumber}'s rows");
                Rebuilder.Contents[name] = (bytes, 10L * part);
                files.Add(new CycleDataFile("LogRecords2", name, OutputKind.Stream, "LogRecordProcessor2", entries[0].Id, entries[^1].Id, null, null, part, "{}", WriteLocal(Path.Combine(directory, name), bytes, 10L * part)));
            }
            var effects = new CycleEffects([new StreamEffect("LogRecords2", "LogRecordProcessor2", entries[^1].Fingerprint)], []);
            return new CycleBuild(marker, files, effects, []);
        }

        public static BuiltFile WriteLocal(string path, byte[] bytes, long rows)
        {
            File.WriteAllBytes(path, bytes);
            return new BuiltFile(path, rows, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(MD5.HashData(bytes)), ReadPlanScenario.At(0, 0), ReadPlanScenario.At(2, 30));
        }

        public DateOnly Today => OutputNames.RecordedDate(Clock.GetUtcNow());

        public string PathOf(CycleDataFile file) => OutputNames.DataFilePath(file.TableName, Today, file.FileName);

        public string LogPathOf(CycleBuild build, long logNumber) => OutputNames.LogFilePath(Today, OutputNames.LogFile(build.Marker.Content.Generation, build.Marker.Content.GenerationToken, logNumber));

        /// <summary>
        /// What a start does after a crash, as far as a cycle goes: the pending cycle finished by
        /// <paramref name="publisher"/> (step 10), the working directory's leftovers deleted (step 13), then the purge.
        /// </summary>
        public async Task RecoverAsync(CyclePublisher publisher)
        {
            var pending = await State.ReadPendingAsync(Token);
            if (pending.Cycles.Count == 1)
            {
                await publisher.Finisher.FinishAsync(pending.Cycles[0], withoutEffects: false, await publisher.Markers.ReadAsync(Token), Token);
            }
            if (Directory.Exists(WorkingDirectory))
            {
                Directory.Delete(WorkingDirectory, recursive: true);
            }
            await publisher.Finisher.PurgeAsync(Token);
        }

        /// <summary>
        /// Everything <paramref name="build"/> publishes is published once, under its own names, and the marker, the
        /// progress and the manifest say so.
        /// </summary>
        public async Task AssertPublishedAsync(CycleBuild build, IReadOnlyDictionary<string, byte[]> contents = null)
        {
            var marker = (await new MarkerStore(Destination, Identity.PublisherVersion, Clock).ReadAsync(Token)).Content;
            var last = build.Effects.Streams.Single().LastConsumed;
            Assert.Equal((build.CycleNumber, build.LogNumber, (Guid?)null, (long?)null), (marker.CycleNumber, marker.LogNumber, marker.AnnouncedCycleId, marker.AnnouncedLogNumber));
            Assert.NotNull(marker.CycleId);
            Assert.Equal(last, marker.Streams["LogRecords2"].LastConsumed);
            Assert.Equal(build.DataFiles.Max(file => file.PositionLast), marker.MaxPosition);
            foreach (var file in build.DataFiles)
            {
                var bytes = contents != null && contents.TryGetValue(file.FileName, out var expected) ? expected : Rebuilder.Contents[file.FileName].Bytes;
                var checksums = new FileChecksums(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), Convert.ToHexStringLower(MD5.HashData(bytes)));
                Assert.True((await Destination.GetFileAsync(PathOf(file), Token)).Holds(checksums), $"{file.FileName} isn't published as built.");
            }
            Assert.Equal(DestinationFileStatus.Complete, (await Destination.GetFileAsync(LogPathOf(build, build.LogNumber), Token)).Status);
            Assert.Equal(DestinationFileStatus.Absent, (await Destination.GetFileAsync(LogPathOf(build, build.LogNumber + 1), Token)).Status);
            Assert.Empty((await State.ReadPendingAsync(Token)).Cycles);
            Assert.Equal(last.Id, State.Progress[("LogRecords2", "LogRecordProcessor2")]);
            Assert.Equal(build.LogNumber, (await State.ReadInstanceAsync(Token)).LastAppliedLogNumber);
            Assert.DoesNotContain(State.ManifestEntries, entry => entry.Id <= last.Id);
            Assert.False(Directory.Exists(LocalCopies.CycleDirectory(WorkingDirectory, build.CycleNumber)));
        }
    }

    sealed record CyclePublisher(PendingCycleFinisher Finisher, CycleCommitter Committer, MarkerStore Markers, TestCycleFaults Faults);

    /// <summary>
    /// A rebuilder that makes, for each file name, the bytes and row count a test sets, and records what it rebuilt.
    /// </summary>
    sealed class FakeRebuilder : IPendingFileRebuilder
    {
        public ConcurrentDictionary<string, (byte[] Bytes, long Rows)> Contents { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<string> Calls { get; } = new();

        public Task<BuiltFile> RebuildAsync(PendingCycleRow cycle, PendingFileRow file, string localPath, CancellationToken cancellationToken)
        {
            var name = Path.GetFileName(localPath);
            Calls.Enqueue(name);
            var (bytes, rows) = Contents[name];
            // As the real rebuilder does, so a test may lose the whole working directory.
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            return Task.FromResult(CycleWorld.WriteLocal(localPath, bytes, rows));
        }
    }
}
