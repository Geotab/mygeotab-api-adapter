using Dapper;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Fills a volume database from the <see cref="VolumeModel"/>: the devices and diagnostics; each feed's rows a day at
    /// a time through <see cref="VolumeBulkLoader"/>, with their location rows; the last day's batches' manifest entries
    /// through the adapter's own locator chooser, entry factory and manifest writer, each entry's RecordCreationTimeUtc
    /// set to its batch's commit; the last day's locations updated by the location services' iterations, insert then
    /// update as the adapter does; the status data location backlog taken by the adapter's own batch function; then the
    /// engine's statistics. It refuses a database that already holds the model's devices.
    /// </summary>
    static partial class VolumeGenerator
    {
        /// <summary>The first of the model's three diagnostics: two for status data in turn, one for faults.</summary>
        public const long FirstDiagnosticId = 7_720_000_300_001;

        /// <summary>The span before T0 whose batches have manifest entries and whose locations are updated as they go.</summary>
        public static readonly TimeSpan LastDay = TimeSpan.FromHours(24);

        /// <summary>When the status data location service stops, before T0 (episode E4).</summary>
        public static readonly TimeSpan LocationsStoppedBefore = TimeSpan.FromHours(6);

        /// <summary>When it restarts, before T0, and begins the backlog.</summary>
        public static readonly TimeSpan LocationsRestartedBefore = TimeSpan.FromMinutes(30);

        /// <summary>How long a backlog batch of the batch function takes, so the time between them.</summary>
        public static readonly TimeSpan BacklogBatchEvery = TimeSpan.FromMinutes(2);

        /// <summary>The location services' interval and batch size, their defaults.</summary>
        public static readonly TimeSpan LocationInterval = TimeSpan.FromSeconds(10);

        /// <summary>The location services' batch size, their default.</summary>
        public const int LocationBatchRows = 100_000;

        /// <summary>The time from a batch's rows' creation to its unit of work's commit.</summary>
        public static readonly TimeSpan CommitDelay = TimeSpan.FromMilliseconds(500);

        /// <summary>What a fill wrote, per table, and how long each step took.</summary>
        public sealed record Summary(IReadOnlyDictionary<string, long> Rows, IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> EntriesByLocatorKind, IReadOnlyDictionary<string, int> Intents, IReadOnlyDictionary<string, TimeSpan> Elapsed);

        // A last-day location row, waiting for its service.
        readonly record struct Waiting(long Id, DateTime DateTime, DateTime Created);

        // A row of the adapter's batch function's result, by its column names.
        sealed class BatchFunctionRow
        {
            public long id { get; set; }

            public DateTime StatusDataDateTime { get; set; }
        }

        /// <summary>
        /// Fills the database <paramref name="admin"/> is connected to; <paramref name="note"/> hears each step.
        /// </summary>
        public static async Task<Summary> FillAsync(DbConnection admin, string provider, VolumeModel model, Action<string> note, CancellationToken token)
        {
            var devices = await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {AdapterTablesDatabaseSupport.TableName(provider, "Devices2")} WHERE {Q(provider, "id")} BETWEEN @First AND @Last;", new { First = VolumeModel.FirstDeviceId, Last = VolumeModel.DeviceId(VolumeModel.DeviceCount - 1) });
            Assert.InRange(model.Devices, 50, VolumeModel.DeviceCount);
            Assert.True(devices == 0, "The database already holds the volume model's devices: build a new one to fill it again.");
            var rows = new Dictionary<string, long>(StringComparer.Ordinal);
            var elapsed = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
            var kinds = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
            var intents = new Dictionary<string, int>(StringComparer.Ordinal);

            var clock = Stopwatch.StartNew();
            rows["Devices2"] = await VolumeBulkLoader.LoadAsync(admin, provider, "Devices2", DeviceColumns, Enumerable.Range(0, model.Devices),
                device => [VolumeModel.DeviceId(device), $"bvol{device:X}", "GO9", $"Volume device {device}", 1, model.Start], token);
            await InsertDiagnosticsAsync(admin, provider, model.Start);
            elapsed["Devices2"] = clock.Elapsed;
            note($"devices and diagnostics in {clock.Elapsed.TotalSeconds:F0} s");

            var lastDayFrom = model.T0 - LastDay;
            var waiting = new Dictionary<string, List<Waiting>>(StringComparer.Ordinal) { ["StatusDataLocations2"] = [], ["FaultDataLocations2"] = [] };
            foreach (var feed in VolumeModel.Feeds)
            {
                clock.Restart();
                var stream = GcapStreamCatalog.GetByTableName(feed.TableName);
                var byKind = new Dictionary<string, int>(StringComparer.Ordinal);
                var locationTable = feed == VolumeModel.StatusData ? "StatusDataLocations2" : feed == VolumeModel.FaultData ? "FaultDataLocations2" : null;
                long written = 0;
                long located = 0;
                var day = 0;
                foreach (var batches in model.BatchesByDay(feed))
                {
                    var dayRows = batches.SelectMany(batch => batch.Rows.Select(row => (Batch: batch, Row: row))).ToList();
                    written += await VolumeBulkLoader.LoadAsync(admin, provider, feed.TableName, FeedColumns[feed.TableName], dayRows, item => ValuesOf(feed, item.Batch, item.Row), token);
                    if (locationTable != null)
                    {
                        // A location row per row, with the same id, device and time. Before the last day, processed as
                        // they arrived and long since vacuumed; in it, unprocessed until a service iteration takes them.
                        var locations = new List<object[]>();
                        foreach (var (batch, row) in dayRows)
                        {
                            if (batch.Created < lastDayFrom)
                            {
                                var processedAt = batch.Created.AddSeconds(10 + model.Unit(feed.SeedOffset, row.Device, row.Slot, VolumeModel.Purpose.Other) * 290);
                                locations.Add(LocationOf(row, processed: true, FloorToMicrosecond(processedAt)));
                            }
                            else
                            {
                                locations.Add(LocationOf(row, processed: false, batch.Created));
                                waiting[locationTable].Add(new Waiting(row.Id, row.DateTime, batch.Created));
                            }
                        }
                        located += await VolumeBulkLoader.LoadAsync(admin, provider, locationTable, LocationColumns, locations, values => values, token);
                    }
                    await WriteEntriesAsync(admin, provider, stream, feed, batches.Where(batch => batch.Created >= lastDayFrom).ToList(), byKind, token);
                    note($"{feed.TableName} day {day++}: {written:N0} rows");
                }
                rows[feed.TableName] = written;
                if (locationTable != null)
                {
                    rows[locationTable] = located;
                }
                kinds[feed.TableName] = byKind;
                elapsed[feed.TableName] = clock.Elapsed;
                note($"{feed.TableName}: {written:N0} rows in {clock.Elapsed.TotalMinutes:F1} min; entries {string.Join(", ", byKind.Select(kind => $"{kind.Key} {kind.Value}"))}");
            }

            // The location services through the last day: the status data one stops for E4 and restarts for the backlog;
            // the fault data one runs throughout.
            clock.Restart();
            intents["FaultDataLocations2"] = await ProcessSteadyStateAsync(admin, provider, "FaultDataLocations2", waiting["FaultDataLocations2"], lastDayFrom, model.T0, token);
            intents["StatusDataLocations2"] = await ProcessSteadyStateAsync(admin, provider, "StatusDataLocations2", waiting["StatusDataLocations2"], lastDayFrom, model.T0 - LocationsStoppedBefore, token);
            elapsed["locations"] = clock.Elapsed;
            note($"location iterations: {intents["StatusDataLocations2"]} status data, {intents["FaultDataLocations2"]} fault data, in {clock.Elapsed.TotalMinutes:F1} min");

            clock.Restart();
            var backlog = await ProcessBacklogAsync(admin, provider, model.T0 - LocationsRestartedBefore, model.T0, waiting["StatusDataLocations2"], token);
            intents["StatusDataLocations2 backlog"] = backlog.Batches;
            intents["StatusDataLocations2 after the backlog"] = backlog.Iterations;
            elapsed["backlog"] = clock.Elapsed;
            var unprocessed = await admin.ExecuteScalarAsync<long>(provider == "SQLServer"
                ? "SELECT COUNT_BIG(*) FROM [dbo].[StatusDataLocations2] WHERE [LongLatProcessed] = 0;"
                : "SELECT count(*) FROM public.\"StatusDataLocations2\" WHERE \"LongLatProcessed\" = false;", commandTimeout: 0);
            note($"location backlog: {backlog.Rows:N0} rows in {backlog.Batches} batches of the batch function, then {backlog.Iterations} iterations as they came, in {clock.Elapsed.TotalSeconds:F0} s; {unprocessed:N0} status data rows left unprocessed");
            // No location was processed before its row was written.
            var early = await admin.ExecuteScalarAsync<long>(provider == "SQLServer"
                ? "SELECT COUNT_BIG(*) FROM [dbo].[StatusDataLocations2] AS l INNER JOIN [dbo].[StatusData2] AS s ON s.[id] = l.[id] WHERE l.[LongLatProcessed] = 1 AND l.[RecordLastChangedUtc] < s.[RecordCreationTimeUtc];"
                : "SELECT count(*) FROM public.\"StatusDataLocations2\" AS l INNER JOIN public.\"StatusData2\" AS s ON s.\"id\" = l.\"id\" WHERE l.\"LongLatProcessed\" AND l.\"RecordLastChangedUtc\" < s.\"RecordCreationTimeUtc\";", commandTimeout: 0);
            Assert.True(early == 0, $"{early} status data location(s) were processed before their row was written.");

            clock.Restart();
            foreach (var table in new[] { "Devices2", "LogRecords2", "StatusData2", "FaultData2", "BinaryData2", "AuditLogs2", "StatusDataLocations2", "FaultDataLocations2" })
            {
                await admin.ExecuteAsync(provider == "SQLServer" ? $"UPDATE STATISTICS [dbo].[{table}];" : $"VACUUM (ANALYZE) public.\"{table}\";", commandTimeout: 0);
            }
            await admin.ExecuteAsync(provider == "SQLServer" ? "UPDATE STATISTICS [gcap].[BatchManifest];" : "VACUUM (ANALYZE) gcap.\"BatchManifest\";", commandTimeout: 0);
            elapsed["statistics"] = clock.Elapsed;
            note($"statistics in {clock.Elapsed.TotalMinutes:F1} min");
            return new Summary(rows, kinds, intents, elapsed);
        }

        // The model's diagnostics, the ones its status data and faults refer to.
        static async Task InsertDiagnosticsAsync(DbConnection admin, string provider, DateTime stamp)
        {
            for (var i = 0; i < 3; i++)
            {
                var name = $"bvoldiag{i}";
                await OtherTablesDatabaseSupport.InsertAsync(admin, provider, "Diagnostics2", new Dictionary<string, object>
                {
                    ["id"] = FirstDiagnosticId + i,
                    ["GeotabId"] = name,
                    ["GeotabGUIDString"] = name,
                    ["HasShimId"] = false,
                    ["DiagnosticName"] = $"Volume diagnostic {i}",
                    ["DiagnosticSourceId"] = "volume",
                    ["DiagnosticSourceName"] = "volume",
                    ["DiagnosticUnitOfMeasureId"] = "volume",
                    ["DiagnosticUnitOfMeasureName"] = "volume",
                    ["EntityStatus"] = 1,
                    ["RecordLastChangedUtc"] = stamp,
                });
                await OtherTablesDatabaseSupport.InsertAsync(admin, provider, "DiagnosticIds2", new Dictionary<string, object>
                {
                    ["id"] = FirstDiagnosticId + i,
                    ["GeotabGUIDString"] = name,
                    ["GeotabId"] = name,
                    ["HasShimId"] = false,
                    ["RecordLastChangedUtc"] = stamp,
                });
            }
        }

        // Each batch's entry, as the adapter's processor makes it from the batch's rows, in the batches' order, in one
        // transaction for the day; then each entry's RecordCreationTimeUtc set to its batch's commit.
        static async Task WriteEntriesAsync(DbConnection admin, string provider, GcapStream stream, VolumeModel.Feed feed, IReadOnlyList<VolumeModel.Batch> batches, Dictionary<string, int> byKind, CancellationToken token)
        {
            if (batches.Count == 0)
            {
                return;
            }
            var writer = new GcapManifestWriter();
            await using var transaction = await admin.BeginTransactionAsync(token);
            var after = await HighestEntryIdAsync(admin, transaction, provider);
            foreach (var batch in batches)
            {
                var choice = feed == VolumeModel.BinaryData
                    ? GcapLocatorChooser.ChooseForWindowsOnly(stream, batch.Rows.Select(row => row.DateTime).ToList())
                    : feed == VolumeModel.AuditLogs
                        ? GcapLocatorChooser.ChooseForKeyList(stream, batch.Rows.Select(row => (VolumeModel.UuidOf(row.Id), row.DateTime)).ToList())
                        : GcapLocatorChooser.ChooseForDeviceFeed(stream, batch.Rows.Select(row => (VolumeModel.DeviceId(row.Device), row.DateTime)).ToList());
                var entry = GcapManifestEntry.ForInsertOnlyFeed(stream, batch.Poll, batch.Rows.Count, batch.Created, batch.Created, choice);
                await writer.InsertBatchEntryAsync(admin, transaction, ProviderTypeOf(provider), entry, 30, token);
                var kind = choice.Locator.Kind.ToString();
                byKind[kind] = byKind.GetValueOrDefault(kind) + 1;
            }
            await SetEntryTimesAsync(admin, transaction, provider, after, batches.Select(batch => batch.Created + CommitDelay).ToList(), token);
            await transaction.CommitAsync(token);
        }

        // A location service's iterations from from until until: each takes every row waiting for it (up to its batch
        // size, in feed order), records its intent on its own, then updates the rows. Returns the iterations that took
        // rows.
        static async Task<int> ProcessSteadyStateAsync(DbConnection admin, string provider, string table, List<Waiting> waiting, DateTime from, DateTime until, CancellationToken token)
        {
            var stream = GcapStreamCatalog.GetByTableName(table);
            var queue = waiting.OrderBy(row => row.Created).ThenBy(row => row.Id).ToList();
            var next = 0;
            var iterations = 0;
            for (var at = from; at < until;)
            {
                var start = next;
                while (next < queue.Count && queue[next].Created < at && next - start < LocationBatchRows)
                {
                    next++;
                }
                if (next == start)
                {
                    at += LocationInterval;
                    continue;
                }
                var taken = queue.GetRange(start, next - start);
                var stamp = FloorToMicrosecond(at);
                await WriteIntentAsync(admin, provider, GcapManifestEntry.ForLocationIntent(stream, taken.Count, stamp, taken.Min(row => row.DateTime), taken.Max(row => row.DateTime)), stamp, token);
                await UpdateLocationsAsync(admin, provider, table, taken.Select(row => row.Id).ToList(), taken.Min(row => row.DateTime), taken.Max(row => row.DateTime), stamp, token);
                iterations++;
                // A large batch keeps its iteration busy longer.
                at += taken.Count >= 10_000 ? TimeSpan.FromSeconds(60) : LocationInterval;
            }
            return iterations;
        }

        // The status data location backlog, from restartedAt: the adapter's own batch function takes each batch, with the
        // service's defaults, so the engine's own order decides which rows; then the batch's intent and its update. The
        // last day's rows are all written by then, so before each call the rows not yet created at the batch's time are
        // hidden from the function, marked processed, and given back after: a batch takes only rows that existed when it
        // ran. Once the function finds none, the backlog has caught up, and the service takes the rows that arrive after
        // as in steady state.
        static async Task<(int Batches, long Rows, int Iterations)> ProcessBacklogAsync(DbConnection admin, string provider, DateTime restartedAt, DateTime until, IReadOnlyList<Waiting> waiting, CancellationToken token)
        {
            var stream = GcapStreamCatalog.GetByTableName("StatusDataLocations2");
            var sql = provider == "SQLServer"
                ? "EXEC [dbo].[spStatusData2WithLagLeadLongLatBatch] @MaxDaysPerBatch = @MaxDaysPerBatch, @MaxBatchSize = @MaxBatchSize, @BufferMinutes = @BufferMinutes;"
                : "SELECT \"id\", \"StatusDataDateTime\" FROM public.\"spStatusData2WithLagLeadLongLatBatch\"(@MaxDaysPerBatch::integer, @MaxBatchSize::integer, @BufferMinutes::integer);";
            var batches = 0;
            long total = 0;
            var at = restartedAt;
            while (at < until)
            {
                var notYet = waiting.Where(row => row.Created >= at).Select(row => row.Id).ToList();
                List<BatchFunctionRow> taken;
                try
                {
                    await SetProcessedAsync(admin, provider, notYet, true, token);
                    taken = (await admin.QueryAsync<BatchFunctionRow>(new CommandDefinition(sql, new { MaxDaysPerBatch = 2, MaxBatchSize = LocationBatchRows, BufferMinutes = 1440 }, commandTimeout: 0, cancellationToken: token))).ToList();
                }
                finally
                {
                    // Given back even when cancelled, so none stays hidden.
                    await SetProcessedAsync(admin, provider, notYet, false, CancellationToken.None);
                }
                if (taken.Count == 0)
                {
                    break;
                }
                var stamp = FloorToMicrosecond(at);
                var keyMin = taken.Min(row => row.StatusDataDateTime);
                var keyMax = taken.Max(row => row.StatusDataDateTime);
                await WriteIntentAsync(admin, provider, GcapManifestEntry.ForLocationIntent(stream, taken.Count, stamp, keyMin, keyMax), stamp, token);
                await UpdateLocationsAsync(admin, provider, "StatusDataLocations2", taken.Select(row => row.id).ToList(), keyMin, keyMax, stamp, token);
                batches++;
                total += taken.Count;
                at += BacklogBatchEvery;
            }
            var iterations = await ProcessSteadyStateAsync(admin, provider, "StatusDataLocations2", waiting.Where(row => row.Created >= at).ToList(), at, until, token);
            return (batches, total, iterations);
        }

        // Marks location rows processed or not, so the batch function skips or sees them; nothing else about them changes.
        static async Task SetProcessedAsync(DbConnection admin, string provider, IReadOnlyList<long> ids, bool processed, CancellationToken token)
        {
            foreach (var chunk in ids.Chunk(LocationBatchRows))
            {
                var updated = provider == "SQLServer"
                    ? await admin.ExecuteAsync(new CommandDefinition(
                        $"UPDATE x SET [LongLatProcessed] = {(processed ? 1 : 0)} FROM [dbo].[StatusDataLocations2] AS x INNER JOIN OPENJSON(@Ids) WITH ([id] bigint '$') AS u ON x.[id] = u.[id];",
                        new { Ids = "[" + string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]" }, commandTimeout: 0, cancellationToken: token))
                    : await admin.ExecuteAsync(new CommandDefinition(
                        $"UPDATE public.\"StatusDataLocations2\" SET \"LongLatProcessed\" = {(processed ? "true" : "false")} WHERE \"id\" = ANY(@Ids);",
                        new { Ids = chunk }, commandTimeout: 0, cancellationToken: token));
                Assert.True(updated == chunk.Length, $"StatusDataLocations2: marking {chunk.Length} rows took {updated}.");
            }
        }

        // An intent on its own commit, as the location service records it, its RecordCreationTimeUtc the iteration's.
        static async Task WriteIntentAsync(DbConnection admin, string provider, GcapManifestEntry intent, DateTime at, CancellationToken token)
        {
            await using var transaction = await admin.BeginTransactionAsync(token);
            var after = await HighestEntryIdAsync(admin, transaction, provider);
            await new GcapManifestWriter().InsertBatchEntryAsync(admin, transaction, ProviderTypeOf(provider), intent, 30, token);
            await SetEntryTimesAsync(admin, transaction, provider, after, [at], token);
            await transaction.CommitAsync(token);
        }

        // The location service's update of the rows it took: processed, positioned, stamped with its iteration's time.
        static async Task UpdateLocationsAsync(DbConnection admin, string provider, string table, IReadOnlyList<long> ids, DateTime keyMin, DateTime keyMax, DateTime stamp, CancellationToken token)
        {
            foreach (var chunk in ids.Chunk(LocationBatchRows))
            {
                var times = new[] { ("Stamp", stamp), ("From", keyMin), ("To", keyMax) };
                var updated = provider == "SQLServer"
                    ? await admin.ExecuteAsync(new CommandDefinition(
                        $"UPDATE x SET [LongLatProcessed] = 1, [RecordLastChangedUtc] = @Stamp, [Latitude] = 43 + (x.[id] % 10000) / 1000000.0, [Longitude] = -79 - (x.[id] % 10000) / 1000000.0, [Speed] = 50, [Bearing] = 90, [Direction] = N'E' " +
                        $"FROM [dbo].[{table}] AS x INNER JOIN OPENJSON(@Ids) WITH ([id] bigint '$') AS u ON x.[id] = u.[id] WHERE x.[DateTime] >= @From AND x.[DateTime] <= @To;",
                        WithTimes(new { Ids = "[" + string.Join(",", chunk.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]" }, times), commandTimeout: 0, cancellationToken: token))
                    : await admin.ExecuteAsync(new CommandDefinition(
                        $"UPDATE public.\"{table}\" AS x SET \"LongLatProcessed\" = true, \"RecordLastChangedUtc\" = @Stamp, \"Latitude\" = 43 + (x.\"id\" % 10000) / 1000000.0, \"Longitude\" = -79 - (x.\"id\" % 10000) / 1000000.0, \"Speed\" = 50, \"Bearing\" = 90, \"Direction\" = 'E' " +
                        "WHERE x.\"id\" = ANY(@Ids) AND x.\"DateTime\" >= @From AND x.\"DateTime\" <= @To;",
                        WithTimes(new { Ids = chunk }, times), commandTimeout: 0, cancellationToken: token));
                Assert.True(updated == chunk.Length, $"{table}: the update took {updated} of the {chunk.Length} rows its intent targets.");
            }
        }

        static Task<long> HighestEntryIdAsync(DbConnection admin, DbTransaction transaction, string provider) => admin.ExecuteScalarAsync<long>(
            provider == "SQLServer" ? "SELECT COALESCE(MAX([id]), 0) FROM [gcap].[BatchManifest];" : "SELECT COALESCE(MAX(\"id\"), 0) FROM gcap.\"BatchManifest\";", transaction: transaction);

        // The entries written after id after, in order, take the commit times given, in order.
        static async Task SetEntryTimesAsync(DbConnection admin, DbTransaction transaction, string provider, long after, IReadOnlyList<DateTime> commits, CancellationToken token)
        {
            var ids = (await admin.QueryAsync<long>(new CommandDefinition(provider == "SQLServer" ? "SELECT [id] FROM [gcap].[BatchManifest] WHERE [id] > @After ORDER BY [id];" : "SELECT \"id\" FROM gcap.\"BatchManifest\" WHERE \"id\" > @After ORDER BY \"id\";", new { After = after }, transaction, cancellationToken: token))).ToList();
            Assert.Equal(commits.Count, ids.Count);
            foreach (var chunk in ids.Zip(commits).Chunk(1_000))
            {
                if (provider == "SQLServer")
                {
                    var json = new StringBuilder("[");
                    foreach (var (id, commit) in chunk)
                    {
                        json.Append(json.Length == 1 ? "" : ",").Append(CultureInfo.InvariantCulture, $"{{\"i\":{id},\"t\":\"{commit:yyyy-MM-ddTHH:mm:ss.fffffff}\"}}");
                    }
                    await admin.ExecuteAsync(new CommandDefinition("UPDATE m SET [RecordCreationTimeUtc] = v.[t] FROM [gcap].[BatchManifest] AS m INNER JOIN OPENJSON(@Json) WITH ([i] bigint '$.i', [t] datetime2(7) '$.t') AS v ON m.[id] = v.[i];", new { Json = json.Append(']').ToString() }, transaction, cancellationToken: token));
                }
                else
                {
                    await admin.ExecuteAsync(new CommandDefinition("UPDATE gcap.\"BatchManifest\" AS m SET \"RecordCreationTimeUtc\" = v.t FROM unnest(@Ids::bigint[], @Times::timestamp[]) AS v(id, t) WHERE m.\"id\" = v.id;", new { Ids = chunk.Select(pair => pair.First).ToArray(), Times = chunk.Select(pair => pair.Second).ToArray() }, transaction, cancellationToken: token));
                }
            }
        }

        /// <summary>
        /// <paramref name="values"/>'s parameters with <paramref name="times"/> as datetime2: Dapper binds a DateTime as
        /// SQL Server's datetime, rounding it to a 300th of a second, so a window would miss its own edge rows. Each time
        /// goes as unspecified, as the columns hold UTC without saying so; Npgsql refuses a UTC one for a timestamp.
        /// </summary>
        public static DynamicParameters WithTimes(object values, params (string Name, DateTime Value)[] times)
        {
            var parameters = new DynamicParameters(values);
            foreach (var (name, value) in times)
            {
                parameters.Add(name, DateTime.SpecifyKind(value, DateTimeKind.Unspecified), DbType.DateTime2);
            }
            return parameters;
        }

        static DateTime FloorToMicrosecond(DateTime value) => new(value.Ticks - value.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Unspecified);

        static DataAccessProviderType ProviderTypeOf(string provider) => provider == "SQLServer" ? DataAccessProviderType.SQLServer : DataAccessProviderType.PostgreSQL;

        static string Q(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);
    }
}
