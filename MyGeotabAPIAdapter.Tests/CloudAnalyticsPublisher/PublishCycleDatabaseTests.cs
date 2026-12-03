using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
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
    /// The publish cycle on a scratch adapter database, opt-in per engine, with <c>gcap</c>'s real state and manifest and
    /// the adapter's LogRecords2, as a start's factory builds it, publishing to a local folder: once without a crash, and
    /// crashed after every write from the first start's to the purge's, then finished by a fresh publisher. Every row is
    /// published once, at its group's position, read back through DuckDB; log numbers run from 1 and every file is in
    /// exactly one log; the cursor, the marker and <c>gcap</c> end where the last batch is, nothing pending. And a
    /// switched-off table's entries, consumed unread whether the cycle crashed after its record, its announcement, the
    /// marker's swap or its effects or not: its cursor and the marker at the last, its lowest key kept in <c>gcap</c>, no
    /// file of it, its entries purged, and no hold on its retirement.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublishCycleDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-db-tests", Guid.NewGuid().ToString("N")[..8]);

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

        public static TheoryData<string, string> Runs
        {
            get
            {
                var data = new TheoryData<string, string>();
                FaultPoint[] points =
                [
                    FaultPoint.GenerationIntentRecorded, FaultPoint.GenerationReserved, FaultPoint.GenerationStartCompleted, FaultPoint.StreamProgressEnsured,
                    FaultPoint.CycleBuilt, FaultPoint.CycleRecorded, FaultPoint.CycleAnnounced, FaultPoint.DataFileUploaded, FaultPoint.DataFileMarkedWritten,
                    FaultPoint.LogUploaded, FaultPoint.LogMarkedWritten, FaultPoint.MarkerSwapped, FaultPoint.CycleApplied, FaultPoint.PurgeChunkDeleted,
                ];
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    data.Add(provider, "none");
                    foreach (var point in points)
                    {
                        data.Add(provider, point.ToString());
                    }
                }
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Runs))]
        public async Task ACycleOnTheDatabase_CrashedAfterAnyWriteOrNot_PublishesEveryRowOnce(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(6, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            world.AddBatch(4, ReadPlanScenario.At(2, 0), ReadPlanScenario.Stamp.AddSeconds(1));
            world.AddBatch(5, ReadPlanScenario.At(3, 0), ReadPlanScenario.Stamp.AddSeconds(2));
            await world.SeedAsync();
            var last = world.EntryIds[^1];

            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                var crash = await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }).RunAsync(Token));
                Assert.Equal(point, crash.Point);
            }
            var fresh = world.Start(new TestCycleFaults());
            var runs = 0;
            while (await fresh.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++runs < 4, "The fresh publisher kept finding work.");
            }

            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(world.RowIds.Select(id => (id, last)), rows);
            var log = world.Query(OutputNames.PublicationLogFolder, "SELECT log_number, event, file_path FROM read_parquet({0}) ORDER BY log_number, event_number").Select(row => ((long)row[0], (string)row[1], (string)row[2])).ToList();
            var logNumbers = log.Select(logged => logged.Item1).Distinct().Order().ToList();
            Assert.Equal(Enumerable.Range(1, logNumbers.Count).Select(number => (long)number), logNumbers);
            Assert.Equal(world.PublishedPaths("LogRecords2"), log.Where(logged => logged.Item2 == "file").Select(logged => logged.Item3).Order());
            Assert.Single(log, logged => logged.Item2 == "generation_started");

            Assert.Equal(last, await world.ReadCursorAsync());
            Assert.Equal(last, (await world.ReadMarkerAsync()).Content.Streams["LogRecords2"].LastConsumed.Id);
            Assert.Equal(logNumbers[^1], await world.ReadLastAppliedLogNumberAsync());
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
            Assert.Equal(0, await world.CountAsync("BatchManifest", provider == "SQLServer" ? "[TableName] = 'LogRecords2'" : "\"TableName\" = 'LogRecords2'"));
            Assert.True(await world.CountAsync("StreamProgress") >= GcapStreamCatalog.Streams.Count, "Step 12 left a stream without its progress row.");
        }

        public static TheoryData<string, string> SwitchedOff
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.CycleRecorded), nameof(FaultPoint.CycleAnnounced), nameof(FaultPoint.MarkerSwapped), nameof(FaultPoint.CycleApplied) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

        [Theory]
        [MemberData(nameof(SwitchedOff))]
        public async Task ASwitchedOffTablesEntries_AreConsumedUnread_ItsLowestKeyKept_EvenWhenTheCycleCrashed(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(2, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            // StatusData2 switched off, and its entries, keyed and not, with no row behind them.
            var off = new Dictionary<string, string> { ["PublisherSettings:Tables:StatusData2"] = "false" };
            await world.AddStreamEntryAsync("StatusData2", 1, Utc(2025, 3, 1), Utc(2025, 3, 2));
            await world.AddStreamEntryAsync("StatusData2", 1, Utc(2025, 1, 15), Utc(2025, 1, 16));
            var last = await world.AddStreamEntryAsync("StatusData2", 0, null, null);

            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, off).RunAsync(Token))).Point);
            }
            var fresh = world.Start(new TestCycleFaults(), off);
            var runs = 0;
            while (await fresh.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++runs < 4, "The fresh publisher kept finding work.");
            }

            // Its cursor and the marker at its last entry, its lowest key kept, no file of it, its entries purged as
            // consumed, and no hold on its retirement; LogRecords2 published as ever.
            Assert.Equal((last, last), (await world.ReadCursorAsync("StatusData2"), (await world.ReadMarkerAsync()).Content.Streams["StatusData2"].LastConsumed.Id));
            Assert.Equal(Utc(2025, 1, 15), await world.ReadSkippedKeyAsync("StatusData2"));
            Assert.Empty(world.PublishedPaths("StatusData2"));
            Assert.Equal(0, await world.CountAsync("BatchManifest", provider == "SQLServer" ? "[TableName] = 'StatusData2'" : "\"TableName\" = 'StatusData2'"));
            Assert.Empty(await world.ReadRetirementHoldsAsync("StatusData2"));
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(world.RowIds.Select(id => (id, world.EntryIds[^1])), rows);
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }
    }
}
