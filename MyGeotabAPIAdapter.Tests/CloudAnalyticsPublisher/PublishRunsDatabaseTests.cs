using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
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
    /// A first start on a scratch adapter database, opt-in per engine, by the cycle a start's factory builds, publishing to
    /// a local folder, with LogRecords2 and DiagnosticIds2 switched on and all their history in scope. The start registers
    /// an export of LogRecords2 from its lowest key's day over the table's monthly partitions and a snapshot of
    /// DiagnosticIds2, under the numbers its reservation left in the marker, even when it crashed after the reservation or
    /// after <c>gcap</c>'s record. Every row is published once at its run's tag, beside the stream's own copies of the batch
    /// it hadn't consumed, read back through DuckDB, the export's chunks one a period; each run's events are in the log and
    /// every file is in one log; <c>gcap</c>'s runs end done; and the marker holds the export's tag with its manifest row's
    /// fingerprint. Then DiagnosticIds2 on a minute's interval: snapshotted again once a minute has passed since its first
    /// start's snapshot began, at its number, even when the cycle crashed after the registration's swap or its insert; its
    /// last start in <c>gcap</c>; and each catalog table's row, switched as set. And a purge summary written after the first
    /// start: a repair per window at the next cycle's start, in the same swap as the snapshot, the summary deleted with
    /// their insert and its hold on retirement passed to them; read in the same cycle, the purged rows published at their
    /// tag as repairs, the summary's gap logged, and the hold gone with them. A switched-off table's summary, or writer
    /// gap, is deleted at the next cycle's start with no repair, its lowest key, or where the repair's keys would have
    /// started, kept in <c>gcap</c> and its hold gone. And a table switched off, then back on under <c>None</c>: exported
    /// from the lowest key it skipped, under the number its swap reserved, even when the start crashed after the swap or
    /// after the switch; its key cleared and its row enabled. And a re-export request: its table exported again at the
    /// stream's position, once, the same id at the next start doing nothing.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublishRunsDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-publish-runs-db-tests", Guid.NewGuid().ToString("N")[..8]);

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

        public static TheoryData<string, string> Starts
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.GenerationReserved), nameof(FaultPoint.GenerationStartCompleted) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        public static TheoryData<string, string> Intervals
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

        // LogRecords2 and DiagnosticIds2 alone, DiagnosticIds2 snapshotted every minute; none of the history.
        static readonly IReadOnlyDictionary<string, string> EveryMinute = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName is "LogRecords2" or "DiagnosticIds2" ? "true" : "false")
            .Append(new KeyValuePair<string, string>("PublisherSettings:Snapshots:IntervalMinutes:DiagnosticIds2", "1"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        // LogRecords2 and DiagnosticIds2 alone, all their history.
        static readonly IReadOnlyDictionary<string, string> FirstStart = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName is "LogRecords2" or "DiagnosticIds2" ? "true" : "false")
            .Append(new KeyValuePair<string, string>("PublisherSettings:InitialExport:From", "All"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        static DateTime Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

        // Cycles until one finds nothing to do; returns those that did something.
        static async Task<int> RunUntilIdleAsync(PublishCycle cycle)
        {
            var cycles = 0;
            while (await cycle.RunAsync(Token) != CycleOutcome.NothingToDo)
            {
                Assert.True(++cycles < 6, "The publisher kept finding work.");
            }
            return cycles;
        }

        // A run file's name: an export chunk's period date and number, or a snapshot's part.
        static string Chunk(string filePath)
        {
            var parts = Path.GetFileNameWithoutExtension(filePath).Split('_');
            return parts[3] == "snapshot"
                ? $"part {int.Parse(parts[5], CultureInfo.InvariantCulture)}"
                : $"{parts[5]} {int.Parse(parts[6], CultureInfo.InvariantCulture)}";
        }

        [Theory]
        [MemberData(nameof(Starts))]
        public async Task AFirstStart_ExportsAndSnapshotsTheDatabasesTables_EveryRowOnceAtItsRunsTag_BesideTheStream(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            // A batch the stream hasn't consumed, whose id becomes the export's tag; rows from before the stream, in
            // August, September and November, which only the export reads; and the snapshot's rows.
            world.AddBatch(3, ReadPlanScenario.At(1, 0), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            await world.InsertRowsAsync(Utc(2026, 8, 5, 10), Utc(2026, 9, 10, 10), Utc(2026, 11, 15, 10));
            long[] diagnostics = [OtherTablesDatabaseSupport.DiagnosticId + 1, OtherTablesDatabaseSupport.DiagnosticId + 2];
            await world.InsertDiagnosticIdsAsync(diagnostics);
            var batch = world.EntryIds[0];
            var tagEntry = await world.ReadManifestEntryAsync(batch);
            var rowIds = world.RowIds;
            // Each run reads its whole table, so the tables hold the test's rows only.
            Assert.Equal((rowIds.Count, diagnostics.Length), ((int)await world.CountAdapterRowsAsync("LogRecords2"), (int)await world.CountAdapterRowsAsync("DiagnosticIds2")));

            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, FirstStart).RunAsync(Token))).Point);
            }
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(new TestCycleFaults(), FirstStart)));

            // The first start's runs, under the marker's numbers: the export tagged at the batch, the snapshot at its number.
            var content = (await world.ReadMarkerAsync()).Content;
            var runs = await world.ReadRunsAsync();
            Assert.Equal(
            [
                ("DiagnosticIds2", content.Runs["DiagnosticIds2"].LastRunNumber, RunState.Done, (long)diagnostics.Length, true, (string)null, (long)content.Runs["DiagnosticIds2"].LastRunNumber, RunReasons.FirstStart),
                ("LogRecords2", content.Runs["LogRecords2"].LastRunNumber, RunState.Done, (long)rowIds.Count, true, (string)null, batch, RunReasons.FirstStart),
            ], runs);
            var snapshotTag = runs[0].PositionTag;

            // The stream's copies of its batch's rows at its id, and the export's of every row at its tag, the same id.
            List<(long, long)> expected = [.. rowIds.Take(3).Select(id => (id, batch)), .. rowIds.Select(id => (id, batch))];
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(expected.Order(), rows);
            var snapshotRows = world.Query("DiagnosticIds2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(diagnostics.Select(id => (id, snapshotTag)), snapshotRows);

            // The export's chunks, one a period from the lowest key's day, and the snapshot's one part, each at its run's
            // tag; every file in one log.
            var log = world.Query(OutputNames.PublicationLogFolder, "SELECT event, table_name, position_first, position_last, row_count, file_path FROM read_parquet({0}) ORDER BY log_number, event_number")
                .Select(row => (Event: (string)row[0], Table: (string)row[1], First: (long?)row[2], Last: (long?)row[3], Rows: (long?)row[4], Path: (string)row[5]))
                .ToList();
            var runFiles = log.Where(logged => logged.Event == "file" && logged.Path.Contains("_stream_", StringComparison.Ordinal) == false).ToList();
            Assert.Equal(["20260805 1", "20260901 2", "20261001 3", "20261101 4"], runFiles.Where(file => file.Table == "LogRecords2").Select(file => Chunk(file.Path)));
            Assert.Equal(["part 1"], runFiles.Where(file => file.Table == "DiagnosticIds2").Select(file => Chunk(file.Path)));
            Assert.All(runFiles, file => Assert.Equal(file.Table == "LogRecords2" ? (batch, batch) : (snapshotTag, snapshotTag), (file.First.Value, file.Last.Value)));
            Assert.Equal(
                world.PublishedPaths("LogRecords2").Concat(world.PublishedPaths("DiagnosticIds2")).Order(StringComparer.Ordinal),
                log.Where(logged => logged.Event == "file").Select(logged => logged.Path).Order(StringComparer.Ordinal));

            Assert.Single(log, logged => logged.Event == "generation_started");
            var events = log.Where(logged => logged.Event is "export_started" or "export_completed" or "snapshot_completed").Select(logged => $"{logged.Event} {logged.Table} {logged.First} {logged.Last} {logged.Rows}");
            Assert.Equal(
            [
                $"snapshot_completed DiagnosticIds2 {snapshotTag} {snapshotTag} {diagnostics.Length}",
                $"export_started LogRecords2 {batch} {batch} ",
                $"export_completed LogRecords2 {batch} {batch} {rowIds.Count}",
            ], events);

            // The marker holds the export's tag with its manifest row's fingerprint, read before the row was purged; class
            // S's run numbers count in none.
            Assert.Equal((batch, tagEntry.Fingerprint), (content.Runs["LogRecords2"].MaxTag.Value, content.Runs["LogRecords2"].MaxTagFingerprint));
            Assert.Null(content.Runs["DiagnosticIds2"].MaxTag);
            Assert.Equal(batch, await world.ReadCursorAsync());
            Assert.Equal(0, await world.CountAsync("PendingCycle"));
        }

        [Theory]
        [MemberData(nameof(Intervals))]
        public async Task AClassSTable_IsSnapshottedAgainOnItsInterval_AtItsNumber_ItsLastStartInGcap(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            long[] diagnostics = [OtherTablesDatabaseSupport.DiagnosticId + 1, OtherTablesDatabaseSupport.DiagnosticId + 2];
            await world.InsertDiagnosticIdsAsync(diagnostics);
            Assert.Equal(diagnostics.Length, (int)await world.CountAdapterRowsAsync("DiagnosticIds2"));
            var cycle = world.Start(new TestCycleFaults(), EveryMinute);

            // The first start's snapshot; then nothing until a minute has passed since it began.
            Assert.Equal(1, await RunUntilIdleAsync(cycle));
            var started = world.Clock.GetUtcNow().UtcDateTime;
            Assert.Equal(started, await world.ReadLastSnapshotStartedAsync("DiagnosticIds2"));
            world.Clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(0, await RunUntilIdleAsync(cycle));
            world.Clock.Advance(TimeSpan.FromSeconds(1));
            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, EveryMinute).RunAsync(Token))).Point);
                cycle = world.Start(new TestCycleFaults(), EveryMinute);
            }
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // Two snapshots, each at its number; a crash after the swap burnt one.
            var runs = await world.ReadRunsAsync();
            var first = runs[0].RunNumber;
            var second = crashAt == nameof(FaultPoint.RunsReserved) ? first + 2 : first + 1;
            Assert.Equal(
            [
                ("DiagnosticIds2", first, RunState.Done, (long)diagnostics.Length, true, (string)null, (long)first, RunReasons.FirstStart),
                ("DiagnosticIds2", second, RunState.Done, (long)diagnostics.Length, true, (string)null, (long)second, RunReasons.Interval),
            ], runs);
            Assert.Equal(started.AddMinutes(1), await world.ReadLastSnapshotStartedAsync("DiagnosticIds2"));
            var rows = world.Query("DiagnosticIds2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(diagnostics.SelectMany(id => new[] { (id, (long)first), (id, (long)second) }), rows);

            // Each catalog table's row, switched as set.
            Assert.Equal(
                TableDeclarations.All.Select(table => (table.TableName, table.TableName is "LogRecords2" or "DiagnosticIds2")).OrderBy(row => row.TableName, StringComparer.Ordinal),
                await world.ReadPublishedSwitchesAsync());
        }

        [Theory]
        [MemberData(nameof(Intervals))]
        public async Task APurgeSummary_BecomesARepairPerWindowAtTheNextCycleStart_InTheSnapshotsSwap_GoneWithTheirInsert_AndTheyreRead(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            await world.InsertDiagnosticIdsAsync(OtherTablesDatabaseSupport.DiagnosticId + 1, OtherTablesDatabaseSupport.DiagnosticId + 2);
            var cycle = world.Start(new TestCycleFaults(), EveryMinute);
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // Then the safety net purges two batches unread, keyed a week apart, whose rows the adapter still holds, at
            // the ends of the summary's stamps and of its second window; beside rows no repair reads, stamped a
            // microsecond after the summary's stamps, or keyed between its windows. And the snapshot's interval passes.
            var stampMin = ReadPlanScenario.Stamp;
            var purged = await world.InsertRowsAsync([(Utc(2026, 9, 1), stampMin), (Utc(2026, 9, 1).AddMinutes(59), stampMin.AddMinutes(5)), (Utc(2026, 9, 8, 1), stampMin)]);
            await world.InsertRowsAsync([(Utc(2026, 9, 1).AddMinutes(30), stampMin.AddMinutes(5).AddMicroseconds(1)), (Utc(2026, 9, 4), stampMin)]);
            var keyRanges = GcapManifestPurger.FormatKeyRanges([(Utc(2026, 9, 1), Utc(2026, 9, 1, 1)), (Utc(2026, 9, 8), Utc(2026, 9, 8, 1))]);
            var summary = await world.AddPurgeSummaryAsync("LogRecords2", "LogRecordProcessor2", 1001, 1002, stampMin, stampMin.AddMinutes(5), Utc(2026, 9, 1), Utc(2026, 9, 8, 1), keyRanges, rows: 3);
            Assert.Equal([("purged batches awaiting repair", Utc(2026, 9, 1))], await world.ReadRetirementHoldsAsync("LogRecords2"));
            world.Clock.Advance(TimeSpan.FromMinutes(1));
            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, EveryMinute).RunAsync(Token))).Point);
                // The summary goes with the repairs' insert, or not at all.
                Assert.Equal(point == FaultPoint.RunsReserved ? 1 : 0, await world.CountPurgeSummariesAsync("LogRecords2"));
                cycle = world.Start(new TestCycleFaults(), EveryMinute);
            }
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // The snapshot read; the repairs registered under the marker's last numbers, tagged at the summary's last id,
            // and read in the same cycle: the first window's two rows, and the second's one, at its highest key.
            var last = (await world.ReadMarkerAsync()).Content.Runs["LogRecords2"].LastRunNumber;
            var runs = await world.ReadRunsAsync();
            Assert.Equal([(RunReasons.FirstStart, RunState.Done), (RunReasons.Interval, RunState.Done)], runs.Where(run => run.TableName == "DiagnosticIds2").Select(run => (run.Reason, run.State)));
            Assert.Equal(
            [
                ("LogRecords2", last - 1, RunState.Done, 2L, true, (string)null, 1002L, RunReasons.PurgeSummary),
                ("LogRecords2", last, RunState.Done, 1L, true, (string)null, 1002L, RunReasons.PurgeSummary),
            ], runs.Where(run => run.TableName == "LogRecords2"));
            Assert.DoesNotContain(await world.ReadUnfinishedRunsAsync(), run => run.TableName == "LogRecords2");

            // The purged rows published once, at the repairs' tag, as repairs; no other row.
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position}, {PublisherColumns.Kind} FROM read_parquet({{0}}) ORDER BY id").Select(row => ((long)row[0], (long)row[1], (string)row[2])).ToList();
            Assert.Equal(purged.Select(id => (id, 1002L, "repair")), rows);

            // The summary's gap, once: its batches, their rows and keys, and its details as the first repair kept them.
            var logged = world.Query(OutputNames.PublicationLogFolder, "SELECT table_name, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), reason, detail FROM read_parquet({0}) WHERE event = 'gap'");
            var gap = Assert.Single(logged);
            Assert.Equal(("LogRecords2", 1001L, 1002L, 3L, EpochMicros(Utc(2026, 9, 1)), EpochMicros(Utc(2026, 9, 8, 1)), RunEvents.PurgeGapReason), ((string)gap[0], (long)gap[1], (long)gap[2], (long)gap[3], (long)gap[4], (long)gap[5], (string)gap[6]));
            using var detail = JsonDocument.Parse((string)gap[7]);
            Assert.Equal((summary, 1001L, 1002L, 2), (detail.RootElement.GetProperty("summary").GetInt64(), detail.RootElement.GetProperty("first_manifest_id").GetInt64(), detail.RootElement.GetProperty("last_manifest_id").GetInt64(), detail.RootElement.GetProperty("windows").GetInt32()));

            // The summary's gone, and so is its hold on retirement, which passed to the repairs, done now.
            Assert.Equal(0, await world.CountPurgeSummariesAsync("LogRecords2"));
            Assert.Empty(await world.ReadRetirementHoldsAsync("LogRecords2"));
        }

        static long EpochMicros(DateTime time) => (time - DateTime.UnixEpoch).Ticks / 10;

        public static TheoryData<string, string> WriterGapEndings
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.CycleAnnounced) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        // LogRecords2 alone, none of its history, its repairs' keys two days before their stamps.
        static readonly IReadOnlyDictionary<string, string> LogRecordsAlone = TableDeclarations.All
            .ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", table => table.TableName == "LogRecords2" ? "true" : "false")
            .Append(new KeyValuePair<string, string>("PublisherSettings:Repairs:RepairLookbackDays", "2"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        [Theory]
        [MemberData(nameof(WriterGapEndings))]
        public async Task AWriterGap_BecomesAnEndedRepair_ThatWaitsForItsStreamsNextBatch_AndReadsTheUnannouncedRowsAtItsId(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            var stamp = ReadPlanScenario.Stamp;
            world.AddBatch(2, Utc(2026, 10, 10), stamp.AddDays(-5));
            await world.SeedAsync();
            var cycle = world.Start(new TestCycleFaults(), LogRecordsAlone);
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // Then a copy writes with the switch off, an hour on from the last stamp announced, and a copy restarting with
            // the switch on records the writer gap. Of the copy's rows, one lies at the start of the repair's keys and
            // stamps and one at the end of its stamps; one is stamped a microsecond after its stamps, and one keyed a
            // microsecond before its keys. Its keys run a day past its stamps, for rows dated ahead.
            var unannounced = stamp.AddHours(1);
            var stampMin = stamp - WriterGaps.StampMargin;
            var stampMax = unannounced + WriterGaps.StampMargin;
            var keyMin = stampMin.AddDays(-2);
            var keyMax = stampMax + WriterGaps.FutureKeyMargin;
            var read = await world.InsertRowsAsync([(keyMin, stampMin), (stampMax, stampMax)]);
            await world.InsertRowsAsync([(stamp, stampMax.AddMicroseconds(1)), (keyMin.AddMicroseconds(-1), stamp)]);
            await world.AddWriterGapAsync("LogRecords2", "LogRecordProcessor2", "ADAPTER-9", stamp, unannounced);
            Assert.Equal([("writer gap awaiting repair", DateTime.MinValue)], await world.ReadRetirementHoldsAsync("LogRecords2"));

            // The next cycle's start registers its repair, ended at once, and the writer gap's hold passes to it. It waits:
            // its stream has used every id it has.
            Assert.Equal(0, await RunUntilIdleAsync(cycle));
            var registered = Assert.Single(await world.ReadUnfinishedRunsAsync());
            Assert.Equal((RunReasons.WriterGap, RunState.Registered, 0L, (DateTime?)stampMin, (DateTime?)stampMax, (DateTime?)keyMin, (DateTime?)keyMax), (registered.Reason, registered.State, registered.PositionTag, registered.StampMin, registered.StampMax, registered.KeyMin, registered.KeyMax));
            Assert.Equal([("repair in progress", keyMin)], await world.ReadRetirementHoldsAsync("LogRecords2"));

            // Its stream's next batch releases it, at the batch's id, in the cycle that consumes the batch; a crash after
            // that cycle's announcement leaves the tag to the finished cycle's record.
            world.AddBatch(1, Utc(2026, 10, 11), stamp.AddDays(-5));
            await world.SeedAsync();
            var next = world.EntryIds[^1];
            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, LogRecordsAlone).RunAsync(Token))).Point);
                var announced = Assert.Single(await world.ReadUnfinishedRunsAsync());
                Assert.Equal((RunState.Registered, 0L), (announced.State, announced.PositionTag));
                cycle = world.Start(new TestCycleFaults(), LogRecordsAlone);
            }
            Assert.Equal(crashAt == "none" ? 1 : 0, await RunUntilIdleAsync(cycle));

            var done = Assert.Single(await world.ReadRunsAsync(), run => run.TableName == "LogRecords2");
            Assert.Equal((RunState.Done, 2L, true, next, RunReasons.WriterGap), (done.State, done.RecordsWritten, done.Completed, done.PositionTag, done.Reason));
            var marker = (await world.ReadMarkerAsync()).Content.Runs["LogRecords2"];
            Assert.Equal((next, next), (marker.MaxTag, marker.MaxTagFingerprint.Id));

            // The rows within its keys and stamps, once, at its tag, as repairs; beside the stream's copies of the batches.
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position}, {PublisherColumns.Kind} FROM read_parquet({{0}}) ORDER BY id").Select(row => ((long)row[0], (long)row[1], (string)row[2])).ToList();
            Assert.Equal([(world.RowIds[0], world.EntryIds[0], "stream"), (world.RowIds[1], world.EntryIds[0], "stream"), (read[0], next, "repair"), (read[1], next, "repair"), (world.RowIds[^1], next, "stream")], rows);

            // The gap, once: no positions or count, the repair's keys, and its details.
            var gap = Assert.Single(world.Query(OutputNames.PublicationLogFolder, "SELECT table_name, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), reason, detail FROM read_parquet({0}) WHERE event = 'gap'"));
            Assert.Equal(("LogRecords2", (object)null, (object)null, (object)null, EpochMicros(keyMin), EpochMicros(keyMax), RunEvents.WriterGapReason), ((string)gap[0], gap[1], gap[2], gap[3], (long)gap[4], (long)gap[5], (string)gap[6]));
            using var detail = JsonDocument.Parse((string)gap[7]);
            Assert.Equal(("LogRecordProcessor2", "ADAPTER-9", WriterGapDetail.FromRow, WriterGapDetail.EndedByRow, 2), (detail.RootElement.GetProperty("service").GetString(), detail.RootElement.GetProperty("machine").GetString(), detail.RootElement.GetProperty("found").GetString(), detail.RootElement.GetProperty("ended_by").GetString(), detail.RootElement.GetProperty("lookback_days").GetInt32()));

            // Done, it holds nothing.
            Assert.Empty(await world.ReadRetirementHoldsAsync("LogRecords2"));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AWriterStatusSilentForMoreThanSevenDays_IsDeletedAtTheNextCyclesStart_ButItsServicesLastAnnouncer(string provider)
        {
            // As the publisher's own role or user, which may delete writer statuses and nothing more on them.
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(2, Utc(2026, 10, 10), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            var cycle = world.Start(new TestCycleFaults(), LogRecordsAlone);
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // Two stopped copies of a service, both silent for more than seven days: the later heartbeat is the
            // service's last announcer, and stays.
            await world.AddStoppedWriterStatusAsync("UserProcessor2", "ADAPTER-7", TimeSpan.FromDays(9));
            await world.AddStoppedWriterStatusAsync("UserProcessor2", "ADAPTER-8", TimeSpan.FromDays(8));

            Assert.Equal(0, await RunUntilIdleAsync(cycle));
            Assert.Equal(0, await world.CountAsync("WriterStatus", $"{AdapterTablesDatabaseSupport.Quote(provider, "MachineName")} = 'ADAPTER-7'"));
            Assert.Equal(1, await world.CountAsync("WriterStatus", $"{AdapterTablesDatabaseSupport.Quote(provider, "MachineName")} = 'ADAPTER-8'"));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ASwitchedOffTablesPurgeSummary_IsDeletedAtTheNextCyclesStart_ItsLowestKeyKept_AndItsHoldGone(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(2, Utc(2026, 10, 10), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            var cycle = world.Start(new TestCycleFaults(), LogRecordsAlone);
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // The safety net purged batches of StatusData2, switched off, which hold its retirement from their lowest key.
            var stamp = ReadPlanScenario.Stamp;
            await world.AddPurgeSummaryAsync("StatusData2", "StatusDataProcessor2", 1001, 1002, stamp, stamp.AddMinutes(5), Utc(2026, 9, 1), Utc(2026, 9, 2), null);
            Assert.Equal([("purged batches awaiting repair", Utc(2026, 9, 1))], await world.ReadRetirementHoldsAsync("StatusData2"));

            // The next cycle's start deletes it, with no repair, and keeps its lowest key for the table's export.
            Assert.Equal(0, await RunUntilIdleAsync(cycle));
            Assert.Equal(0, await world.CountPurgeSummariesAsync("StatusData2"));
            Assert.Equal(Utc(2026, 9, 1), await world.ReadSkippedKeyAsync("StatusData2"));
            Assert.Empty(await world.ReadRetirementHoldsAsync("StatusData2"));
            Assert.Empty(await world.ReadUnfinishedRunsAsync());
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ASwitchedOffTablesWriterGap_IsDeletedAtTheNextCyclesStart_WhereItsRepairWouldHaveStartedKept_AndItsHoldGone(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(2, Utc(2026, 10, 10), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            var cycle = world.Start(new TestCycleFaults(), LogRecordsAlone);
            Assert.Equal(1, await RunUntilIdleAsync(cycle));

            // A copy restarting with the switch on records a writer gap of StatusData2, switched off, which holds the
            // table's retirement whole.
            var stamp = ReadPlanScenario.Stamp;
            await world.AddWriterGapAsync("StatusData2", "StatusDataProcessor2", "ADAPTER-9", stamp, stamp.AddHours(1));
            Assert.Equal([("writer gap awaiting repair", DateTime.MinValue)], await world.ReadRetirementHoldsAsync("StatusData2"));

            // The next cycle's start deletes it, with no repair, and keeps the key its repair's would have started at.
            Assert.Equal(0, await RunUntilIdleAsync(cycle));
            Assert.Equal(0, await world.CountAsync("WriterGap", provider == "SQLServer" ? "[TableName] = 'StatusData2'" : "\"TableName\" = 'StatusData2'"));
            Assert.Equal(stamp - WriterGaps.StampMargin - TimeSpan.FromDays(2), await world.ReadSkippedKeyAsync("StatusData2"));
            Assert.Empty(await world.ReadRetirementHoldsAsync("StatusData2"));
            Assert.Empty(await world.ReadUnfinishedRunsAsync());
        }

        public static TheoryData<string, string> SwitchesOn
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var crashAt in new[] { "none", nameof(FaultPoint.RunsReserved), nameof(FaultPoint.TablesSwitched) })
                    {
                        data.Add(provider, crashAt);
                    }
                }
                return data;
            }
        }

        // Every table switched off.
        static readonly IReadOnlyDictionary<string, string> NothingOn = TableDeclarations.All.ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", _ => "false");

        [Theory]
        [MemberData(nameof(SwitchesOn))]
        public async Task ATableSwitchedBackOn_IsExportedFromTheLowestKeyItSkipped_EvenWhenTheStartCrashedAfterTheSwapOrTheSwitch(string provider, string crashAt)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            // LogRecords2 switched off: its batches consumed unread, their lowest key kept. A row from before the stream,
            // keyed earlier, stays out of the export it gets.
            world.AddBatch(2, Utc(2026, 10, 10), ReadPlanScenario.Stamp);
            world.AddBatch(3, Utc(2026, 9, 20), ReadPlanScenario.Stamp.AddSeconds(1));
            await world.SeedAsync();
            var skipped = world.RowIds.ToList();
            await world.InsertRowsAsync(Utc(2026, 8, 5, 10));
            await RunUntilIdleAsync(world.Start(new TestCycleFaults(), NothingOn));
            Assert.Equal(Utc(2026, 9, 20), await world.ReadSkippedKeyAsync("LogRecords2"));
            Assert.Contains(("LogRecords2", false), await world.ReadPublishedSwitchesAsync());
            Assert.Empty(world.PublishedPaths("LogRecords2"));

            // Switched back on under None: an export from that key, its number reserved in the marker, then its insert, the
            // key cleared and the row enabled in one transaction. A crash after the swap leaves its number unused, and the
            // next start switches the table again under the next; one after the switch leaves the run to the next start.
            var reserved = 0;
            if (crashAt != "none")
            {
                var point = Enum.Parse<FaultPoint>(crashAt);
                Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => world.Start(new TestCycleFaults { CrashAt = point }, LogRecordsAlone).RunAsync(Token))).Point);
                reserved = (await world.ReadMarkerAsync()).Content.Runs["LogRecords2"].LastRunNumber;
            }
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(new TestCycleFaults(), LogRecordsAlone)));

            var run = Assert.Single(await world.ReadRunsAsync());
            var tag = world.EntryIds[^1];
            Assert.Equal(("LogRecords2", RunState.Done, 5L, true, tag, RunReasons.SwitchedOn), (run.TableName, run.State, run.RecordsWritten, run.Completed, run.PositionTag, run.Reason));
            Assert.Equal((await world.ReadMarkerAsync()).Content.Runs["LogRecords2"].LastRunNumber, run.RunNumber);
            if (crashAt != "none")
            {
                Assert.Equal(crashAt == nameof(FaultPoint.RunsReserved) ? reserved + 1 : reserved, run.RunNumber);
            }
            var rows = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position}, {PublisherColumns.Kind} FROM read_parquet({{0}}) ORDER BY id").Select(row => ((long)row[0], (long)row[1], (string)row[2])).ToList();
            Assert.Equal(skipped.Select(id => (id, tag, "export")), rows);
            Assert.Equal((DateTime?)null, await world.ReadSkippedKeyAsync("LogRecords2"));
            Assert.Contains(("LogRecords2", true), await world.ReadPublishedSwitchesAsync());
            Assert.Empty(await world.ReadRetirementHoldsAsync("LogRecords2"));
        }

        // LogRecords2 alone, and a re-export request of it.
        static IReadOnlyDictionary<string, string> ReexportOfLogRecords(string requestId) => LogRecordsAlone
            .Append(new KeyValuePair<string, string>("PublisherSettings:Reexport:RequestId", requestId))
            .Append(new KeyValuePair<string, string>("PublisherSettings:Reexport:Tables:0", "LogRecords2"))
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AReexportRequest_ExportsItsTableAgain_OnceUnderItsId(string provider)
        {
            await using var world = await PublishDatabaseWorld.CreateAsync(provider, root);
            world.AddBatch(2, Utc(2026, 10, 10), ReadPlanScenario.Stamp);
            await world.SeedAsync();
            // Under None, the stream alone publishes the batch's rows.
            await RunUntilIdleAsync(world.Start(new TestCycleFaults(), LogRecordsAlone));
            Assert.Empty(await world.ReadRunsAsync());
            var tag = world.EntryIds[^1];

            // A new request exports every row again, at the stream's position, once: the same id at the next start does
            // nothing.
            Assert.Equal(1, await RunUntilIdleAsync(world.Start(new TestCycleFaults(), ReexportOfLogRecords("r-1"))));
            Assert.Equal(0, await RunUntilIdleAsync(world.Start(new TestCycleFaults(), ReexportOfLogRecords("r-1"))));

            var run = Assert.Single(await world.ReadRunsAsync());
            Assert.Equal(("LogRecords2", RunState.Done, 2L, tag, RunReasons.Reexport), (run.TableName, run.State, run.RecordsWritten, run.PositionTag, run.Reason));
            var exported = world.Query("LogRecords2", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) WHERE {PublisherColumns.Kind} = 'export' ORDER BY id").Select(row => ((long)row[0], (long)row[1])).ToList();
            Assert.Equal(world.RowIds.Select(id => (id, tag)), exported);
        }
    }
}
