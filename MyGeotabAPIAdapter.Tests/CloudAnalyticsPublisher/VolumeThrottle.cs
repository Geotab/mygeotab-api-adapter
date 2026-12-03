using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The throttle (step <c>Throttle</c>): the adapter's batches timed while the publisher, in process on the real clock,
    /// streams and exports the volume database at each of several <c>MaxRowsPerSecond</c> settings, and with no export.
    /// </summary>
    public sealed partial class VolumeMeasurementDatabaseTests
    {
        const string ThrottleCyclesVariable = "MYGEOTABAPIADAPTER_TEST_THROTTLE_CYCLES";

        // The settings in their order, a block of cycles each: null is the baseline, no export (the export window closed),
        // the rest MaxRowsPerSecond. Interleaved, so the tables' growth over the run leans on none, and the baseline
        // repeated, through to the end: at ten cycles a block, 30 cycles of each rate and 40 of the baseline.
        static readonly int?[] ThrottleBlocks = [null, 10_000, 5_000, 20_000, 10_000, null, 20_000, 5_000, 5_000, 20_000, null, 10_000, null];

        const int ThrottleCyclesPerBlock = 10;

        // A cycle starts this long after the last one started, the default MaxFileDelaySeconds, as the publisher's loop
        // starts them; at once after one stopped at its cap.
        static readonly TimeSpan ThrottleCadence = TimeSpan.FromSeconds(60);

        // A round of the adapter's batches starts this long after the last one started, the feeds' poll; at once when one
        // runs longer.
        static readonly TimeSpan ThrottleRoundEvery = TimeSpan.FromSeconds(10);

        // The tables a re-export reads when every run has finished: the three largest.
        static readonly string[] ThrottleReexportTables = ["LogRecords2", "StatusData2", "StatusDataLocations2"];

        /// <summary>One timed step of the adapter's: a batch through a processor, or a location iteration, with the statements
        /// other databases on the server were running as its round started.</summary>
        public sealed record ThrottleStep(string Setting, int Block, string Service, int Round, DateTime StartUtc, DateTime EndUtc, double Milliseconds, long Rows, long OtherActive);

        /// <summary>One publisher cycle: its outcome, the rows its runs wrote, and the error of one that failed.</summary>
        public sealed record ThrottleCycle(string Setting, int Block, int Cycle, DateTime StartUtc, DateTime EndUtc, double Milliseconds, string Outcome, long RunRows, string Error);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Measure_TheThrottle_BesideTheAdaptersBatches(string provider)
        {
            var results = await RequireStepAsync("Throttle", provider);
            var token = TestContext.Current.CancellationToken;
            var tag = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            // Fewer cycles a block smoke the harness; the measurement takes ten.
            var cyclesPerBlock = int.TryParse(Environment.GetEnvironmentVariable(ThrottleCyclesVariable), out var fewer) ? fewer : ThrottleCyclesPerBlock;
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            // The adapter's rounds probe on a connection of their own, since a connection runs one command at a time and the
            // cycles' loop reads the runs on admin.
            await using var probe = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            // The statements other databases are running, as each round starts: the server is shared, and the summary sets
            // those rounds apart.
            Task<long> OtherActiveAsync() => probe.ExecuteScalarAsync<long>(provider == "SQLServer"
                ? "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id <> DB_ID() AND session_id > 50 AND session_id <> @@SPID;"
                : "SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND datname IS DISTINCT FROM current_database() AND pid <> pg_backend_pid();");
            using var log = new StreamWriter(Path.Combine(results, $"volume-throttle-{provider}.log"), append: true) { AutoFlush = true };
            void Note(string line)
            {
                lock (log)
                {
                    log.WriteLine($"{DateTime.UtcNow:O} {line}");
                }
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            using var steps = new StreamWriter(Path.Combine(results, $"volume-{provider}-throttle-{tag}-steps.jsonl")) { AutoFlush = true };
            using var cycles = new StreamWriter(Path.Combine(results, $"volume-{provider}-throttle-{tag}-cycles.jsonl")) { AutoFlush = true };

            // The adapter's side as V6 has it: its devices, its ids after the last run's, its keys after the later of T0 and
            // the last run's, plus two hours.
            var t0 = await T0Async(admin, provider);
            var deviceCount = (int)await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "Devices2")} WHERE {Quote(provider, "id")} BETWEEN @First AND @Last;", new { First = VolumeModel.FirstDeviceId, Last = VolumeModel.DeviceId(VolumeModel.DeviceCount - 1) });
            Assert.InRange(deviceCount, 50, VolumeModel.DeviceCount);
            var devices = Enumerable.Range(0, deviceCount).Select(AdapterSideDevice).ToArray();
            var (lastLogRecord, lastKey) = await admin.QuerySingleAsync<(long?, DateTime?)>($"SELECT MAX({Quote(provider, "id")}), MAX({Quote(provider, "DateTime")}) FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} >= @First;", new { First = AdapterSideFirstLogRecordId }, commandTimeout: 0);
            var lastStatusData = await admin.ExecuteScalarAsync<long?>($"SELECT MAX({Quote(provider, "id")}) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} >= @First;", new { First = AdapterSideFirstStatusDataId }, commandTimeout: 0);
            var firstLogRecord = lastLogRecord + 1 ?? AdapterSideFirstLogRecordId;
            var firstStatusData = lastStatusData + 1 ?? AdapterSideFirstStatusDataId;
            var later = lastKey is DateTime last && last > t0 ? last : t0;
            var keyTime = new DateTime(later.Ticks - later.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc).AddHours(2);
            long version = 100_000 + (firstLogRecord - AdapterSideFirstLogRecordId);
            var nextLogRecord = firstLogRecord;
            var nextStatusData = firstStatusData;
            long fed = 0;
            var batchSize = AdapterSideSizes[0].Rows;
            var batchSpan = AdapterSideSizes[0].Span;
            (List<LogRecord> LogRecords, List<StatusData> StatusData) NextBatch()
            {
                var logRecords = new List<LogRecord>(batchSize);
                var statusData = new List<StatusData>(batchSize);
                for (var n = 0; n < batchSize; n++)
                {
                    var device = devices[(int)((fed + n) % deviceCount)];
                    var at = keyTime.AddMilliseconds(Math.Floor(batchSpan.TotalMilliseconds * n / batchSize));
                    logRecords.Add(new LogRecord { Id = Id.Create(nextLogRecord++), Device = device, DateTime = at, Latitude = 43.6 + n % 1000 / 10000.0, Longitude = -79.4 - n % 1000 / 10000.0, Speed = n % 120 });
                    statusData.Add(new StatusData { Id = Id.Create(nextStatusData++), Device = device, Diagnostic = new DataDiagnostic { Id = Id.Create(AdapterSideDiagnosticGuid) }, DateTime = at.AddMilliseconds(-1), Data = n });
                }
                fed += batchSize;
                keyTime += batchSpan;
                version++;
                return (logRecords, statusData);
            }
            Note($"throttle, run {tag}: {deviceCount} devices, ids from {firstLogRecord} and {firstStatusData}, keys from {keyTime:O}, {cyclesPerBlock} cycles a block");

            // The publisher's side: a local destination beside the results, the publisher's own role on PostgreSQL, the
            // real clock, every partitioned table exported from its start; the unpartitioned ones off, as the publish
            // tests have them, since their snapshots aren't what's measured.
            var root = Path.Combine(results, $"throttle-{provider}-{tag}");
            var lake = Path.Combine(root, "lake");
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(lake);
            Directory.CreateDirectory(work);
            var destination = new LocalDestination(lake, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "SQLServer" ? null : "geotabpublisher_client", sqlServerUser: provider == "SQLServer" ? "geotabpublisher_client" : null);
            var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
            gate.Open();
            IPublishCycle CycleFor(int? rowsPerSecond, string reexport)
            {
                var values = new Dictionary<string, string>
                {
                    ["DatabaseSettings:DatabaseProviderType"] = provider,
                    ["DatabaseSettings:DatabaseConnectionString"] = provider == "SQLServer" ? "Server=db.example;Database=unused;User Id=publisher;Password=unused" : "Host=db.example;Database=unused;Username=publisher;Password=unused",
                    ["PublisherSettings:Destination:Type"] = "Local",
                    ["PublisherSettings:Destination:Local:RootPath"] = lake,
                    ["PublisherSettings:WorkingDirectory"] = work,
                    ["PublisherSettings:InitialExport:From"] = "All",
                };
                foreach (var table in TableDeclarations.All.Where(table => table.PartitionKey == null))
                {
                    values[$"PublisherSettings:Tables:{table.TableName}"] = "false";
                }
                if (rowsPerSecond is int rate)
                {
                    values["PublisherSettings:Runs:MaxRowsPerSecond"] = rate.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    // The window opens twelve hours from now, for an hour: the exports wait the whole block, while the
                    // streams, repairs and snapshots go on.
                    values["PublisherSettings:InitialExport:EnableWindow"] = "true";
                    values["PublisherSettings:InitialExport:WindowStartTimeUTC"] = DateTime.UtcNow.AddHours(12).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                    values["PublisherSettings:InitialExport:WindowMaxMinutes"] = "60";
                }
                if (reexport != null)
                {
                    values["PublisherSettings:Reexport:RequestId"] = reexport;
                    for (var index = 0; index < ThrottleReexportTables.Length; index++)
                    {
                        values[$"PublisherSettings:Reexport:Tables:{index}"] = ThrottleReexportTables[index];
                    }
                }
                var settings = PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), work);
                var factory = new PublishCycleFactory(settings, context, gate, TimeProvider.System);
                return factory.Create(new PublishingContext(destination, "fleet_db", PublisherService.PublisherVersion, DatabaseValidator.RequiredDatabaseVersion, GcapDatabaseTestSupport.ProviderType(provider)));
            }
            string Gcap(string table) => provider == "SQLServer" ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";
            Task<long> RunRowsAsync() => admin.ExecuteScalarAsync<long>($"SELECT COALESCE(SUM({Quote(provider, "RecordsWritten")}), 0) FROM {Gcap("ExportRun")};");
            // The exports still to read. Only they decide whether a rate has one to pace: a writer gap's repair waits for a
            // later batch of its table, and here no one writes most tables.
            Task<long> UnfinishedExportsAsync() => admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("ExportRun")} WHERE {Quote(provider, "Kind")} = @Export AND {Quote(provider, "State")} IN (@Registered, @Running);", new { Export = (short)CloudAnalyticsPublisher.Runs.RunKind.Export, Registered = (short)CloudAnalyticsPublisher.Runs.RunState.Registered, Running = (short)CloudAnalyticsPublisher.Runs.RunState.Running });

            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider, timeoutSeconds: 600);
            var host = AdapterServiceHost.Create(connectionInfo, AdapterSideSettings(provider, true));
            host.StepTimeout = TimeSpan.FromMinutes(10);
            var failedCycles = 0;
            try
            {
                await host.StartAdapterAsync();
                host.Cacher<Diagnostic>().Stage([AdapterSideDiagnostic]);
                await host.Service<DiagnosticProcessor2>().StepAsync();

                // The publisher catches up first, with no export: the day of manifest entries the fill left, and V6's.
                var setting = "catch-up";
                var block = -1;
                async Task CyclesAsync(IPublishCycle cycle, int count, bool untilCaughtUp)
                {
                    for (var number = 0; number < count; number++)
                    {
                        var before = await RunRowsAsync();
                        var start = DateTime.UtcNow;
                        var clock = Stopwatch.StartNew();
                        string outcome;
                        string error = null;
                        try
                        {
                            outcome = (await cycle.RunAsync(token)).ToString();
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            // The publisher's loop retries a failed cycle after a back-off; here the cycle waits its cadence
                            // and the run fails at its end, with every failure recorded.
                            outcome = "Failed";
                            error = exception.ToString();
                            failedCycles++;
                        }
                        clock.Stop();
                        var written = await RunRowsAsync() - before;
                        await cycles.WriteLineAsync(JsonSerializer.Serialize(new ThrottleCycle(setting, block, number, start, DateTime.UtcNow, clock.Elapsed.TotalMilliseconds, outcome, written, error)));
                        if (untilCaughtUp && outcome == nameof(CycleOutcome.Published) || untilCaughtUp && outcome == nameof(CycleOutcome.NothingToDo))
                        {
                            return;
                        }
                        var wait = outcome == nameof(CycleOutcome.StoppedAtCap) ? TimeSpan.Zero : ThrottleCadence - clock.Elapsed;
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, token);
                        }
                    }
                }
                await CyclesAsync(CycleFor(null, null), 120, untilCaughtUp: true);
                Note("the publisher caught up");

                // The adapter's rounds, from here to the end, each step labelled with the setting it ran under.
                var (warmLogRecords, warmStatusData) = NextBatch();
                host.Feeder<LogRecord>().Enqueue(warmLogRecords, version);
                await host.Service<LogRecordProcessor2>().StepAsync();
                host.Feeder<StatusData>().Enqueue(warmStatusData, version);
                await host.Service<StatusDataProcessor2>().StepAsync();
                for (var iterations = 0; await UnprocessedLocationsAsync(admin, provider) > 0 && iterations < 10; iterations++)
                {
                    await host.Service<StatusDataLocationService2>().StepAsync();
                }
                using var stopAdapter = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopAdapter.Token, token);
                // The step alone is timed; its rows are counted after the clock stops.
                async Task StepAsync(string service, int round, long otherActive, Func<Task> run, Func<Task<long>> rows)
                {
                    var (label, index) = (setting, block);
                    var start = DateTime.UtcNow;
                    var clock = Stopwatch.StartNew();
                    await run();
                    clock.Stop();
                    var end = DateTime.UtcNow;
                    await steps.WriteLineAsync(JsonSerializer.Serialize(new ThrottleStep(label, index, service, round, start, end, clock.Elapsed.TotalMilliseconds, await rows(), otherActive)));
                }
                var adapter = Task.Run(async () =>
                {
                    for (var round = 0; linked.IsCancellationRequested == false; round++)
                    {
                        var clock = Stopwatch.StartNew();
                        var otherActive = await OtherActiveAsync();
                        var (logRecords, statusData) = NextBatch();
                        await StepAsync(nameof(LogRecordProcessor2), round, otherActive, async () =>
                        {
                            host.Feeder<LogRecord>().Enqueue(logRecords, version);
                            await host.Service<LogRecordProcessor2>().StepAsync();
                        }, () => Task.FromResult((long)logRecords.Count));
                        await StepAsync(nameof(StatusDataProcessor2), round, otherActive, async () =>
                        {
                            host.Feeder<StatusData>().Enqueue(statusData, version);
                            await host.Service<StatusDataProcessor2>().StepAsync();
                        }, () => Task.FromResult((long)statusData.Count));
                        var processed = await ProcessedAdapterSideLocationsAsync(probe, provider, firstStatusData);
                        await StepAsync(nameof(StatusDataLocationService2), round, otherActive,
                            () => host.Service<StatusDataLocationService2>().StepAsync(),
                            async () => await ProcessedAdapterSideLocationsAsync(probe, provider, firstStatusData) - processed);
                        var wait = ThrottleRoundEvery - clock.Elapsed;
                        if (wait > TimeSpan.Zero)
                        {
                            try
                            {
                                await Task.Delay(wait, linked.Token);
                            }
                            catch (OperationCanceledException) when (stopAdapter.IsCancellationRequested)
                            {
                            }
                        }
                    }
                }, CancellationToken.None);

                try
                {
                    for (block = 0; block < ThrottleBlocks.Length; block++)
                    {
                        var rate = ThrottleBlocks[block];
                        setting = rate is int value ? value.ToString(CultureInfo.InvariantCulture) : "baseline";
                        // A rate's block with every export finished asks for a re-export of the largest tables, so every
                        // rate has an export to pace.
                        var reexport = rate != null && await UnfinishedExportsAsync() == 0 ? $"throttle-{tag}-{block}" : null;
                        Note($"block {block}: {setting}{(reexport == null ? string.Empty : ", a re-export")}");
                        await CyclesAsync(CycleFor(rate, reexport), cyclesPerBlock, untilCaughtUp: false);
                        Assert.False(adapter.IsFaulted, adapter.Exception?.ToString());
                    }
                }
                finally
                {
                    await stopAdapter.CancelAsync();
                    await adapter;
                }
                await host.StopCleanlyAsync();
            }
            finally
            {
                await host.DisposeAsync();
            }

            // Every row fed landed, and every status data row's location was processed or is one an iteration will take.
            Assert.Equal(fed, await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} >= @First;", new { First = firstLogRecord }, commandTimeout: 0));
            Assert.Equal(fed, await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} >= @First;", new { First = firstStatusData }, commandTimeout: 0));
            Note($"throttle: {fed:N0} rows a table fed; {failedCycles} failed cycle(s)");
            Assert.Equal(0, failedCycles);
        }
    }
}
