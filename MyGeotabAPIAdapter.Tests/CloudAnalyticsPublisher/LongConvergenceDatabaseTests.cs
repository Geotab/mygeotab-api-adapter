using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ConvergenceDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The long convergence tests: convergence on a scratch adapter database as in <see cref="ConvergenceDatabaseTests"/>,
    /// for the scenarios moved out of the database suite's time budget. Each runs only when
    /// MYGEOTABAPIADAPTER_TEST_LONG_CONVERGENCE is true, besides the engine's connection string: with the soak, before a
    /// merge to master and at each release.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class LongConvergenceDatabaseTests : IDisposable
    {
        const string Variable = "MYGEOTABAPIADAPTER_TEST_LONG_CONVERGENCE";

        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-convergence-db-tests", Guid.NewGuid().ToString("N")[..8]);

        static void SkipUnlessOn() =>
            Assert.SkipUnless(string.Equals(Environment.GetEnvironmentVariable(Variable), "true", StringComparison.OrdinalIgnoreCase),
                $"Set {Variable} to true to run the long convergence tests.");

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

        /// <summary>
        /// DriverChanges2's mover: a driver change fed again under its id two hours later moves; in the lake the newer
        /// version wins per key and the older one stays.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Movers_ADriverChangeMovedAfterItWasPublished_ConvergesWithBothVersionsInTheLake(string provider)
        {
            SkipUnlessOn();
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();

            await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.Driver, 1, hour: 3)]);
            await world.PublishAsync();
            await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.Driver, 2, hour: 5)]);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            Assert.Equal(1, await world.CountAsync("DriverChanges2", "DateTime", ReadPlanScenario.At(5, 5)));
            Assert.Equal(1, await world.CountNotNullAsync("DriverChanges2", "id"));
            AssertBothVersionsInTheLake(world, TableDeclarations.DriverChanges2);
            await world.AssertConvergedAsync(TableDeclarations.DriverChanges2, ConvergenceScope.WholeTable, 1);
        }

        /// <summary>
        /// Two sources under one prefix: two installs of the adapter on one engine, each with the MyGeotabVersionInfo2 row
        /// naming its own MyGeotab database, which each publisher's start reads as its source, and each publishing into a
        /// root of its own under one prefix. Both write log records and a status data under the same keys, with other
        /// values. One glob over the prefix reads both roots; merged by source and key, each source's rows converge on its
        /// own database, and each overlapping key is in the lake once per source. It needs the engine's second install
        /// (<see cref="GcapDatabaseTestSupport"/>), and is skipped without it.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TwoSourcesUnderOnePrefix_EachConvergesOnItsOwnDatabase(string provider)
        {
            SkipUnlessOn();
            GcapDatabaseTestSupport.ConnectionStringOrSkip(provider, secondInstall: true);
            var prefix = Path.Combine(root, "prefix");
            await using var first = await ConvergenceWorld.CreateAsync(provider, prefix);
            await using var second = await ConvergenceWorld.CreateAsync(provider, prefix, secondInstall: true);
            await first.WriteSourceRowAsync("gcap_source_one");
            await second.WriteSourceRowAsync("gcap_source_two");
            Assert.Equal(("gcap_source_one", "gcap_source_two"), (first.Publisher.SourceName, second.Publisher.SourceName));

            await first.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6));
            await first.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2)]);
            await second.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6).Select(logRecord =>
            {
                logRecord.Speed += 100;
                return logRecord;
            }));
            var statusData = StatusDataAt(0, 1, 2);
            statusData.Data += 100;
            await second.FeedAsync<StatusDataProcessor2, StatusData>([statusData]);
            await first.PublishAsync();
            await second.PublishAsync();
            await first.AssertNothingPendingAsync();
            await second.AssertNothingPendingAsync();

            foreach (var (world, source) in new[] { (first, "gcap_source_one"), (second, "gcap_source_two") })
            {
                foreach (var (table, atLeast) in new[] { (TableDeclarations.LogRecords2, 6), (TableDeclarations.StatusData2, 1) })
                {
                    var files = Path.Combine(prefix, "*", "lake", table.TableName, "**", "*.parquet");
                    var compared = await ConvergenceCheck.AssertConvergedAsync(world.Admin, provider, files, source, table, TestDevices);
                    Assert.True(compared >= atLeast, $"{provider} {source} {table.TableName}: only {compared} row(s) compared, but the scenario wrote at least {atLeast}.");
                }
            }
            var logRecords = ParquetReadBack.Literal(Path.Combine(prefix, "*", "lake", "LogRecords2", "**", "*.parquet"));
            var perKey = ParquetReadBack.Query($"SELECT COUNT(DISTINCT \"{PublisherColumns.Source}\"), COUNT(*) FROM read_parquet({logRecords}, hive_partitioning = false) GROUP BY \"id\"");
            Assert.Equal(6, perKey.Count);
            Assert.All(perKey, row => Assert.Equal((2L, 2L), (Convert.ToInt64(row[0], CultureInfo.InvariantCulture), Convert.ToInt64(row[1], CultureInfo.InvariantCulture))));
        }

        // Level 1 has no part in the handshake with the publisher.
        static readonly IReadOnlyDictionary<string, string> NoLevel1 = new Dictionary<string, string> { ["DatabaseSettings:EnableLevel1DatabaseMaintenance"] = "false" };

        /// <summary>
        /// The adapter's maintenance service beside a present publisher that can't acknowledge: a read through the
        /// publisher's gate never ends, so its coordinator closes the gate for each request but never answers it. The
        /// partition run at startup waits its bounded time, warns and proceeds; the periodic partition run, once due,
        /// proceeds after its cap with its warning, its request refreshed through the cap; Level 2 is skipped after its
        /// wait, recorded as a failed run, with its warning. Each request ends released, and none is acknowledged. The
        /// waits are shortened through the service's test seams, and Level 1 is switched off.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MaintenanceRuns_BesideAPublisherThatCantAcknowledge_WaitTheirBoundedTimes_ThenProceedOrSkip(string provider)
        {
            SkipUnlessOn();
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, NoLevel1);
            await using var scene = await MaintenanceScene.StartAsync(world);
            var wait = TimeSpan.FromSeconds(8);
            var refresh = TimeSpan.FromSeconds(1);
            scene.ShortenTheWaits(wait, wait, refresh);
            using var neverEnding = await scene.Gate.EnterAsync(TestContext.Current.CancellationToken);

            var (startup, startupTook) = await scene.StepWatchingAsync();
            var startupRequest = AssertPausedForButNotAcknowledged(startup, GcapMaintenanceOperation.StartupPartition, provider);
            Assert.True(startupTook >= wait, $"{provider}: the partition run at startup took {startupTook}, less than its wait.");
            Assert.True(startup[^1].RequestId == startupRequest && startup[^1].State == 0, $"{provider}: the partition run at startup left its request in place.");
            AssertLoggedNamingThePublisher(scene, "WARN|", "The partition run at startup proceeds anyway", provider);
            var startupLog = Assert.Single(await scene.NewLogsAsync());
            Assert.True(startupLog.MaintenanceTypeId == DBMaintenanceType.Partition.Id && startupLog.Success == true, $"{provider}: the partition run at startup didn't succeed.");

            scene.MakeThePeriodicPartitionRunDue();
            var (periodic, periodicTook) = await scene.StepWatchingAsync();
            var partitionRequest = AssertPausedForButNotAcknowledged(periodic, GcapMaintenanceOperation.Partition, provider);
            var partitionInPlace = periodic.Where(observation => observation.RequestId == partitionRequest && observation.State == 1).ToList();
            var requested = partitionInPlace[0].RequestedUtc.Value;
            Assert.True(partitionInPlace.Max(observation => observation.RefreshedUtc.Value) >= requested + wait - refresh - refresh,
                $"{provider}: the periodic partition run's request, put in place at {requested:O}, was last refreshed at {partitionInPlace.Max(observation => observation.RefreshedUtc.Value):O}, before its cap ran out.");
            var level2Request = AssertPausedForButNotAcknowledged(periodic, GcapMaintenanceOperation.Level2, provider);
            Assert.True(periodic[^1].RequestId == level2Request && periodic[^1].State == 0, $"{provider}: Level 2 left its request in place.");
            Assert.True(periodicTook >= wait + wait, $"{provider}: the periodic partition run and Level 2 took {periodicTook}, less than the cap and the wait.");
            AssertLoggedNamingThePublisher(scene, "WARN|", "The partition run proceeds once the other services have paused", provider);
            AssertLoggedNamingThePublisher(scene, "INFO|", "failed to pause within the allowed time", provider);
            Assert.Contains(scene.LogLines, line => line.StartsWith("WARN|Skipping Level 2 database maintenance because other services or the Cloud Analytics Publisher did not pause", StringComparison.Ordinal));
            var logs = (await scene.NewLogsAsync()).Skip(1).ToList();
            Assert.True(logs.Count == 2, $"{provider}: the second iteration wrote {logs.Count} maintenance log row(s), not the partition run's and Level 2's.");
            var partitionLog = Assert.Single(logs, log => log.MaintenanceTypeId == DBMaintenanceType.Partition.Id);
            Assert.True(partitionLog.Success == true, $"{provider}: the periodic partition run didn't succeed.");
            var level2Log = Assert.Single(logs, log => log.MaintenanceTypeId == DBMaintenanceType.Level2.Id);
            Assert.True(level2Log.Success == false && level2Log.EndTimeUtc == level2Log.StartTimeUtc, $"{provider}: Level 2 wasn't recorded as a skipped run.");
            Assert.DoesNotContain(scene.LogLines, line => line.Contains("Could not", StringComparison.Ordinal));
        }

        /// <summary>
        /// The adapter's maintenance service beside a publisher that acknowledges. The partition run at startup waits only
        /// until the coordinator's acknowledgement. A request whose write fails (a trigger refuses it) leaves Level 2 to run
        /// at once, as with the batch manifest switched off. And a refresh in flight when a run ends, held by a row lock the
        /// test takes: the run's release waits for it, the refresh lands first, then the request is released, and the
        /// coordinator reopens its gate.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MaintenanceRuns_BesideAPublisherThatAcknowledges_AFailedRequestWriteAndARefreshRacingTheRelease_LeaveEachRunAsWithoutThem(string provider)
        {
            SkipUnlessOn();
            var token = TestContext.Current.CancellationToken;
            var sqlServer = provider == "SQLServer";
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, NoLevel1);
            await using var scene = await MaintenanceScene.StartAsync(world);
            var wait = TimeSpan.FromSeconds(15);
            scene.ShortenTheWaits(wait, wait, TimeSpan.FromSeconds(1));

            // The partition run at startup: the coordinator's next poll acknowledges its request.
            var (startup, startupTook) = await scene.StepWatchingAsync();
            var startupRequest = startup.First(observation => observation.State == 1 && observation.Operation == GcapMaintenanceOperation.StartupPartition).RequestId;
            Assert.True(startup.Any(observation => observation.AckRequestId == startupRequest), $"{provider}: the publisher didn't acknowledge the partition run's request at startup.");
            Assert.True(startupTook < wait, $"{provider}: the partition run at startup took {startupTook}, its whole wait, though the publisher acknowledged.");
            Assert.DoesNotContain(scene.LogLines, line => line.StartsWith("WARN|", StringComparison.Ordinal) && line.Contains(MaintenanceScene.PublisherMachine, StringComparison.Ordinal));
            Assert.True(Assert.Single(await scene.NewLogsAsync()).Success == true, $"{provider}: the partition run at startup didn't succeed.");

            // Level 2, its request's write refused.
            await scene.FailTheRequestWritesAsync();
            IReadOnlyList<MaintenanceScene.Observation> refused;
            TimeSpan refusedTook;
            try
            {
                (refused, refusedTook) = await scene.StepWatchingAsync();
            }
            finally
            {
                await scene.StopFailingTheRequestWritesAsync();
            }
            Assert.True(refused.All(observation => observation.State == 0 && observation.RequestId == startupRequest), $"{provider}: a refused request write changed the request row.");
            Assert.True(refusedTook < wait, $"{provider}: Level 2 waited ({refusedTook}) though its request was never written.");
            Assert.Contains(scene.LogLines, line => line.StartsWith("WARN|Could not write the request", StringComparison.Ordinal) && line.Contains(MaintenanceScene.FailedWriteMessage, StringComparison.Ordinal));
            Assert.Contains(scene.LogLines, line => line == "INFO|Starting Level 2 database maintenance.");
            var ran = (await scene.NewLogsAsync())[^1];
            Assert.True(ran.MaintenanceTypeId == DBMaintenanceType.Level2.Id && ran.Success == true, $"{provider}: Level 2 didn't run to success with its request's write refused.");

            // A refresh held in flight past the run's end: a read that never ends makes the run end at its wait's end.
            scene.MakeLevel2Due();
            var shortWait = TimeSpan.FromSeconds(6);
            scene.ShortenTheWaits(shortWait, shortWait, TimeSpan.FromSeconds(1));
            Guid level2Request;
            DateTime locked;
            using (var neverEnding = await scene.Gate.EnterAsync(token))
            {
                await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                var step = world.StepAsync<DatabaseMaintenanceService2>();
                level2Request = await WaitForRequestAsync(scene, GcapMaintenanceOperation.Level2, step);
                await using var hold = await holder.BeginTransactionAsync(token);
                await holder.ExecuteAsync(sqlServer
                    ? "SELECT [id] FROM [gcap].[MaintenanceRequest] WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE [id] = 1;"
                    : "SELECT \"id\" FROM gcap.\"MaintenanceRequest\" WHERE \"id\" = 1 FOR UPDATE;", transaction: hold);
                var holderSession = await holder.ExecuteScalarAsync<int>(sqlServer ? "SELECT @@SPID;" : "SELECT pg_backend_pid();", transaction: hold);
                locked = (await scene.ObserveAsync()).At;
                Assert.True(await WaitUntilBlockedByAsync(world.Admin, provider, holderSession, step), $"{provider}: no refresh of the Level 2 request waited on the held row.");

                await Task.Delay(shortWait + TimeSpan.FromSeconds(3), token);
                Assert.False(step.IsCompleted, $"{provider}: the iteration ended while its request's refresh was held.");
                var held = await scene.ObserveAsync();
                Assert.True(held.RequestId == level2Request && held.State == 1, $"{provider}: the Level 2 request was released while its refresh was held.");
                await hold.CommitAsync(token);
                await step;
            }
            var released = await scene.ObserveAsync();
            Assert.True(released.RequestId == level2Request && released.State == 0, $"{provider}: the Level 2 request wasn't released.");
            Assert.True(released.RefreshedUtc > locked, $"{provider}: the refresh in flight, held from {locked:O}, didn't land before the release (refreshed at {released.RefreshedUtc:O}).");
            Assert.DoesNotContain(scene.LogLines, line => line.Contains("Could not refresh", StringComparison.Ordinal) || line.Contains("Could not release", StringComparison.Ordinal) || line.Contains("is no longer in place", StringComparison.Ordinal));
            var skipped = (await scene.NewLogsAsync())[^1];
            Assert.True(skipped.MaintenanceTypeId == DBMaintenanceType.Level2.Id && skipped.Success == false && skipped.EndTimeUtc == skipped.StartTimeUtc, $"{provider}: Level 2 wasn't recorded as skipped once its wait ran out.");
            for (var attempt = 0; scene.Gate.IsOpen == false; attempt++)
            {
                Assert.True(attempt < 150, $"{provider}: the coordinator didn't reopen its gate after the release.");
                await Task.Delay(100, token);
            }
        }

        /// <summary>
        /// A writer gap's repair over the default lookback, 30 days, read over many cycles. A copy of the adapter runs with
        /// the batch manifest's switch off and writes log records unannounced: one a day for 30 days back from an hour
        /// before the wall clock on device 1, whose repair reads keys from the stamps less the lookback, and one 31 days
        /// back on device 2, past it. Restarted with the switch on, the adapter records a writer gap for every streamed
        /// table; the publisher, LogRecords2 alone switched on, deletes the others' and registers a repair of LogRecords2's,
        /// which waits for the stream's next batch. A batch arrives; at a row a second over a four-second cadence, the
        /// repair reads its 30 days an hour of keys at a time, over many cycles. Nothing is left pending, the gap is logged
        /// once, device 1's log records converge, and device 2's, written before the lookback, isn't in the lake.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task WriterGaps_ARepairOverThirtyDays_ReadsOverManyCycles_AndLeavesWhatsPastTheLookback(string provider)
        {
            SkipUnlessOn();
            var publisherSettings = TableDeclarations.All.ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName == "LogRecords2" ? "true" : "false");
            publisherSettings["PublisherSettings:Runs:MaxRowsPerSecond"] = "1";
            publisherSettings["PublisherSettings:Files:MaxFileDelaySeconds"] = "4";
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, publisherSettings: publisherSettings);
            await world.PublishAsync();

            var now = DateTime.UtcNow;
            var latest = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddHours(-1);
            await world.RestartAdapterAsync(new Dictionary<string, string> { [BatchManifestSwitch] = "false" });
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 30).Select((logRecord, day) =>
            {
                logRecord.DateTime = latest.AddDays(-day);
                return logRecord;
            }).Concat(LogRecords(2, 0, 1).Select(logRecord =>
            {
                logRecord.DateTime = latest.AddDays(-31);
                return logRecord;
            })));
            await world.RestartAdapterAsync(new Dictionary<string, string> { [BatchManifestSwitch] = "true" });
            Assert.Equal(GcapStreamCatalog.Streams.Count, await world.Publisher.CountAsync("WriterGap"));

            await world.PublishAsync();
            var waiting = Assert.Single(await world.Publisher.ReadUnfinishedRunsAsync());
            Assert.Equal(("LogRecords2", RunReasons.WriterGap, RunState.Registered), (waiting.TableName, waiting.Reason, waiting.State));

            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 30, 1));
            var cycles = await FinishRunsAsync(world);
            Assert.True(cycles >= 8, $"{provider}: the repair's 30 rows, at four a cycle, took {cycles} cycles.");
            await world.AssertNothingPendingAsync();

            Assert.Equal(["LogRecords2"], world.Publisher.Query(OutputNames.PublicationLogFolder, $"SELECT table_name FROM read_parquet({{0}}) WHERE event = 'gap' AND reason = '{RunEvents.WriterGapReason}'").Select(row => (string)row[0]).ToArray());
            Assert.True(LakeRows(world, TableDeclarations.LogRecords2, $"\"{PublisherColumns.Kind}\" = 'repair' AND \"DateTime\" BETWEEN {DuckDbTime(latest.AddDays(-29))} AND {DuckDbTime(latest)}") >= 30, $"{provider}: the repair didn't carry the 30 days' log records.");
            Assert.Equal(1, await world.CountAsync("LogRecords2", "DeviceId", AdapterTablesDatabaseSupport.Device(2)));
            Assert.Equal(0, LakeRows(world, TableDeclarations.LogRecords2, $"\"DeviceId\" = {AdapterTablesDatabaseSupport.Device(2)}"));
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, ConvergenceScope.Range("DeviceId", AdapterTablesDatabaseSupport.Device(1), AdapterTablesDatabaseSupport.Device(1)), 31);
        }

        // The request for operation, from the rows read during a step: in place, the publisher's gate closed while it
        // was, and never acknowledged. Its id.
        static Guid AssertPausedForButNotAcknowledged(IReadOnlyList<MaintenanceScene.Observation> seen, string operation, string provider)
        {
            var inPlace = seen.Where(observation => observation.State == 1 && observation.Operation == operation).ToList();
            Assert.True(inPlace.Count > 0, $"{provider}: no {operation} request was seen in place.");
            var requestId = inPlace[0].RequestId.Value;
            Assert.True(inPlace.Any(observation => observation.RequestId == requestId && observation.GateOpen == false), $"{provider}: the publisher's gate never closed while the {operation} request was in place.");
            Assert.True(seen.All(observation => observation.AckRequestId != requestId), $"{provider}: the publisher acknowledged the {operation} request, though a read was open.");
            return requestId;
        }

        // A line the service logged at the level prefix gives, holding text and naming the scene's publisher.
        static void AssertLoggedNamingThePublisher(MaintenanceScene scene, string levelPrefix, string text, string provider) =>
            Assert.True(scene.LogLines.Any(line => line.StartsWith(levelPrefix, StringComparison.Ordinal) && line.Contains(text, StringComparison.Ordinal) && line.Contains(MaintenanceScene.PublisherMachine, StringComparison.Ordinal)),
                $"{provider}: nothing logged at {levelPrefix.TrimEnd('|')} holding \"{text}\" and naming {MaintenanceScene.PublisherMachine}.");

        // Reads the request row until a request for operation is in place, while step runs: its id.
        static async Task<Guid> WaitForRequestAsync(MaintenanceScene scene, string operation, Task step)
        {
            for (var attempt = 0; attempt < 300 && step.IsCompleted == false; attempt++)
            {
                var observation = await scene.ObserveAsync();
                if (observation.State == 1 && observation.Operation == operation)
                {
                    return observation.RequestId.Value;
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            Assert.Fail($"No {operation} request was put in place.");
            return Guid.Empty;
        }
    }
}
