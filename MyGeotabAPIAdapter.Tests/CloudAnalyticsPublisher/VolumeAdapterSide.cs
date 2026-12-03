using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The adapter's side of the volume measurements: batches of three sizes through the adapter's own log record and
    /// status data processors, each status data batch followed by an iteration of its own location service, with the batch
    /// manifest on, off, and on again within each size. Each batch and iteration is a timed block of its own, after an
    /// untimed batch for each start of the adapter's services. Within a block, the statements' own times come from the
    /// engine: on PostgreSQL the server's log of each statement's duration, which only these sessions turn on; on SQL
    /// Server the plan cache's statement statistics, with the lock escalations. While the large batches run, a publisher
    /// read over keys hours away from theirs is timed over and over, then again with no writes.
    /// </summary>
    public sealed partial class VolumeMeasurementDatabaseTests
    {
        const long AdapterSideFirstLogRecordId = 7_790_000_000_000;
        const long AdapterSideFirstStatusDataId = 7_791_000_000_000;

        /// <summary>The adapter's side's diagnostic, written through the diagnostic processor as the adapter writes one.</summary>
        static readonly Guid AdapterSideDiagnosticGuid = new("7720a6e1-5c3d-4b8a-9e0f-1d2c3b4a5e6f");

        // A steady-state poll's batch, a bulk batch and a full feed page: how many of each, and the span of times each
        // covers, the time the volume fleet takes to record its rows (about 55,000 an hour), so a full page takes the
        // locator a real one does.
        static readonly (int Rows, int Batches, TimeSpan Span)[] AdapterSideSizes = [(154, 30, TimeSpan.FromSeconds(10)), (10_000, 3, TimeSpan.FromMinutes(11)), (50_000, 2, TimeSpan.FromMinutes(55))];

        // Run in turn within each size, so whatever drifts over the run shows as a difference between the two with the
        // manifest on.
        static readonly (string Name, bool Manifest)[] AdapterSideConfigurations = [("manifest on", true), ("manifest off", false), ("manifest on again", true)];

        // Each start's untimed batch, which takes the services' first iterations, the location service's first progress
        // count and the status data rows the fill left for it.
        const int WarmUpRows = 154;

        // The location service's progress count, which it starts beside an iteration every five minutes.
        const string ProgressView = "vwStatsForLocationInterpolationProgress";

        // The gap before and after each block, so a PostgreSQL log line, stamped to the second, falls in one block's window.
        static readonly TimeSpan BlockGap = TimeSpan.FromSeconds(2);

        // The publisher's read is timed this long with no writes, after the large batches.
        static readonly TimeSpan QuietReading = TimeSpan.FromSeconds(20);

        // Each statement's duration in the server's log, for these sessions only, without its parameters.
        const string StatementLogging = "-c log_min_duration_statement=0 -c log_parameter_max_length=0";

        // The tables a batch or an iteration writes, whose lock escalations are counted.
        static readonly string[] AdapterSideTables = ["LogRecords2", "StatusData2", "StatusDataLocations2", "EntityMetadata2"];

        /// <summary>
        /// A timed block: one batch through a processor, or one location iteration, with its rows; how long it waited for
        /// the location service's progress count to end, and whether one ran as it ended; on SQL Server, the lock
        /// escalations attempted and made on the tables it writes, and its statements' executions and time.
        /// </summary>
        public sealed record AdapterBlock(string Configuration, string Table, int Size, int Batch, long Rows, DateTime StartUtc, DateTime EndUtc, double Milliseconds, long LockPromotionAttempts, long LockPromotions, IReadOnlyList<StatementDelta> Statements, double ProgressWaitMilliseconds, bool ProgressRunningAtEnd);

        /// <summary>A statement's executions and time within a block, from SQL Server's statement statistics.</summary>
        public sealed record StatementDelta(string Text, long Executions, double Milliseconds);

        /// <summary>
        /// SQL Server's plan-cache entries when the adapter's side started, by the server's clock: each block reads only
        /// the entries run since, and takes an entry's figures at the start when it hasn't run since.
        /// </summary>
        public sealed record StatementBaseline(DateTime Since, IReadOnlyDictionary<string, StatementFigures> Entries);

        /// <summary>A plan-cache entry's statement, its executions and elapsed time, and when it was compiled.</summary>
        public readonly record struct StatementFigures(string Text, long Executions, long ElapsedMicroseconds, DateTime Compiled);

        /// <summary>A timed publisher read of a table beside the adapter's batches, or with none.</summary>
        public sealed record LatencyRead(string Configuration, string Phase, string Table, DateTime StartUtc, double Milliseconds, long Rows, string Error);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Measure_TheAdaptersWrites_AtVolume(string provider)
        {
            var results = await RequireStepAsync("VolumeAdapter", provider);
            var token = TestContext.Current.CancellationToken;
            // Each run's results apart, by its start: a run that failed part way can be followed by another.
            var tag = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            await using var measurer = await VolumeMeasurer.CreateAsync(provider, results, tag);
            using var log = new StreamWriter(Path.Combine(results, $"volume-adapter-{provider}.log"), append: true) { AutoFlush = true };
            void Note(string line)
            {
                log.WriteLine($"{DateTime.UtcNow:O} {line}");
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            using var blocks = new StreamWriter(Path.Combine(results, $"volume-{provider}-adapter-{tag}-blocks.jsonl")) { AutoFlush = true };
            using var reads = new StreamWriter(Path.Combine(results, $"volume-{provider}-adapter-{tag}-reads.jsonl")) { AutoFlush = true };
            var admin = measurer.Admin;

            var t0 = await T0Async(measurer, provider);
            var deviceCount = (int)await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "Devices2")} WHERE {Quote(provider, "id")} BETWEEN @First AND @Last;", new { First = VolumeModel.FirstDeviceId, Last = VolumeModel.DeviceId(VolumeModel.DeviceCount - 1) });
            Assert.InRange(deviceCount, 50, VolumeModel.DeviceCount);
            var devices = Enumerable.Range(0, deviceCount).Select(AdapterSideDevice).ToArray();

            // An earlier run's rows stay: this run's ids follow its highest, and its keys its latest.
            var (lastLogRecord, lastKey) = await admin.QuerySingleAsync<(long?, DateTime?)>($"SELECT MAX({Quote(provider, "id")}), MAX({Quote(provider, "DateTime")}) FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} >= @First;", new { First = AdapterSideFirstLogRecordId }, commandTimeout: 0);
            var lastStatusData = await admin.ExecuteScalarAsync<long?>($"SELECT MAX({Quote(provider, "id")}) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} >= @First;", new { First = AdapterSideFirstStatusDataId }, commandTimeout: 0);
            var firstLogRecord = lastLogRecord + 1 ?? AdapterSideFirstLogRecordId;
            var firstStatusData = lastStatusData + 1 ?? AdapterSideFirstStatusDataId;

            // The batches' times start two hours after the later of T0 and an earlier run's last key, whenever the run
            // starts: the publisher's reads, before T0, are hours from every key they write, and the day either side of
            // each batch, which the location function reads log records in, holds the last day's generated records, as a
            // running adapter's does.
            var later = lastKey is DateTime last && last > t0 ? last : t0;
            var keyTime = new DateTime(later.Ticks - later.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc).AddHours(2);
            Note($"adapter's side, run {tag}: ids from {firstLogRecord} and {firstStatusData}");
            // The publisher's reads timed beside the batches: a log record window an hour before T0, and a location read of
            // E3's steady state, whose table the location service's update writes.
            var probes = new List<ReadStatement>();
            foreach (var (table, from, minutes) in new[] { (TableDeclarations.LogRecords2, t0.AddHours(-1), 1), (TableDeclarations.StatusDataLocations2, t0.AddHours(-7), 10) })
            {
                var stream = GcapStreamCatalog.GetByTableName(table.TableName);
                var probeEntries = await EntriesAsync(measurer, stream, from, from.AddMinutes(minutes), token);
                Assert.NotEmpty(probeEntries);
                var probe = ReadPlanner.Plan(table, stream, StreamGrouper.Group(probeEntries).First().Entries).Statements[0];
                probes.Add(probe);
                Note($"the publisher's read of {table.TableName}: {probe.Shape} over {probe.Keys.From?.Value} to {probe.Keys.To?.Value}");
            }
            Note($"adapter's side: {deviceCount} devices, keys from {keyTime:O}");

            var logFiles = new List<string>();
            var dataDirectory = provider == "SQLServer" ? null : await admin.ExecuteScalarAsync<string>("SHOW data_directory;");
            if (provider != "SQLServer")
            {
                logFiles.Add(await admin.ExecuteScalarAsync<string>("SELECT pg_current_logfile();"));
            }
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider, postgreSqlOptions: StatementLogging, timeoutSeconds: 600);
            StatementBaseline baseline = null;
            if (provider == "SQLServer")
            {
                var since = await admin.ExecuteScalarAsync<DateTime>("SELECT GETDATE();");
                baseline = new StatementBaseline(since, await StatementStatisticsAsync(admin, DateTime.MinValue));
            }
            var runStart = DateTime.UtcNow;
            // Each feed's versions rise across runs too: a tracking row keeps the last.
            long version = 1_000 + (firstLogRecord - AdapterSideFirstLogRecordId);
            var nextLogRecord = firstLogRecord;
            var nextStatusData = firstStatusData;
            long fed = 0;
            var firstHost = true;

            // The next batch's rows, size of them over span from the next key time, on the devices in turn.
            (List<LogRecord> LogRecords, List<StatusData> StatusData) NextBatch(int size, TimeSpan span)
            {
                var logRecords = new List<LogRecord>(size);
                var statusData = new List<StatusData>(size);
                for (var n = 0; n < size; n++)
                {
                    var device = devices[(int)((fed + n) % deviceCount)];
                    var at = keyTime.AddMilliseconds(Math.Floor(span.TotalMilliseconds * n / size));
                    logRecords.Add(new LogRecord { Id = Id.Create(nextLogRecord++), Device = device, DateTime = at, Latitude = 43.6 + n % 1000 / 10000.0, Longitude = -79.4 - n % 1000 / 10000.0, Speed = n % 120 });
                    // A moment before its device's log record, which is its lead, so the location service takes it at once.
                    statusData.Add(new StatusData { Id = Id.Create(nextStatusData++), Device = device, Diagnostic = new DataDiagnostic { Id = Id.Create(AdapterSideDiagnosticGuid) }, DateTime = at.AddMilliseconds(-1), Data = n });
                }
                fed += size;
                keyTime += span;
                version++;
                return (logRecords, statusData);
            }

            foreach (var (size, batches, span) in AdapterSideSizes)
            {
                foreach (var (configuration, manifest) in AdapterSideConfigurations)
                {
                    var host = AdapterServiceHost.Create(connectionInfo, AdapterSideSettings(provider, manifest));
                    host.StepTimeout = TimeSpan.FromMinutes(10);
                    try
                    {
                        await host.StartAdapterAsync();
                        if (firstHost)
                        {
                            host.Cacher<Diagnostic>().Stage([AdapterSideDiagnostic]);
                            await host.Service<DiagnosticProcessor2>().StepAsync();
                            firstHost = false;
                        }
                        // Untimed: the start's batch, then location iterations until no row is left unprocessed, then the
                        // progress count the first of them started.
                        var (warmLogRecords, warmStatusData) = NextBatch(WarmUpRows, AdapterSideSizes[0].Span);
                        host.Feeder<LogRecord>().Enqueue(warmLogRecords, version);
                        await host.Service<LogRecordProcessor2>().StepAsync();
                        host.Feeder<StatusData>().Enqueue(warmStatusData, version);
                        await host.Service<StatusDataProcessor2>().StepAsync();
                        var iterations = 0;
                        long unprocessed;
                        while ((unprocessed = await UnprocessedLocationsAsync(admin, provider)) > 0 && iterations < 10)
                        {
                            await host.Service<StatusDataLocationService2>().StepAsync();
                            iterations++;
                        }
                        await WaitForProgressCountAsync(admin, provider, token);
                        Note($"{configuration}, {size}-row batches: the adapter's services started; {iterations} location iteration(s) before the timed batches, {unprocessed} row(s) left unprocessed");

                        using var during = new CancellationTokenSource();
                        var reading = size >= 10_000 ? ReadLoopAsync(measurer, probes, configuration, $"beside {size}-row batches", reads, during.Token, null) : Task.CompletedTask;
                        for (var batch = 0; batch < batches; batch++)
                        {
                            var (logRecords, statusData) = NextBatch(size, span);
                            await blocks.WriteLineAsync(JsonSerializer.Serialize(await BlockAsync(admin, provider, baseline, configuration, "LogRecords2", size, batch, size, async () =>
                            {
                                host.Feeder<LogRecord>().Enqueue(logRecords, version);
                                await host.Service<LogRecordProcessor2>().StepAsync();
                            }, token)));
                            await blocks.WriteLineAsync(JsonSerializer.Serialize(await BlockAsync(admin, provider, baseline, configuration, "StatusData2", size, batch, size, async () =>
                            {
                                host.Feeder<StatusData>().Enqueue(statusData, version);
                                await host.Service<StatusDataProcessor2>().StepAsync();
                            }, token)));
                            var processed = await ProcessedAdapterSideLocationsAsync(admin, provider, firstStatusData);
                            var iteration = await BlockAsync(admin, provider, baseline, configuration, "StatusDataLocations2", size, batch, 0, () => host.Service<StatusDataLocationService2>().StepAsync(), token);
                            await blocks.WriteLineAsync(JsonSerializer.Serialize(iteration with { Rows = await ProcessedAdapterSideLocationsAsync(admin, provider, firstStatusData) - processed }));
                        }
                        await during.CancelAsync();
                        await reading;
                        if (size >= 10_000)
                        {
                            await ReadLoopAsync(measurer, probes, configuration, $"quiet after {size}-row batches", reads, CancellationToken.None, QuietReading);
                        }
                        Note($"{configuration}: {batches} batches of {size} rows");
                        await host.StopCleanlyAsync();
                    }
                    finally
                    {
                        await host.DisposeAsync();
                    }
                }
            }
            var runEnd = DateTime.UtcNow;

            // Every row fed landed, and every status data row's location was processed.
            Assert.Equal(fed, await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} >= @First;", new { First = firstLogRecord }, commandTimeout: 0));
            Assert.Equal(fed, await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} >= @First;", new { First = firstStatusData }, commandTimeout: 0));
            Assert.Equal(fed, await ProcessedAdapterSideLocationsAsync(admin, provider, firstStatusData));
            Note($"adapter's side: {fed:N0} rows a table in {(runEnd - runStart).TotalMinutes:F1} min");

            if (provider != "SQLServer")
            {
                logFiles.Add(await admin.ExecuteScalarAsync<string>("SELECT pg_current_logfile();"));
                var lines = new List<string>();
                foreach (var file in logFiles.Distinct(StringComparer.Ordinal))
                {
                    lines.AddRange(await DurationLinesAsync(Path.IsPathRooted(file) ? file : Path.Combine(dataDirectory, file), runStart.AddSeconds(-1), runEnd.AddSeconds(1), token));
                }
                await File.WriteAllLinesAsync(Path.Combine(results, $"volume-{provider}-adapter-{tag}-statements.log"), lines, token);
                Note($"{lines.Count} statement durations from the server's log");
            }
        }

        static IReadOnlyDictionary<string, string> AdapterSideSettings(string provider, bool manifest) => new Dictionary<string, string>
        {
            ["DatabaseSettings:DatabaseProviderType"] = provider,
            ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = manifest ? "true" : "false",
            ["AppSettings:Feeds:LogRecord:EnableLogRecordFeed"] = "true",
            ["AppSettings:Feeds:StatusData:EnableStatusDataFeed"] = "true",
            ["AppSettings:DataEnhancementServices:StatusData:EnableStatusDataLocationService"] = "true",
            // Its minimum: the service sleeps this long after an iteration that found nothing.
            ["AppSettings:DataEnhancementServices:StatusData:StatusDataLocationServiceExecutionIntervalSeconds"] = "2",
        };

        static Geotab.Checkmate.ObjectModel.Device AdapterSideDevice(int device)
        {
            var geotabDevice = Geotab.Checkmate.ObjectModel.Device.FromSerialNumber($"G97720{device:D6}");
            geotabDevice.Id = Id.Create(VolumeModel.DeviceId(device));
            return geotabDevice;
        }

        static Diagnostic AdapterSideDiagnostic => new DataDiagnostic
        {
            Id = Id.Create(AdapterSideDiagnosticGuid),
            Name = "Volume adapter side",
            Code = 7720,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(new Guid("7720a6e1-0000-0000-0002-000000000002")), "volume unit"),
            Controller = NoController.Value,
        };

        // One timed block, between gaps, once no progress count runs; on SQL Server with its lock escalations and
        // statements, from counters read before and after it.
        static async Task<AdapterBlock> BlockAsync(DbConnection admin, string provider, StatementBaseline baseline, string configuration, string table, int size, int batch, long rows, Func<Task> run, CancellationToken token)
        {
            var waited = await WaitForProgressCountAsync(admin, provider, token);
            await Task.Delay(BlockGap, token);
            var promotionsBefore = provider == "SQLServer" ? await LockPromotionsAsync(admin) : default;
            var statementsBefore = provider == "SQLServer" ? await StatementStatisticsAsync(admin, baseline.Since) : null;
            var start = DateTime.UtcNow;
            var clock = Stopwatch.StartNew();
            await run();
            clock.Stop();
            var end = DateTime.UtcNow;
            var progressRunning = await ProgressCountsRunningAsync(admin, provider) > 0;
            long attempts = 0;
            long promotions = 0;
            var statements = new List<StatementDelta>();
            if (provider == "SQLServer")
            {
                var promotionsAfter = await LockPromotionsAsync(admin);
                attempts = promotionsAfter.Attempts - promotionsBefore.Attempts;
                promotions = promotionsAfter.Promotions - promotionsBefore.Promotions;
                // Entry by entry, then summed by statement: a text can have several entries, one a session for a
                // statement on a temporary table, each with its own history. An entry not run since the start yet was
                // counted once, at the start. One new in the block, or compiled anew there, as a statement on a temporary
                // table is at each call, started its figures there: they are all the block's, though not what it ran
                // before the compile. Any other's are what it ran since the block began.
                var byText = new Dictionary<string, (long Executions, long Microseconds)>(StringComparer.Ordinal);
                foreach (var (entry, after) in await StatementStatisticsAsync(admin, baseline.Since))
                {
                    var known = statementsBefore.TryGetValue(entry, out var before) || baseline.Entries.TryGetValue(entry, out before);
                    var (executions, microseconds) = known && after.Compiled <= before.Compiled
                        ? (after.Executions - before.Executions, after.ElapsedMicroseconds - before.ElapsedMicroseconds)
                        : (after.Executions, after.ElapsedMicroseconds);
                    if (executions > 0)
                    {
                        var sum = byText.GetValueOrDefault(after.Text);
                        byText[after.Text] = (sum.Executions + executions, sum.Microseconds + microseconds);
                    }
                }
                statements.AddRange(byText.Select(pair => new StatementDelta(pair.Key, pair.Value.Executions, pair.Value.Microseconds / 1000.0)));
            }
            await Task.Delay(BlockGap, token);
            return new AdapterBlock(configuration, table, size, batch, rows, start, end, clock.Elapsed.TotalMilliseconds, attempts, promotions, statements, waited.TotalMilliseconds, progressRunning);
        }

        // Waits, up to ten minutes, until no request reads the location service's progress view: a count of both location
        // tables that would land in whichever block it overlapped. Returns the time waited.
        static async Task<TimeSpan> WaitForProgressCountAsync(DbConnection admin, string provider, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            while (await ProgressCountsRunningAsync(admin, provider) > 0 && clock.Elapsed < TimeSpan.FromMinutes(10))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            }
            return clock.Elapsed;
        }

        // The requests on this database, other than this one, reading the progress view now.
        static Task<long> ProgressCountsRunningAsync(DbConnection admin, string provider) => admin.ExecuteScalarAsync<long>(provider == "SQLServer"
            ? "SELECT COUNT_BIG(*) FROM sys.dm_exec_requests AS r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID AND t.text LIKE @Pattern;"
            : "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'active' AND query LIKE @Pattern;",
            new { Pattern = $"%{ProgressView}%" });

        // The location rows not yet processed, through the index the location service selects them by.
        static Task<long> UnprocessedLocationsAsync(DbConnection admin, string provider) => admin.ExecuteScalarAsync<long>(
            $"SELECT COUNT(*) FROM {TableName(provider, "StatusDataLocations2")} WHERE {Quote(provider, "LongLatProcessed")} = {(provider == "SQLServer" ? "0" : "false")};", commandTimeout: 0);

        // SQL Server's lock escalations, attempted and made, on the tables the adapter's side writes.
        static Task<(long Attempts, long Promotions)> LockPromotionsAsync(DbConnection admin) => admin.QuerySingleAsync<(long, long)>(
            "SELECT COALESCE(SUM(index_lock_promotion_attempt_count), 0), COALESCE(SUM(index_lock_promotion_count), 0) FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) WHERE object_id IN (" +
            string.Join(", ", AdapterSideTables.Select(table => $"OBJECT_ID(N'[dbo].[{table}]')")) + ");");

        // SQL Server's plan-cache entries compiled in this database and run since since (the server's clock), each by its
        // plan and offsets: its statement's label, executions, elapsed time and compile time; and each procedure's plan,
        // as "procedure <name>". A procedure's own statements come as "in <name>: <text>", for the record only: one that
        // recompiles as its temporary tables grow restarts its figures, while the procedure's last. The database is the
        // plan's attribute: a parameterised statement's text carries none, and another database may run the same text.
        static async Task<Dictionary<string, StatementFigures>> StatementStatisticsAsync(DbConnection admin, DateTime since)
        {
            var rows = await admin.QueryAsync<(string Entry, string ObjectName, string Text, long Executions, long Elapsed, DateTime Compiled)>(
                "DECLARE @recent TABLE (plan_handle varbinary(64), start_offset int, end_offset int, object_name nvarchar(128), t nvarchar(4000), execution_count bigint, total_elapsed_time bigint, creation_time datetime); " +
                "INSERT INTO @recent SELECT qs.plan_handle, qs.statement_start_offset, qs.statement_end_offset, OBJECT_NAME(st.objectid, st.dbid), LEFT(SUBSTRING(st.text, qs.statement_start_offset / 2 + 1, (CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END - qs.statement_start_offset) / 2 + 1), 4000), qs.execution_count, qs.total_elapsed_time, qs.creation_time " +
                "FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st WHERE qs.last_execution_time >= @Since; " +
                "SELECT CONCAT(CONVERT(varchar(130), r.plan_handle, 1), ':', r.start_offset, ':', r.end_offset), r.object_name, r.t, r.execution_count, r.total_elapsed_time, r.creation_time FROM @recent AS r " +
                "CROSS APPLY sys.dm_exec_plan_attributes(r.plan_handle) AS pa WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID() " +
                "UNION ALL SELECT CONCAT('procedure:', ps.object_id, ':', CONVERT(varchar(130), ps.plan_handle, 1)), NULL, N'procedure ' + OBJECT_NAME(ps.object_id, ps.database_id), ps.execution_count, ps.total_elapsed_time, ps.cached_time " +
                "FROM sys.dm_exec_procedure_stats AS ps WHERE ps.database_id = DB_ID() AND ps.last_execution_time >= @Since;",
                VolumeGenerator.WithTimes(null, ("Since", since)), commandTimeout: 0);
            var statistics = new Dictionary<string, StatementFigures>(StringComparer.Ordinal);
            foreach (var (entry, objectName, text, executions, elapsed, compiled) in rows)
            {
                var figures = new StatementFigures(StatementLabel(objectName, text), executions, elapsed, compiled);
                // An entry is one row; were one listed twice, its rows are summed.
                statistics[entry] = statistics.TryGetValue(entry, out var listed)
                    ? figures with { Executions = listed.Executions + executions, ElapsedMicroseconds = listed.ElapsedMicroseconds + elapsed, Compiled = listed.Compiled > compiled ? listed.Compiled : compiled }
                    : figures;
            }
            return statistics;
        }

        // The temporary table the adapter's SQL Server bulk update stages its rows in, followed by the table it updates.
        const string BulkUpdateStaging = "#_MyGeotabAPIAdapter_BulkUpdate_";

        // A statement's label: its procedure, then what its whole text shows it is where its first 160 characters may
        // not, then those characters. The measurer's own snapshot statements read the server's views or its table
        // variable. The bulk update names its table only past its column list; its staging statements, SqlBulkCopy's
        // metadata reads of the temporary table among them, name the temporary table. SqlBulkCopy's other metadata reads,
        // each a statement of its own, read sys.all_columns or select a table's columns with no condition.
        static string StatementLabel(string objectName, string text)
        {
            text ??= "";
            var label = new StringBuilder();
            if (objectName != null)
            {
                label.Append("in ").Append(objectName).Append(": ");
            }
            var staging = text.IndexOf(BulkUpdateStaging, StringComparison.Ordinal);
            if (text.Contains("@recent", StringComparison.Ordinal) || text.Contains("dm_exec_", StringComparison.Ordinal) || text.Contains("dm_db_index_operational_stats", StringComparison.Ordinal))
            {
                label.Append("measurer: ");
            }
            else if (staging >= 0)
            {
                var rest = text.AsSpan(staging + BulkUpdateStaging.Length);
                var end = rest.IndexOfAny(']', ' ');
                var updated = (end >= 0 ? rest[..end] : rest).ToString();
                label.Append(text.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ? "bulk update of " : "bulk update staging of ").Append(updated).Append(": ");
            }
            else if (text.Contains("all_columns", StringComparison.OrdinalIgnoreCase) || (text.TrimStart().StartsWith("SELECT [", StringComparison.OrdinalIgnoreCase) && !text.Contains(" WHERE ", StringComparison.OrdinalIgnoreCase)))
            {
                label.Append("bulk copy metadata: ");
            }
            return label.Append(text.Length > 160 ? text[..160] : text).ToString();
        }

        static Task<long> ProcessedAdapterSideLocationsAsync(DbConnection admin, string provider, long first) => admin.ExecuteScalarAsync<long>(
            $"SELECT COUNT(*) FROM {TableName(provider, "StatusDataLocations2")} WHERE {Quote(provider, "id")} >= @First AND {Quote(provider, "LongLatProcessed")} = {(provider == "SQLServer" ? "1" : "true")};",
            new { First = first }, commandTimeout: 0);

        // The publisher's reads, timed in turn again and again until stop, or for duration.
        static async Task ReadLoopAsync(VolumeMeasurer measurer, IReadOnlyList<ReadStatement> probes, string configuration, string phase, StreamWriter reads, CancellationToken stop, TimeSpan? duration)
        {
            var until = duration is TimeSpan span ? DateTime.UtcNow + span : DateTime.MaxValue;
            for (var turn = 0; stop.IsCancellationRequested == false && DateTime.UtcNow < until; turn++)
            {
                var probe = probes[turn % probes.Count];
                var start = DateTime.UtcNow;
                LatencyRead read;
                try
                {
                    var (milliseconds, rows) = await measurer.TimeReadAsync(probe, CancellationToken.None);
                    read = new LatencyRead(configuration, phase, probe.Table.TableName, start, milliseconds, rows, null);
                }
                catch (Exception exception)
                {
                    read = new LatencyRead(configuration, phase, probe.Table.TableName, start, (DateTime.UtcNow - start).TotalMilliseconds, 0, exception.GetType().Name + ": " + exception.Message);
                }
                await reads.WriteLineAsync(JsonSerializer.Serialize(read));
                await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            }
        }

        // The server log's statement durations from from to to: each entry's first line, which names its statement.
        static async Task<List<string>> DurationLinesAsync(string path, DateTime from, DateTime to, CancellationToken token)
        {
            var lines = new List<string>();
            // The server keeps the file open for writing.
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            while (await reader.ReadLineAsync(token) is string line)
            {
                if (line.Length > 24 && line.AsSpan(19, 5).SequenceEqual(" UTC ") && line.Contains(" LOG:  duration: ", StringComparison.Ordinal)
                    && DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                    && at >= from && at <= to)
                {
                    lines.Add(line);
                }
            }
            return lines;
        }
    }
}
