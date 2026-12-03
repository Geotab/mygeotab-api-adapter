using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The soak: the adapter's batches as fast as its services take them, the three feeds' batches a round at a time and
    /// both location services each in its own loop beside them, as the adapter runs them, while the publisher's own loop
    /// consumes them on the real clock, with every <c>gcap</c> table's and index's size, the space allocated and the space
    /// used, sampled each minute, right after one of the publisher's cycles ends. Early on, on PostgreSQL, a reader holds
    /// a snapshot open; then the publisher stops long enough for the adapter's safety net to purge what it left, and
    /// repairs it once restarted. Over the last 40% the sizes must level off: each one's level, the trimmed mean of a
    /// third's samples, rises from the window's first third to its last by no more than the larger of the engine's
    /// allocation step and the size's own swing within a third, or that rise per manifest row or per minute, whichever
    /// makes more over 90 days, makes under a tenth of its median. The verdicts count only when each third holds six
    /// samples or more, so a shorter run reports them without failing on them. The space used counts too, since growth
    /// can fill the free space a disturbance left without the space allocated moving. The summary gives each size's own
    /// floor, the slowest growth the window can see in it, each relation's free space as the window opens, and the
    /// adapter's pace in each third of the window. Every row fed must reach the lake, which is
    /// sound and converges. The adapter's services are stepped from one host, and the publisher's lease and maintenance
    /// coordination don't run, so those tables hold still by construction. On PostgreSQL the space used comes from the
    /// pgstattuple extension, whose functions must be installed in the <c>public</c> schema. Opt-in and long:
    /// MYGEOTABAPIADAPTER_TEST_SOAK set to true, with MYGEOTABAPIADAPTER_TEST_SOAK_ENGINE naming the one engine to run
    /// on, MYGEOTABAPIADAPTER_TEST_RESULTS_DIRECTORY for the results, MYGEOTABAPIADAPTER_TEST_HARNESS_DATABASE naming the
    /// fresh database the connection string must reach, which the test checks before anything else, and
    /// MYGEOTABAPIADAPTER_TEST_SOAK_MINUTES for a shorter smoke or a longer run.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class PublisherSoakDatabaseTests
    {
        const string SoakVariable = "MYGEOTABAPIADAPTER_TEST_SOAK";
        const string EngineVariable = "MYGEOTABAPIADAPTER_TEST_SOAK_ENGINE";
        const string MinutesVariable = "MYGEOTABAPIADAPTER_TEST_SOAK_MINUTES";
        const string ResultsVariable = "MYGEOTABAPIADAPTER_TEST_RESULTS_DIRECTORY";
        const string HarnessDatabaseVariable = "MYGEOTABAPIADAPTER_TEST_HARNESS_DATABASE";

        const int DefaultMinutes = 60;
        const int Devices = 50;

        // Small batches, each a quarter second of the fleet's data, so the manifest's rows come as fast as the services
        // take them: the manifest's traffic, not the rows', is what gcap's sizes follow.
        const int BatchRows = 40;
        static readonly TimeSpan RoundSpan = TimeSpan.FromMilliseconds(250);

        // How fast the keys may outrun the clock before a round waits, which sets how far back they start (the smokes
        // measured up to 7 times on PostgreSQL, 1.3 on SQL Server, so twice that leaves room for a faster host), and how
        // close to now a round's keys may come.
        const int KeyClockRatio = 20;
        static readonly TimeSpan KeyLead = TimeSpan.FromMinutes(5);

        // The soak's database is its own, so its ids need only stay apart from each other.
        const long FirstLogRecordId = 1_000_000_000_000;
        const long FirstStatusDataId = 2_000_000_000_000;
        const long FirstFaultDataId = 3_000_000_000_000;
        const long FirstDeviceId = 7_900_000_001;
        static readonly Guid DiagnosticGuid = new("79a1c0de-5a0c-4b1e-9d2f-3c4b5a6d7e8f");

        // The adapter's safety net at its default age, and how far back the rows the stopped publisher left are moved.
        const int ManifestMaxAgeDays = 30;
        const int BackDatedDays = 31;

        // How long the publisher may take to drain once the adapter stops, and the convergence check's last rows a table.
        static readonly TimeSpan DrainLimit = TimeSpan.FromMinutes(20);
        const int LastRowsChecked = 5_000;

        static readonly string[] FedTables = ["LogRecords2", "StatusData2", "FaultData2"];

        /// <summary>One cycle of the publisher's, as the soak's wrapper saw it.</summary>
        internal sealed record SoakCycleRecord(int Publisher, DateTime StartUtc, double Milliseconds, string Outcome, string Error);

        /// <summary>
        /// One minute's sample, taken when it was, in minutes from the start, and whether right after one of the
        /// publisher's cycles ended: the adapter's progress, its location services' iterations, the manifest, and every
        /// size.
        /// </summary>
        internal sealed record SoakSample(int Minute, double ElapsedMinutes, bool AfterCycle, DateTime Utc, string Phase, long Rounds, long PacedRounds, long Fed, long StatusLocationIterations, long FaultLocationIterations, long ManifestRows, long ManifestIssued, IReadOnlyList<PublisherSoakSupport.RelationSize> Sizes, IReadOnlyDictionary<string, long> DeadRows);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Soak_TheAdaptersBatchesBesideThePublishersLoop_LevelOffGcapsSizes(string provider)
        {
            var results = await RequireSoakAsync(provider);
            var token = TestContext.Current.CancellationToken;
            var minutes = int.TryParse(Environment.GetEnvironmentVariable(MinutesVariable), out var shorter) ? shorter : DefaultMinutes;
            Assert.InRange(minutes, 12, 24 * 60);
            // The marks, in whole minutes: the reader early, the stop for the safety net after it, then a steady stretch
            // before the rule's window, the last 40%, so that no step from either lies in the window. The free space each
            // leaves can last into the window, and growth can fill it unseen in the space allocated, which is why the
            // rule judges the space used too. At an hour: the reader 5 to 15, the stop 17 to 22, the window from 36.
            var readerFrom = Math.Max(1, (int)Math.Round(minutes / 12.0));
            var readerTo = Math.Max(readerFrom + 1, (int)Math.Round(minutes / 4.0));
            var stopAt = Math.Max(readerTo + 1, (int)Math.Round(minutes * 17 / 60.0));
            var restartAt = stopAt + Math.Max(1, (int)Math.Round(minutes / 12.0));
            var windowFrom = Math.Max(restartAt + 2, (int)Math.Round(minutes * 0.6));
            var tag = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var sqlServer = provider == "SQLServer";
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            // The samples on a connection of their own, beside the stop's and the checks' on admin.
            await using var probe = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            using var log = new StreamWriter(Path.Combine(results, $"soak-{provider}.log"), append: true) { AutoFlush = true };
            void Note(string line)
            {
                lock (log)
                {
                    log.WriteLine($"{DateTime.UtcNow:O} {line}");
                }
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            using var samplesFile = new StreamWriter(Path.Combine(results, $"soak-{provider}-{tag}-samples.jsonl")) { AutoFlush = true };
            using var cyclesFile = new StreamWriter(Path.Combine(results, $"soak-{provider}-{tag}-cycles.jsonl")) { AutoFlush = true };
            string Gcap(string table) => sqlServer ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";
            string Q(string name) => Quote(provider, name);

            var before = await admin.ExecuteScalarAsync<long>(string.Join(" + ", FedTables.Select(table => $"(SELECT COUNT(*) FROM {TableName(provider, table)})").Append($"(SELECT COUNT(*) FROM {Gcap("BatchManifest")})").Prepend("SELECT 0")) + ";");
            Assert.True(before == 0, "The soak needs a fresh database: its fed tables and the manifest hold rows already.");
            Task<long> ManifestIssuedAsync(DbConnection connection) => connection.ExecuteScalarAsync<long>(sqlServer
                ? "SELECT COALESCE(CAST(last_value AS bigint), 0) FROM sys.identity_columns WHERE object_id = OBJECT_ID(N'[gcap].[BatchManifest]');"
                : "SELECT COALESCE(pg_sequence_last_value(pg_get_serial_sequence('gcap.\"BatchManifest\"', 'id')::regclass), 0);");
            var issuedAtStart = await ManifestIssuedAsync(admin);

            // The adapter's side: its services in the test host, the batch manifest on; the soak's devices and diagnostic
            // written through their own processors.
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider, timeoutSeconds: 600);
            var host = AdapterServiceHost.Create(connectionInfo, AdapterSettings(provider));
            host.StepTimeout = TimeSpan.FromMinutes(10);
            var now = DateTime.UtcNow;
            // The keys move a quarter second a round, faster than the clock, so they start far enough back for the run at
            // twenty times the clock, plus an hour; a round that would bring them within five minutes of now waits, so they
            // stay in the past at any rate. A round that waits in the rule's window fails the soak, since the window's
            // traffic would then follow the clock.
            var keyStart = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc) - TimeSpan.FromMinutes(minutes * KeyClockRatio + 60);
            var devices = Enumerable.Range(0, Devices).Select(device => SoakDevice(device, keyStart)).ToArray();
            long rounds = 0;
            long fed = 0;
            long pacedRounds = 0;
            long statusLocationIterations = 0;
            long faultLocationIterations = 0;
            (List<LogRecord>, List<StatusData>, List<FaultData>) NextRound()
            {
                // A round's span of the fleet's data, spread over the devices.
                var first = fed;
                var at = keyStart + RoundSpan * rounds;
                var logRecords = new List<LogRecord>(BatchRows);
                var statusData = new List<StatusData>(BatchRows);
                var faultData = new List<FaultData>(BatchRows);
                for (var n = 0; n < BatchRows; n++)
                {
                    var device = devices[(int)((first + n) % Devices)];
                    var time = at.AddMilliseconds(Math.Floor(RoundSpan.TotalMilliseconds * n / BatchRows));
                    logRecords.Add(new LogRecord { Id = Id.Create(FirstLogRecordId + first + n), Device = device, DateTime = time, Latitude = 43.6 + n % 100 / 1000.0, Longitude = -79.4 - n % 100 / 1000.0, Speed = n % 120 });
                    statusData.Add(new StatusData { Id = Id.Create(FirstStatusDataId + first + n), Device = device, Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) }, DateTime = time.AddMilliseconds(-1), Data = n });
                    faultData.Add(new FaultData { Id = Id.Create(FirstFaultDataId + first + n), Device = device, Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) }, DateTime = time.AddMilliseconds(-2), FaultState = FaultState.Active, Count = n + 1, AmberWarningLamp = n % 2 == 0, MalfunctionLamp = false, ProtectWarningLamp = false, RedStopLamp = false });
                }
                return (logRecords, statusData, faultData);
            }

            // The publisher's side: its own loop on the real clock, the default settings, every table on, a local lake.
            var root = Path.Combine(results, $"soak-{provider}-{tag}");
            var lake = Path.Combine(root, "lake");
            var work = Path.Combine(root, "work");
            Directory.CreateDirectory(lake);
            Directory.CreateDirectory(work);
            var destination = new LocalDestination(lake, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: sqlServer ? null : "geotabpublisher_client", sqlServerUser: sqlServer ? "geotabpublisher_client" : null);
            var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
            gate.Open();
            var values = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["DatabaseSettings:DatabaseConnectionString"] = sqlServer ? "Server=db.example;Database=unused;User Id=publisher;Password=unused" : "Host=db.example;Database=unused;Username=publisher;Password=unused",
                ["PublisherSettings:Destination:Type"] = "Local",
                ["PublisherSettings:Destination:Local:RootPath"] = lake,
                ["PublisherSettings:WorkingDirectory"] = work,
            };
            foreach (var table in TableDeclarations.All)
            {
                values[$"PublisherSettings:Tables:{table.TableName}"] = "true";
            }
            var settings = PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), work);
            var cadence = TimeSpan.FromSeconds(settings.Files.MaxFileDelaySeconds);
            var stopper = new SoakStopper();
            var publishers = 0;
            var failedCycles = 0;
            var cycleCount = 0;
            (SoakCycle Cycle, Task Loop, CancellationTokenSource Stop) StartPublisher()
            {
                var number = ++publishers;
                void Record(DateTime start, TimeSpan time, string outcome, Exception error)
                {
                    if (outcome == "Failed")
                    {
                        Interlocked.Increment(ref failedCycles);
                    }
                    Interlocked.Increment(ref cycleCount);
                    lock (cyclesFile)
                    {
                        cyclesFile.WriteLine(JsonSerializer.Serialize(new SoakCycleRecord(number, start, time.TotalMilliseconds, outcome, error?.ToString())));
                    }
                }
                var factory = new PublishCycleFactory(settings, context, gate, TimeProvider.System);
                var cycle = new SoakCycle(factory.Create(new PublishingContext(destination, "fleet_db", PublisherService.PublisherVersion, DatabaseValidator.RequiredDatabaseVersion, GcapDatabaseTestSupport.ProviderType(provider))), Record);
                var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var loop = Task.Run(() => new PublisherLoop(cycle, cadence, stopper, TimeProvider.System).RunAsync(stop.Token), CancellationToken.None);
                Note($"publisher {number} started");
                return (cycle, loop, stop);
            }
            async Task StopPublisherAsync((SoakCycle Cycle, Task Loop, CancellationTokenSource Stop) running)
            {
                await running.Cycle.HoldAsync();
                await running.Stop.CancelAsync();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is this soak's own, started by StartPublisher.
                await running.Loop;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                running.Stop.Dispose();
            }

            var samples = new List<SoakSample>();
            var purged = new List<GcapPurgeSummary>();
            long fedAtStop = 0;
            long fedAtRestart = 0;
            string readerNote = null;
            using var stopAdapter = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopAdapter.Token, token);
            (SoakCycle Cycle, Task Loop, CancellationTokenSource Stop) publisher = default;
            try
            {
                await host.StartAdapterAsync();
                host.Cacher<Geotab.Checkmate.ObjectModel.Device>().Stage(devices);
                await host.Service<DeviceProcessor2>().StepAsync();
                host.Cacher<Diagnostic>().Stage([SoakDiagnostic]);
                await host.Service<DiagnosticProcessor2>().StepAsync();
                publisher = StartPublisher();

                // The adapter's side until the soak ends, as its services run beside each other: the three feeds'
                // batches a round at a time, the rounds back to back, and each location service in its own loop, which
                // pauses on its own when an iteration finds little to do.
                long version = 1;
                var feeds = Task.Run(async () =>
                {
                    while (linked.IsCancellationRequested == false)
                    {
                        var wait = keyStart + RoundSpan * (rounds + 1) - (DateTime.UtcNow - KeyLead);
                        if (wait > TimeSpan.Zero)
                        {
                            Interlocked.Increment(ref pacedRounds);
                            try
                            {
                                await Task.Delay(wait, linked.Token);
                            }
                            catch (OperationCanceledException) when (linked.IsCancellationRequested)
                            {
                                break;
                            }
                        }
                        var (logRecords, statusData, faultData) = NextRound();
                        host.Feeder<LogRecord>().Enqueue(logRecords, version);
                        host.Feeder<StatusData>().Enqueue(statusData, version);
                        host.Feeder<FaultData>().Enqueue(faultData, version);
                        await Task.WhenAll(
                            Task.Run(() => host.Service<LogRecordProcessor2>().StepAsync()),
                            Task.Run(() => host.Service<StatusDataProcessor2>().StepAsync()),
                            Task.Run(() => host.Service<FaultDataProcessor2>().StepAsync()));
                        version++;
                        Interlocked.Add(ref fed, BatchRows);
                        Interlocked.Increment(ref rounds);
                    }
                }, CancellationToken.None);
                Task LocationLoopAsync<T>(Action iterated) where T : BackgroundService => Task.Run(async () =>
                {
                    while (linked.IsCancellationRequested == false)
                    {
                        await host.Service<T>().StepAsync();
                        iterated();
                    }
                }, CancellationToken.None);
                var adapterTasks = new (string Name, Task Task)[]
                {
                    ("the feeds' rounds", feeds),
                    (nameof(StatusDataLocationService2), LocationLoopAsync<StatusDataLocationService2>(() => Interlocked.Increment(ref statusLocationIterations))),
                    (nameof(FaultDataLocationService2), LocationLoopAsync<FaultDataLocationService2>(() => Interlocked.Increment(ref faultLocationIterations))),
                };
                Note($"soak, run {tag}: {minutes} minutes; the stop at {stopAt} to {restartAt}, the reader {readerFrom} to {readerTo}, the window from {windowFrom}; cadence {cadence.TotalSeconds} s; keys from {keyStart:O}");

                DbConnection reader = null;
                DbTransaction snapshot = null;
                var started = Stopwatch.StartNew();
                var sampled = false;
                try
                {
                    for (var minute = 0; minute <= minutes; minute++)
                    {
                        var wait = TimeSpan.FromMinutes(minute) - started.Elapsed;
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait, token);
                        }
                        foreach (var (name, task) in adapterTasks)
                        {
                            Assert.False(task.IsCompleted, $"The adapter's {name} ended early: {task.Exception}");
                        }
                        var stopped = minute > stopAt && minute <= restartAt;
                        Assert.False(publisher.Loop.IsCompleted && stopped == false, $"The publisher's loop ended: {publisher.Loop.Exception?.ToString() ?? string.Join("; ", stopper.Stops)}");
                        // The phase the sample is taken in: a mark's sample comes before what the mark does.
                        var phase = minute <= readerFrom ? "steady" : minute <= readerTo ? "reader" : minute <= stopAt ? "steady" : minute <= restartAt ? "stopped" : minute < windowFrom ? "repairing" : "window";
                        // Each sample right after one of the publisher's cycles ends, so that every one sees the queues
                        // at the same point of a cycle. The cycles start on the minute too, and samples taken then
                        // caught some cycles' work and not others', a sawtooth the window's thirds can't be trusted to
                        // cancel. While the publisher is stopped, at once.
                        var afterCycle = false;
                        if (stopped == false)
                        {
                            try
                            {
                                // Only a cycle that committed has deleted its rows: after a failed one, the sample is
                                // flagged.
                                afterCycle = await publisher.Cycle.NextEndAsync().WaitAsync(cadence * 2, token);
                            }
                            catch (TimeoutException)
                            {
                                // A cycle longer than two cadences: sampled anyway, and flagged.
                            }
                        }
                        var sample = new SoakSample(minute, started.Elapsed.TotalMinutes, afterCycle, DateTime.UtcNow, phase, Interlocked.Read(ref rounds), Interlocked.Read(ref pacedRounds), Interlocked.Read(ref fed),
                            Interlocked.Read(ref statusLocationIterations), Interlocked.Read(ref faultLocationIterations),
                            await probe.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("BatchManifest")};"), await ManifestIssuedAsync(probe),
                            await PublisherSoakSupport.ReadSizesAsync(probe, provider), await PublisherSoakSupport.ReadDeadRowsAsync(probe, provider));
                        samples.Add(sample);
                        await samplesFile.WriteLineAsync(JsonSerializer.Serialize(sample));

                        if (minute == stopAt)
                        {
                            // The publisher stops between two cycles; the adapter goes on writing.
                            await StopPublisherAsync(publisher);
                            fedAtStop = Interlocked.Read(ref fed);
                            Note($"minute {minute}: the publisher stopped; {fedAtStop:N0} rows a table fed");
                        }
                        if (minute == restartAt)
                        {
                            // What it left, back-dated past the safety net's age, which purges it into summaries, as the
                            // adapter's maintenance service would; the restarted publisher repairs them.
                            fedAtRestart = Interlocked.Read(ref fed);
                            var last = await admin.ExecuteScalarAsync<long>($"SELECT COALESCE(MAX({Q("id")}), 0) FROM {Gcap("BatchManifest")};");
                            var moved = await admin.ExecuteAsync(sqlServer
                                ? $"UPDATE {Gcap("BatchManifest")} SET [RecordCreationTimeUtc] = DATEADD(day, -@Days, [RecordCreationTimeUtc]) WHERE [id] <= @Last;"
                                : $"UPDATE {Gcap("BatchManifest")} SET \"RecordCreationTimeUtc\" = \"RecordCreationTimeUtc\" - make_interval(days => @Days) WHERE \"id\" <= @Last;", new { Days = BackDatedDays, Last = last });
                            purged.AddRange(await host.ManifestPurger.PurgeExpiredAsync(ManifestMaxAgeDays, token));
                            Note($"minute {minute}: {moved:N0} manifest rows back-dated, {purged.Sum(item => item.BatchCount):N0} purged into {purged.Count} summaries ({string.Join(", ", purged.GroupBy(item => item.TableName).Select(group => $"{group.Key} {group.Sum(item => item.RecordCountTotal):N0} rows"))}); {fedAtRestart:N0} rows a table fed");
                            Assert.NotEmpty(purged);
                            publisher = StartPublisher();
                        }
                        if (minute == readerFrom)
                        {
                            // PostgreSQL's risk is the vacuum horizon a long reader holds back. SQL Server keeps row
                            // versions for a statement with READ_COMMITTED_SNAPSHOT on, and for a whole transaction only
                            // with snapshot isolation on, so a reader there holds them across the period only then.
                            var isolation = IsolationLevel.RepeatableRead;
                            if (sqlServer)
                            {
                                var (committedSnapshot, snapshotIsolation) = await admin.QuerySingleAsync<(bool, int)>("SELECT is_read_committed_snapshot_on, CAST(snapshot_isolation_state AS int) FROM sys.databases WHERE name = DB_NAME();");
                                readerNote = $"SQL Server: READ_COMMITTED_SNAPSHOT {(committedSnapshot ? "on" : "off")}, snapshot isolation {(snapshotIsolation == 1 ? "on" : "off")}";
                                isolation = snapshotIsolation == 1 ? IsolationLevel.Snapshot : IsolationLevel.Unspecified;
                            }
                            if (isolation != IsolationLevel.Unspecified)
                            {
                                reader = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                                snapshot = await reader.BeginTransactionAsync(isolation, token);
                                var seen = await reader.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("BatchManifest")};", transaction: snapshot);
                                var horizon = sqlServer ? "a snapshot transaction" : $"backend_xmin {await probe.ExecuteScalarAsync<string>("SELECT backend_xmin::text FROM pg_stat_activity WHERE pid = @Pid;", new { Pid = await reader.ExecuteScalarAsync<int>("SELECT pg_backend_pid();", transaction: snapshot) })}";
                                readerNote = $"{readerNote}{(readerNote == null ? string.Empty : "; ")}a reader held {isolation} from minute {readerFrom} to {readerTo}, {horizon}, having seen {seen:N0} manifest rows";
                            }
                            else
                            {
                                readerNote += ": without snapshot isolation no transaction holds row versions, so no reader is held";
                            }
                            Note($"minute {minute}: {readerNote}");
                        }
                        if (minute == readerTo && snapshot != null)
                        {
                            await snapshot.CommitAsync(token);
                            await snapshot.DisposeAsync();
                            snapshot = null;
                            await reader.DisposeAsync();
                            reader = null;
                            Note($"minute {minute}: the reader ended");
                        }
                    }
                    sampled = true;
                }
                finally
                {
                    if (snapshot != null)
                    {
                        await snapshot.DisposeAsync();
                    }
                    if (reader != null)
                    {
                        await reader.DisposeAsync();
                    }
                    await stopAdapter.CancelAsync();
                    // Every loop is awaited. A loop's failure fails the soak, unless the minutes above failed it already:
                    // that failure is the one reported, and the loops' are noted.
                    try
                    {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the adapter's loops are this soak's own, started above.
                        await Task.WhenAll(adapterTasks.Select(item => item.Task));
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                    }
                    catch (Exception) when (sampled == false)
                    {
                        foreach (var (name, task) in adapterTasks.Where(item => item.Task.IsFaulted || item.Task.IsCanceled))
                        {
                            Note($"the adapter's {name} ended {task.Status} too: {task.Exception?.ToString() ?? "a step timed out or was cancelled"}");
                        }
                    }
                }

                // The adapter's loops stopped, every row left is located first, so the location tables compare whole,
                // bounded by time, since a backlog may have built; then the publisher drains it all.
                var locating = Stopwatch.StartNew();
                while (await UnlocatedAsync(admin, provider) > 0 && locating.Elapsed < DrainLimit)
                {
                    await host.Service<StatusDataLocationService2>().StepAsync();
                    await host.Service<FaultDataLocationService2>().StepAsync();
                }
                await host.StopCleanlyAsync();
                var unlocated = await UnlocatedAsync(admin, provider);
                Note($"the adapter stopped: {rounds:N0} rounds ({pacedRounds:N0} paced to keep the keys in the past), {fed:N0} rows a table fed; location iterations {statusLocationIterations:N0} status data, {faultLocationIterations:N0} fault data; located the rest in {locating.Elapsed.TotalSeconds:N0} s; {unlocated} location rows unprocessed");
                // A row left unprocessed would leave both sides of the location tables' checks, which compare processed rows.
                Assert.Equal(0, unlocated);
                var drain = Stopwatch.StartNew();
                while (await PendingAsync(admin, provider, Gcap) is string pending && pending.Length > 0)
                {
                    Assert.True(drain.Elapsed < DrainLimit, $"The publisher hasn't drained in {DrainLimit.TotalMinutes} minutes: {pending}");
                    Assert.False(publisher.Loop.IsCompleted, $"The publisher's loop ended: {publisher.Loop.Exception?.ToString() ?? string.Join("; ", stopper.Stops)}");
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                }
                await StopPublisherAsync(publisher);
                Note($"the publisher drained in {drain.Elapsed.TotalSeconds:N0} s; {cycleCount} cycles, {failedCycles} failed");
            }
            finally
            {
                // On a failure the publisher's loop may still run: it stops before the host and the files go.
                if (publisher.Loop is Task loop && loop.IsCompleted == false)
                {
                    await StopPublisherAsync(publisher);
                }
                await host.DisposeAsync();
            }

            // The days of steady-state traffic the soak covered, the slowest growth its window can see, and each size's
            // verdict over the window.
            var issued = await ManifestIssuedAsync(admin) - issuedAtStart;
            var windowSamples = samples.Where(sample => sample.Minute >= windowFrom).ToList();
            var window = windowSamples.Select(sample => new PublisherSoakSupport.WindowSample(sample.ElapsedMinutes, sample.ManifestIssued, sample.Sizes)).ToList();
            var resolution = PublisherSoakSupport.ResolutionBytes(provider);
            var verdicts = PublisherSoakSupport.Verdicts(window, resolution);
            var limit = PublisherSoakSupport.Limit(window, resolution);
            var freeAtWindowOpen = window.Count > 0 ? PublisherSoakSupport.FreeSpace(window[0]) : [];
            var pacedInWindow = windowSamples.Count > 0 ? windowSamples[^1].PacedRounds - windowSamples[0].PacedRounds : 0;
            // PostgreSQL's dead row versions in each table over the window, which a vacuum that doesn't keep up grows.
            var deadRows = windowSamples.SelectMany(sample => sample.DeadRows.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(table => new { table, netChange = PublisherSoakSupport.NetChange(windowSamples.Select(sample => (double)sample.DeadRows.GetValueOrDefault(table)).ToList()), max = windowSamples.Max(sample => sample.DeadRows.GetValueOrDefault(table)) })
                .ToList();
            var days = issued / (double)PublisherSoakSupport.SteadyStateManifestRowsPerDay;
            // The adapter's pace over the rule's thirds of the window, a count's change a minute, which shows whether it
            // held: across the first third, from its end to the last third's start, and across the last third.
            double[] PerMinuteByThird(Func<SoakSample, long> count)
            {
                var third = PublisherSoakSupport.Third(windowSamples.Count);
                if (third < 2)
                {
                    return [];
                }
                int[] bounds = [0, third - 1, windowSamples.Count - third, windowSamples.Count - 1];
                return Enumerable.Range(0, 3).Select(part => (count(windowSamples[bounds[part + 1]]) - count(windowSamples[bounds[part]]))
                    / (windowSamples[bounds[part + 1]].ElapsedMinutes - windowSamples[bounds[part]].ElapsedMinutes)).ToArray();
            }
            var judged = verdicts.Count(verdict => verdict.Judged);
            var report = new
            {
                provider,
                tag,
                minutes,
                marks = new { readerFrom, readerTo, stopAt, restartAt, windowFrom },
                rounds,
                pacedRounds,
                pacedRoundsInWindow = pacedInWindow,
                fedRowsATable = fed,
                statusLocationIterations,
                faultLocationIterations,
                manifestRowsWritten = issued,
                manifestRowsPerMinute = issued / (double)minutes,
                windowPaceByThird = new
                {
                    rounds = PerMinuteByThird(sample => sample.Rounds),
                    manifestRows = PerMinuteByThird(sample => sample.ManifestIssued),
                    statusLocationIterations = PerMinuteByThird(sample => sample.StatusLocationIterations),
                    faultLocationIterations = PerMinuteByThird(sample => sample.FaultLocationIterations),
                },
                steadyStateDaysCovered = days,
                resolutionBytes = resolution,
                detectionLimit = limit,
                minimumThirdSamples = PublisherSoakSupport.MinimumThirdSamples,
                judgedSizes = judged,
                windowSamplesNotAfterACycle = windowSamples.Count(sample => sample.AfterCycle == false),
                freeAtWindowOpen,
                cycles = cycleCount,
                failedCycles,
                stops = stopper.Stops,
                purged = purged.GroupBy(item => item.TableName).Select(group => new { table = group.Key, batches = group.Sum(item => item.BatchCount), rows = group.Sum(item => item.RecordCountTotal) }),
                reader = readerNote,
                deadRows,
                verdicts,
            };
            await File.WriteAllTextAsync(Path.Combine(results, $"soak-{provider}-{tag}-summary.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals }), token);
            Note($"soak: {issued:N0} manifest rows, {days:N2} days of steady-state traffic; for a size that doesn't swing, a net change of at most {resolution:N0} B passes, so slower growth than {limit.BytesPerManifestRow:N1} B a manifest row ({limit.OverTrafficBytes:N0} B over 90 days of traffic) or {limit.BytesPerMinute:N0} B a minute ({limit.OverTimeBytes:N0} B over 90 days) passes unseen, and a size that swings has its own floor, in the summary; {verdicts.Count(verdict => verdict.Passes == false)} of {verdicts.Count} sizes grow past the rule, {verdicts.Count(verdict => verdict.Judged && verdict.Passes == false)} of the {judged} judged" + (judged == 0 ? $" (none: the window's thirds hold fewer than {PublisherSoakSupport.MinimumThirdSamples} samples, so the verdicts are reported and not judged)" : string.Empty));

            // A refused start or a stop at once fails the soak. A failed cycle doesn't by itself: the loop retries it, as in
            // production, and each is recorded with its error; what it means for the rows, the checks below decide.
            Assert.Empty(stopper.Stops);
            // Every row fed is in the database and, at least once by its id, in the lake: the fed tables', and the
            // location tables', which hold a row for each status and fault data row, every one processed.
            foreach (var (table, first) in new[] { ("LogRecords2", FirstLogRecordId), ("StatusData2", FirstStatusDataId), ("FaultData2", FirstFaultDataId), ("StatusDataLocations2", FirstStatusDataId), ("FaultDataLocations2", FirstFaultDataId) })
            {
                Assert.Equal(fed, await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(provider, table)} WHERE {Q("id")} >= @First;", new { First = first }, commandTimeout: 0));
                var files = ParquetReadBack.Literal(Path.Combine(lake, table, "**", "*.parquet"));
                Assert.Equal(fed, Convert.ToInt64(ParquetReadBack.Query($"SELECT COUNT(DISTINCT id) FROM read_parquet({files}, hive_partitioning = false) WHERE id >= {first.ToString(CultureInfo.InvariantCulture)}").Single()[0], CultureInfo.InvariantCulture));
            }
            // The lake is sound: every data file reads whole and matches its log event, no stray or temporary file, and no
            // file published again under a second name.
            var check = Path.Combine(root, "check");
            Directory.CreateDirectory(check);
            await KillLoopLakeCheck.AssertSoundAsync(admin, provider, lake, "fleet_db", check);
            // The log's only gaps are the safety net's, one for each table it purged, and the repair carried the stopped
            // publisher's rows.
            var logFiles = ParquetReadBack.Literal(Path.Combine(lake, OutputNames.PublicationLogFolder, "**", "*.parquet"));
            var gaps = ParquetReadBack.Query($"SELECT DISTINCT table_name, reason FROM read_parquet({logFiles}, hive_partitioning = false) WHERE event = 'gap'").Select(row => ((string)row[0], (string)row[1])).ToList();
            Assert.All(gaps, gap => Assert.True(gap.Item2 == RunEvents.PurgeGapReason, $"{gap.Item1}: a gap the soak didn't make, {gap.Item2}."));
            Assert.Equal(purged.Select(item => item.TableName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), gaps.Select(gap => gap.Item1).Order(StringComparer.Ordinal));
            var logRecordFiles = ParquetReadBack.Literal(Path.Combine(lake, "LogRecords2", "**", "*.parquet"));
            var repaired = Convert.ToInt64(ParquetReadBack.Query($"SELECT COUNT(DISTINCT id) FROM read_parquet({logRecordFiles}, hive_partitioning = false) WHERE \"{PublisherColumns.Kind}\" = 'repair' AND id BETWEEN {(FirstLogRecordId + fedAtStop).ToString(CultureInfo.InvariantCulture)} AND {(FirstLogRecordId + fedAtRestart - 1).ToString(CultureInfo.InvariantCulture)}").Single()[0], CultureInfo.InvariantCulture);
            Assert.True(repaired > 0, "No log record the stopped publisher left reached the lake through the repair.");
            // Each table converges over the rows the stopped publisher left and over the last rows fed.
            foreach (var (table, first) in new[] { (TableDeclarations.LogRecords2, FirstLogRecordId), (TableDeclarations.StatusData2, FirstStatusDataId), (TableDeclarations.FaultData2, FirstFaultDataId), (TableDeclarations.StatusDataLocations2, FirstStatusDataId), (TableDeclarations.FaultDataLocations2, FirstFaultDataId) })
            {
                await ConvergenceCheck.AssertConvergedAsync(admin, provider, lake, table, ConvergenceScope.Range("id", first + fedAtStop, first + fedAtRestart - 1));
                await ConvergenceCheck.AssertConvergedAsync(admin, provider, lake, table, ConvergenceScope.Range("id", first + fed - LastRowsChecked, first + fed - 1));
            }
            // Only a judged verdict fails the soak: a short run's thirds are too few to tell a swing from growth.
            // Pacing in the window spoils only the verdicts, so it's checked with them, after the checks of the rows.
            Assert.True(pacedInWindow == 0, $"{pacedInWindow:N0} rounds waited for the clock in the rule's window: the keys started too late for this run's rate.");
            var growing = verdicts.Where(verdict => verdict.Judged && verdict.Passes == false).ToList();
            Assert.True(growing.Count == 0, $"{growing.Count} size(s) don't level off: {string.Join("; ", growing.Select(verdict => $"{verdict.Relation} ({verdict.Kind}) median {verdict.MedianBytes:N0} B, {verdict.NetChangeBytes:N0} B net over the window against a threshold of {verdict.ThresholdBytes:N0} B, {verdict.ProjectedByTrafficBytes:N0} B over 90 days of traffic, {verdict.ProjectedByTimeBytes:N0} B over 90 days of time"))}");
        }

        // The opt-in, and the database the connection string reaches, checked by the server's own name: never the
        // adapter's default, and only the one the runner names apart from the connection string.
        static async Task<string> RequireSoakAsync(string provider)
        {
            Assert.SkipUnless(string.Equals(Environment.GetEnvironmentVariable(SoakVariable), "true", StringComparison.OrdinalIgnoreCase), $"Set {SoakVariable} to true, with {EngineVariable}, {ResultsVariable} and {HarnessDatabaseVariable}, to run the soak.");
            // One engine a run, since the harness database names one database.
            var engine = Environment.GetEnvironmentVariable(EngineVariable);
            Assert.False(string.IsNullOrEmpty(engine), $"Set {EngineVariable} to the engine the soak runs on.");
            Assert.SkipWhen(string.Equals(engine, provider, StringComparison.OrdinalIgnoreCase) == false, $"{EngineVariable} picks {engine}.");
            var results = Environment.GetEnvironmentVariable(ResultsVariable);
            Assert.False(string.IsNullOrWhiteSpace(results), $"Set {ResultsVariable} to run the soak.");
            Directory.CreateDirectory(results);
            var allowed = Environment.GetEnvironmentVariable(HarnessDatabaseVariable);
            Assert.False(string.IsNullOrWhiteSpace(allowed), $"Set {HarnessDatabaseVariable} to run the soak.");
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var name = await connection.ExecuteScalarAsync<string>(provider == "SQLServer" ? "SELECT DB_NAME();" : "SELECT current_database();");
            Assert.False(string.Equals(name, "geotabadapterdb", StringComparison.OrdinalIgnoreCase), "The soak never runs against geotabadapterdb.");
            Assert.True(string.Equals(name, allowed, StringComparison.OrdinalIgnoreCase), $"The connection string reaches {name}, not {allowed}, which {HarnessDatabaseVariable} names.");
            return results;
        }

        // The three feeds and both location services, at their shortest interval, with the batch manifest on.
        static IReadOnlyDictionary<string, string> AdapterSettings(string provider) => new Dictionary<string, string>
        {
            ["DatabaseSettings:DatabaseProviderType"] = provider,
            ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true",
            ["AppSettings:Feeds:LogRecord:EnableLogRecordFeed"] = "true",
            ["AppSettings:Feeds:StatusData:EnableStatusDataFeed"] = "true",
            ["AppSettings:Feeds:FaultData:EnableFaultDataFeed"] = "true",
            ["AppSettings:DataEnhancementServices:StatusData:EnableStatusDataLocationService"] = "true",
            ["AppSettings:DataEnhancementServices:StatusData:StatusDataLocationServiceExecutionIntervalSeconds"] = "2",
            ["AppSettings:DataEnhancementServices:FaultData:EnableFaultDataLocationService"] = "true",
            ["AppSettings:DataEnhancementServices:FaultData:FaultDataLocationServiceExecutionIntervalSeconds"] = "2",
        };

        static Geotab.Checkmate.ObjectModel.Device SoakDevice(int device, DateTime keyStart)
        {
            var geotabDevice = Geotab.Checkmate.ObjectModel.Device.FromSerialNumber($"G97900{device:D6}");
            geotabDevice.Id = Id.Create(FirstDeviceId + device);
            geotabDevice.Name = $"gcap soak {device}";
            geotabDevice.ActiveFrom = keyStart.AddDays(-30);
            geotabDevice.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            geotabDevice.Groups = [];
            return geotabDevice;
        }

        static Diagnostic SoakDiagnostic => new DataDiagnostic
        {
            Id = Id.Create(DiagnosticGuid),
            Name = "gcap soak",
            Code = 7790,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(new Guid("79a1c0de-0000-0000-0002-000000000002")), "gcap soak unit"),
            Controller = NoController.Value,
        };

        static Task<long> UnlocatedAsync(DbConnection admin, string provider) => admin.ExecuteScalarAsync<long>(
            $"SELECT (SELECT COUNT(*) FROM {TableName(provider, "StatusDataLocations2")} WHERE {Quote(provider, "LongLatProcessed")} = {(provider == "SQLServer" ? "0" : "false")}) + (SELECT COUNT(*) FROM {TableName(provider, "FaultDataLocations2")} WHERE {Quote(provider, "LongLatProcessed")} = {(provider == "SQLServer" ? "0" : "false")});", commandTimeout: 0);

        // What the publisher still has to do: manifest rows, unfinished runs, purge summaries, writer gaps or a pending
        // cycle; empty when it has drained.
        static async Task<string> PendingAsync(DbConnection admin, string provider, Func<string, string> gcap)
        {
            var state = Quote(provider, "State");
            var (manifest, runs, summaries, gaps, cycles) = await admin.QuerySingleAsync<(long, long, long, long, long)>(
                $"SELECT (SELECT COUNT(*) FROM {gcap("BatchManifest")}), (SELECT COUNT(*) FROM {gcap("ExportRun")} WHERE {state} IN (@Registered, @Running)), (SELECT COUNT(*) FROM {gcap("PurgeSummary")}), (SELECT COUNT(*) FROM {gcap("WriterGap")}), (SELECT COUNT(*) FROM {gcap("PendingCycle")});",
                new { Registered = (short)RunState.Registered, Running = (short)RunState.Running });
            return (manifest, runs, summaries, gaps, cycles) == (0, 0, 0, 0, 0) ? string.Empty : $"{manifest} manifest rows, {runs} unfinished runs, {summaries} purge summaries, {gaps} writer gaps, {cycles} pending cycles";
        }
    }
}
