using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The convergence world on a scratch adapter database: a copy of the adapter's own services, started as the adapter
    /// starts them and fed by the test (<see cref="AdapterServiceHost"/>), writing with the batch manifest on; the
    /// publisher, as a start builds it, publishing every table to a local folder (<see cref="PublishDatabaseWorld"/>); and
    /// the check between them (<see cref="ConvergenceCheck"/>). Its rows take test-only ids, GeotabIds and devices. It needs
    /// a clean slate (no writer status, manifest, purge summary or writer gap rows) and puts back every row it and the
    /// services touched, the tracking rows the services' tracker inserts included.
    /// </summary>
    sealed class ConvergenceWorld : IAsyncDisposable
    {
        /// <summary>The first id of the world's StatusData2 rows.</summary>
        public const long FirstStatusDataId = 7_700_000_100_000;

        /// <summary>The first id of the world's FaultData2 rows.</summary>
        public const long FirstFaultDataId = 7_700_000_150_000;

        /// <summary>The first version of the world's audit entries, which scopes AuditLogs2's rows.</summary>
        public const long FirstAuditVersion = 7_700_000_000;

        /// <summary>The base of the world's reference objects' ids: each kind takes its own hundred above it.</summary>
        public const long FirstReferenceId = 7_700_000_400;

        /// <summary>
        /// The duty status availability service's interval, its least: it reads MyGeotab again only once this much wall
        /// time has passed.
        /// </summary>
        public const int DutyStatusAvailabilityIntervalSeconds = 2;

        // The publisher's snapshot interval for every table exported whole, its least, so a scenario can take the next
        // snapshots by moving the publisher's clock.
        const int SnapshotIntervalMinutes = 1;

        /// <summary>The world's diagnostic's GUID.</summary>
        public static readonly Guid DiagnosticGuid = new("6f0e2a1c-39b2-4c55-9a1e-0d4f5c6b7a81");

        // Each published table that has a DeviceId, and the tables beside them that the services write per device, in an
        // order the foreign keys allow.
        static readonly string[] DeviceTables =
        [
            "StatusDataLocations2", "FaultDataLocations2", "StatusData2", "FaultData2", "BinaryData2", "Trips2", "EntityMetadata2",
            "ChargeEvents2", "DriverChanges2", "DutyStatusLogs2", "ExceptionEvents2", "FuelAndEnergyUsed2", "ShipmentLogs2", "DVIRLogs2",
            "DeviceStatusInfo2",
        ];

        // The tables the reference services merge, and DiagnosticIds2 beside Diagnostics2, children first. Their merges
        // change rows in place, and a refresh marks deleted every row it didn't stage but the scripts' sentinels, so the
        // world keeps a copy of each row there before and puts every one back.
        static readonly string[] ReferenceTables = ["DiagnosticIds2", "Diagnostics2", "Devices2", "Groups2", "Rules2", "Users2", "Zones2", "ZoneTypes2"];

        // The tables the merging services write, which a scenario checks by its devices, or whole where a table has none, so
        // they start empty.
        static readonly string[] MergedTables =
        [
            "ChargeEvents2", "DriverChanges2", "DutyStatusLogs2", "DVIRLogs2", "DVIRDefects2", "DVIRDefectRemarks2", "ExceptionEvents2",
            "FuelAndEnergyUsed2", "ShipmentLogs2", "Trips2", "DeviceStatusInfo2", "DutyStatusAvailabilities2",
        ];

        readonly Dictionary<Type, long> feedVersions = [];
        readonly List<string> sourceRows = [];
        readonly List<AdapterServiceHost> copies = [];
        readonly HashSet<string> machines = new(StringComparer.Ordinal) { AdapterServiceHost.MachineName };
        bool secondInstall;
        readonly Dictionary<string, List<IDictionary<string, object>>> referenceRows = [];
        DbConnection admin;
        List<IDictionary<string, object>> tracking;
        PublishCycle cycle;
        IAdapterDatabaseConnectionInfoContainer connectionInfo;
        Dictionary<string, string> adapterSettings;
        IReadOnlyDictionary<string, string> publisherSettings;

        ConvergenceWorld()
        {
        }

        public string Provider { get; private init; }

        /// <summary>The adapter's services.</summary>
        public AdapterServiceHost Adapter { get; private set; }

        /// <summary>The publisher's side.</summary>
        public PublishDatabaseWorld Publisher { get; private set; }

        /// <summary>The world's own connection to the scratch database, for a test that changes it behind the services.</summary>
        public DbConnection Admin => admin;

        static CancellationToken Token => TestContext.Current.CancellationToken;

        string Q(string name) => Quote(Provider, name);

        string Gcap(string table) => Provider == "SQLServer" ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";

        // Npgsql takes a list as one array; Dapper spreads it into SQL Server's IN.
        string In(string parameter) => Provider == "SQLServer" ? $"IN {parameter}" : $"= ANY({parameter})";

        /// <summary>
        /// The world on <paramref name="provider"/>'s scratch database, with the test devices and diagnostic in place and
        /// the adapter's services started with <paramref name="adapterSettings"/> over the world's own: the batch manifest
        /// on, and every feed and location service enabled. The publisher publishes to <paramref name="destination"/>: a
        /// local folder, or the S3 or ADLS Gen2 fake (<see cref="PublishDatabaseWorld.CreateAsync"/>).
        /// </summary>
        public static async Task<ConvergenceWorld> CreateAsync(string provider, string root, IReadOnlyDictionary<string, string> adapterSettings = null, IReadOnlyDictionary<string, string> publisherSettings = null, string destination = "Local", bool secondInstall = false)
        {
            var world = new ConvergenceWorld { Provider = provider, publisherSettings = publisherSettings ?? new Dictionary<string, string>(), secondInstall = secondInstall };
            world.admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider, secondInstall);
            world.connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider, secondInstall);
            try
            {
                // The worlds write rows from the day before ReadPlanScenario's day, and some at the current time.
                await PartitionCoverage.SkipUnlessPostgreSqlPartitionsCoverAsync(world.admin, null, ReadPlanScenario.Day.AddDays(-1), DateTime.UtcNow);
                await world.PrepareAsync(root, destination);
                world.adapterSettings = new Dictionary<string, string>
                {
                    ["DatabaseSettings:DatabaseProviderType"] = provider,
                    ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true",
                    ["AppSettings:Feeds:AuditLog:EnableAuditLogFeed"] = "true",
                    ["AppSettings:Feeds:BinaryData:EnableBinaryDataFeed"] = "true",
                    ["AppSettings:Feeds:ChargeEvent:EnableChargeEventFeed"] = "true",
                    ["AppSettings:Feeds:DeviceStatusInfo:EnableDeviceStatusInfoFeed"] = "true",
                    ["AppSettings:Feeds:DutyStatusAvailability:EnableDutyStatusAvailabilityFeed"] = "true",
                    ["AppSettings:Feeds:DutyStatusAvailability:DutyStatusAvailabilityFeedIntervalSeconds"] = DutyStatusAvailabilityIntervalSeconds.ToString(CultureInfo.InvariantCulture),
                    ["AppSettings:Feeds:DriverChange:EnableDriverChangeFeed"] = "true",
                    ["AppSettings:Feeds:DutyStatusLog:EnableDutyStatusLogFeed"] = "true",
                    ["AppSettings:Feeds:DVIRLog:EnableDVIRLogFeed"] = "true",
                    ["AppSettings:Feeds:ExceptionEvent:EnableExceptionEventFeed"] = "true",
                    ["AppSettings:Feeds:FaultData:EnableFaultDataFeed"] = "true",
                    ["AppSettings:Feeds:FuelAndEnergyUsed:EnableFuelAndEnergyUsedFeed"] = "true",
                    ["AppSettings:Feeds:LogRecord:EnableLogRecordFeed"] = "true",
                    ["AppSettings:Feeds:ShipmentLog:EnableShipmentLogFeed"] = "true",
                    ["AppSettings:Feeds:StatusData:EnableStatusDataFeed"] = "true",
                    ["AppSettings:Feeds:Trip:EnableTripFeed"] = "true",
                    ["AppSettings:DataEnhancementServices:StatusData:EnableStatusDataLocationService"] = "true",
                    ["AppSettings:DataEnhancementServices:StatusData:StatusDataLocationServiceExecutionIntervalSeconds"] = "2",
                    ["AppSettings:DataEnhancementServices:StatusData:StatusDataLocationServiceBufferMinutes"] = "10",
                    ["AppSettings:DataEnhancementServices:FaultData:EnableFaultDataLocationService"] = "true",
                    ["AppSettings:DataEnhancementServices:FaultData:FaultDataLocationServiceExecutionIntervalSeconds"] = "2",
                    ["AppSettings:DataEnhancementServices:FaultData:FaultDataLocationServiceBufferMinutes"] = "10",
                };
                await world.RestartAdapterAsync(adapterSettings);
                await world.WriteDevicesAndDiagnosticAsync();
                return world;
            }
            catch
            {
                await world.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Stops the adapter's services, if they run, and starts a new copy of them with <paramref name="settings"/> over the
        /// world's own, as an adapter restarted with its configuration changed: each service records its writer status and
        /// refreshes its tracking row again. Later calls build on the settings of earlier ones.
        /// </summary>
        public async Task RestartAdapterAsync(IReadOnlyDictionary<string, string> settings = null)
        {
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                adapterSettings[key] = value;
            }
            if (Adapter != null)
            {
                await Adapter.DisposeAsync();
                Adapter = null;
            }
            Adapter = AdapterServiceHost.Create(connectionInfo, adapterSettings);
            await Adapter.StartAdapterAsync();
        }

        /// <summary>
        /// Stops the adapter's services as a crashed copy stops: no clean stop is recorded. <see cref="RestartAdapterAsync"/>
        /// starts them again.
        /// </summary>
        public async Task CrashAdapterAsync()
        {
            await Adapter.DisposeAsync();
            Adapter = null;
        }

        /// <summary>
        /// Starts another copy of the adapter's services, on <paramref name="machineName"/>, with <paramref name="settings"/>
        /// over the world's own, as a second machine of a distributed deployment: its own writer status rows, feeders and
        /// cachers. The test feeds it through <see cref="FeedAsync"/>; the world disposes it, if the test hasn't, and deletes
        /// its writer status rows.
        /// </summary>
        public async Task<AdapterServiceHost> StartAdapterCopyAsync(string machineName, IReadOnlyDictionary<string, string> settings)
        {
            var merged = new Dictionary<string, string>(adapterSettings);
            foreach (var (key, value) in settings)
            {
                merged[key] = value;
            }
            var copy = AdapterServiceHost.Create(connectionInfo, merged, machineName);
            copies.Add(copy);
            machines.Add(machineName);
            await copy.StartAdapterAsync();
            return copy;
        }

        /// <summary>
        /// The world's settings that switch a feed or a location service on, each switched off but <paramref name="kept"/>:
        /// for a copy that runs that one service of them.
        /// </summary>
        public IReadOnlyDictionary<string, string> EveryFeedOffBut(string kept) => adapterSettings
            .Where(setting => (setting.Key.StartsWith("AppSettings:Feeds:", StringComparison.Ordinal) || setting.Key.StartsWith("AppSettings:DataEnhancementServices:", StringComparison.Ordinal)) && setting.Key.Contains(":Enable", StringComparison.Ordinal))
            .ToDictionary(setting => setting.Key, setting => setting.Key == kept ? "true" : "false", StringComparer.Ordinal);

        // The test devices and diagnostic, through their own services.
        async Task WriteDevicesAndDiagnosticAsync()
        {
            Adapter.Cacher<Geotab.Checkmate.ObjectModel.Device>().Stage(Enumerable.Range(1, DeviceCount).Select(number => DeviceOf(number)));
            await StepAsync<DeviceProcessor2>();
            Adapter.Cacher<Diagnostic>().Stage([TestDiagnostic]);
            await StepAsync<DiagnosticProcessor2>();
        }

        /// <summary>
        /// The adapter's clear, as far as the world's rows go, as an operator runs it: the adapter's services and the
        /// publisher stopped, <c>gcap</c>'s reset called as the clear script calls it, then every row the world wrote
        /// deleted, the reference tables left as the scripts made them. The services start again, and write the test
        /// devices and diagnostic again; the publisher's next start begins a new generation. The tracking rows stay, which
        /// the clear script deletes: the world puts them back by id when it's done.
        /// </summary>
        public async Task ClearAdapterDatabaseAsync()
        {
            await Adapter.DisposeAsync();
            Adapter = null;
            cycle = null;
            await Publisher.AssertTheResetDeletesOnlyTheWorldsAsync();
            await admin.ExecuteAsync(Provider == "SQLServer" ? "EXEC [gcap].[spResetForAdapterClear];" : "SELECT gcap.\"fnResetForAdapterClear\"();");
            await FinishTheClearAsync();
        }

        /// <summary>
        /// The adapter's clear after its first step, for a test that called <c>gcap</c>'s reset itself, with the adapter's
        /// services stopped: every row the world wrote deleted, and the services started again, which write the test
        /// devices and diagnostic again. A publisher still running carries on.
        /// </summary>
        public async Task FinishTheClearAsync()
        {
            Assert.True(Adapter == null, "The adapter's services run: stop them before clearing the database.");
            await DeleteWorldRowsAsync();
            await RestartAdapterAsync();
            await WriteDevicesAndDiagnosticAsync();
        }

        /// <summary>
        /// The adapter's clear as an old copy of the clear script runs it, without <c>gcap</c>'s reset, the publisher left
        /// running: the adapter's services stopped cleanly; every row the world wrote deleted; the world's
        /// MyGeotabVersionInfo2 rows deleted and written again, so the oldest is later and the clear fingerprint differs;
        /// and every tracking row deleted. The services start again: their tracker writes each service's tracking row anew,
        /// which no copy announced, so each service's start records a writer gap for each of its streamed tables; they
        /// write the test devices and diagnostic again. The world puts the tracking rows back when it's done.
        /// </summary>
        public async Task ClearWithoutTheResetAsync()
        {
            var names = sourceRows.Distinct(StringComparer.Ordinal).ToList();
            Assert.True(names.Count != 0, "The world wrote no MyGeotabVersionInfo2 row: write one before the first publish, so the publisher records a clear fingerprint.");
            await Adapter.StopCleanlyAsync();
            Adapter = null;
            await DeleteWorldRowsAsync();
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "MyGeotabVersionInfo2")} WHERE {Q("DatabaseName")} {In("@Names")}; DELETE FROM {TableName(Provider, "OServiceTracking2")};", new { Names = names.ToArray() });
            sourceRows.Clear();
            foreach (var name in names)
            {
                await WriteSourceRowAsync(name);
            }
            await RestartAdapterAsync();
            await WriteDevicesAndDiagnosticAsync();
        }

        // Every row the world and the services wrote to the adapter's tables, and the reference tables put back.
        async Task DeleteWorldRowsAsync()
        {
            var devices = new { FirstDevice = FirstDeviceId, EndDevice = FirstDeviceId + DeviceCount };
            // The DVIR logs' defects and remarks, which have no DeviceId, through their logs.
            var logs = $"SELECT {Q("id")} FROM {TableName(Provider, "DVIRLogs2")} WHERE {Q("DeviceId")} >= @FirstDevice AND {Q("DeviceId")} < @EndDevice";
            var defects = $"SELECT {Q("id")} FROM {TableName(Provider, "DVIRDefects2")} WHERE {Q("DVIRLogId")} IN ({logs})";
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "DVIRDefectRemarks2")} WHERE {Q("DVIRDefectId")} IN ({defects}); DELETE FROM {TableName(Provider, "DVIRDefects2")} WHERE {Q("DVIRLogId")} IN ({logs});", devices);
            foreach (var table in DeviceTables)
            {
                await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, table)} WHERE {Q("DeviceId")} >= @FirstDevice AND {Q("DeviceId")} < @EndDevice;", devices);
            }
            // Keyed by driver: the world's drivers are its users.
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "DutyStatusAvailabilities2")} WHERE {Q("DriverId")} BETWEEN @First AND @Last;", new { First = FirstReferenceId, Last = FirstReferenceId + 999 });
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "AuditLogs2")} WHERE {Q("Version")} BETWEEN @First AND @Last;", new { First = FirstAuditVersion, Last = FirstAuditVersion + 999_999 });
            await AdapterTablesDatabaseSupport.CleanUpAsync(admin, Provider);
            foreach (var (table, rows) in referenceRows)
            {
                await RestoreAsync(table, rows);
            }
        }

        async Task PrepareAsync(string root, string destination)
        {
            var leftovers = await admin.ExecuteScalarAsync<long>($"SELECT (SELECT COUNT(*) FROM {Gcap("WriterStatus")}) + (SELECT COUNT(*) FROM {Gcap("BatchManifest")}) + (SELECT COUNT(*) FROM {Gcap("PurgeSummary")}) + (SELECT COUNT(*) FROM {Gcap("WriterGap")});");
            Assert.True(leftovers == 0, "The scratch database holds writer status, manifest, purge summary or writer gap rows: clean it before running the convergence tests.");
            foreach (var table in MergedTables)
            {
                var rows = await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, table)};");
                Assert.True(rows == 0, $"{table} holds {rows} row(s): clean it before running the convergence tests.");
            }
            // Every tracking row, since the services' tracker inserts one for each service that has none.
            tracking = (await admin.QueryAsync($"SELECT * FROM {TableName(Provider, "OServiceTracking2")};")).Cast<IDictionary<string, object>>().ToList();
            foreach (var table in ReferenceTables)
            {
                referenceRows[table] = (await admin.QueryAsync($"SELECT * FROM {TableName(Provider, table)};")).Cast<IDictionary<string, object>>().ToList();
                // Only the scripts' sentinel rows, whose ids are negative, so a table checked whole holds the scenario's rows.
                var others = referenceRows[table].Count(row => Convert.ToInt64(row["id"]) >= 0);
                Assert.True(others == 0, $"{table} holds {others} row(s) besides the scripts' own: clean it before running the convergence tests.");
            }
            Publisher = await PublishDatabaseWorld.CreateAsync(Provider, root, destination, secondInstall);
        }

        /// <summary>
        /// The world's diagnostic, which its status and fault data name.
        /// </summary>
        public static Diagnostic TestDiagnostic => new DataDiagnostic
        {
            Id = Id.Create(DiagnosticGuid),
            Name = "gcap convergence test",
            Code = 7701,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(new Guid("77000000-0000-0000-0002-000000000002")), "gcap unit"),
            Controller = NoController.Value,
        };

        /// <summary>
        /// Feeds <paramref name="entities"/> to <typeparamref name="TService"/> as its next batch, at the next feed version,
        /// and runs one iteration of it: the world's adapter's, or <paramref name="copy"/>'s.
        /// </summary>
        public async Task FeedAsync<TService, TEntity>(IEnumerable<TEntity> entities, AdapterServiceHost copy = null) where TService : BackgroundService where TEntity : class, IEntity
        {
            var version = feedVersions.GetValueOrDefault(typeof(TService), 1_000) + 1;
            feedVersions[typeof(TService)] = version;
            var adapter = copy ?? Adapter;
            adapter.Feeder<TEntity>().Enqueue(entities, version);
            await adapter.Service<TService>().StepAsync();
        }

        /// <summary>
        /// Runs one iteration of <typeparamref name="TService"/>.
        /// </summary>
        public Task StepAsync<TService>() where TService : BackgroundService => Adapter.Service<TService>().StepAsync();

        /// <summary>
        /// Runs the publisher's cycles until one finds nothing to do: one publisher until <see cref="RestartPublisher"/>,
        /// every table switched on, no history unless the world's publisher settings say otherwise, and each table exported
        /// whole snapshotted every minute of the publisher's clock.
        /// </summary>
        public async Task PublishAsync()
        {
            for (var cycles = 0; await PublishOneCycleAsync() != CycleOutcome.NothingToDo; cycles++)
            {
                Assert.True(cycles < 10, "The publisher kept finding work.");
            }
        }

        /// <summary>
        /// Runs one of the publisher's cycles, starting the publisher first if it isn't running.
        /// </summary>
        public Task<CycleOutcome> PublishOneCycleAsync()
        {
            if (cycle == null)
            {
                Faults = new TestCycleFaults();
                cycle = Publisher.Start(Faults, PublisherStartSettings(), streamTargetBytes: StreamTargetBytes);
            }
            return cycle.RunAsync(Token);
        }

        /// <summary>
        /// The fault points the running publisher has reached, since it started.
        /// </summary>
        public TestCycleFaults Faults { get; private set; }

        /// <summary>
        /// Every stream's target file size, in bytes, for the publishers started from now on; the settings' when null.
        /// </summary>
        public long? StreamTargetBytes { get; set; }

        /// <summary>
        /// Drops the running publisher, as a process stopped between two cycles: the next cycle starts a new one on the same
        /// database and destination, which carries on from the state the last one committed.
        /// </summary>
        public void RestartPublisher() => cycle = null;

        /// <summary>
        /// Writes the MyGeotabVersionInfo2 row an adapter writes when it first connects, naming the MyGeotab database
        /// <paramref name="sourceName"/> (the scratch databases have none), and has the publishers started from now on
        /// carry the source name their start reads from it, through the publisher's own reader. Before the first
        /// publish: the row's time is the clear fingerprint the first start records. The world deletes the row when done.
        /// </summary>
        public async Task WriteSourceRowAsync(string sourceName)
        {
            var columns = new[] { "DatabaseName", "Server", "DatabaseVersion", "ApplicationBuild", "ApplicationBranch", "ApplicationCommit", "GoTalkVersion", "RecordCreationTimeUtc" };
            var now = Provider == "SQLServer" ? "SYSUTCDATETIME()" : "(clock_timestamp() AT TIME ZONE 'UTC')";
            await admin.ExecuteAsync($"INSERT INTO {TableName(Provider, "MyGeotabVersionInfo2")} ({string.Join(", ", columns.Select(Q))}) VALUES (@Name, 'gcap', 'gcap', 'gcap', 'gcap', 'gcap', 'gcap', {now});", new { Name = sourceName });
            sourceRows.Add(sourceName);
            Publisher.SourceName = await SourceNameReader.ReadAsync(admin, null, GcapDatabaseTestSupport.ProviderType(Provider), Token);
        }

        /// <summary>
        /// Drops the running publisher and runs one cycle of a new one that crashes at <paramref name="point"/>, as a process
        /// killed there; the next cycle starts another, which recovers from what the crash left.
        /// </summary>
        public async Task CrashOneCycleAsync(FaultPoint point)
        {
            cycle = null;
            var crashing = Publisher.Start(new TestCycleFaults { CrashAt = point }, PublisherStartSettings(), streamTargetBytes: StreamTargetBytes);
            Assert.Equal(point, (await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.RunAsync(Token))).Point);
        }

        // Every table switched on, each table exported whole snapshotted every minute, the world's settings over them.
        Dictionary<string, string> PublisherStartSettings()
        {
            var settings = TableDeclarations.All.ToDictionary(table => $"PublisherSettings:Tables:{table.TableName}", _ => "true");
            foreach (var table in TableDeclarations.All.Where(table => table.TableClass == PublishedTableClass.FullExport))
            {
                settings[$"PublisherSettings:Snapshots:IntervalMinutes:{table.TableName}"] = SnapshotIntervalMinutes.ToString(CultureInfo.InvariantCulture);
            }
            foreach (var (key, value) in publisherSettings)
            {
                settings[key] = value;
            }
            return settings;
        }

        /// <summary>
        /// Moves every manifest row's creation back <paramref name="days"/> days, as batches nothing consumed for that long:
        /// the safety net ages them by that time, against the database's clock.
        /// </summary>
        public Task AgeManifestAsync(int days) => admin.ExecuteAsync(Provider == "SQLServer"
            ? $"UPDATE {Gcap("BatchManifest")} SET [RecordCreationTimeUtc] = DATEADD(day, -@Days, [RecordCreationTimeUtc]);"
            : $"UPDATE {Gcap("BatchManifest")} SET \"RecordCreationTimeUtc\" = \"RecordCreationTimeUtc\" - make_interval(days => @Days);", new { Days = days });

        /// <summary>
        /// The ids of the manifest rows, in order, as the adapter wrote them and the publisher left them.
        /// </summary>
        public async Task<List<long>> ReadManifestIdsAsync() => (await admin.QueryAsync<long>($"SELECT {Q("id")} FROM {Gcap("BatchManifest")} ORDER BY {Q("id")};")).ToList();

        /// <summary>
        /// Lets a location intent's hold pass (the settled rule's ten minutes, on the publisher's clock), then publishes.
        /// </summary>
        public async Task SettleLocationsAndPublishAsync()
        {
            Publisher.Clock.Advance(TimeSpan.FromMinutes(11));
            await PublishAsync();
        }

        /// <summary>
        /// Lets the snapshot interval pass on the publisher's clock, so the next cycles snapshot every table exported
        /// whole again, then publishes.
        /// </summary>
        public async Task SnapshotAndPublishAsync()
        {
            Publisher.Clock.Advance(TimeSpan.FromMinutes(SnapshotIntervalMinutes + 1));
            await PublishAsync();
        }

        /// <summary>
        /// Asserts that nothing waits: no manifest entry or location intent unconsumed, no run unfinished, no purge summary
        /// or writer gap waiting for a repair, no cycle pending. A scenario that leaves one fails here, by name.
        /// </summary>
        public async Task AssertNothingPendingAsync()
        {
            var manifest = (await admin.QueryAsync<(string, long)>($"SELECT {Q("TableName")}, COUNT(*) FROM {Gcap("BatchManifest")} GROUP BY {Q("TableName")};")).ToList();
            Assert.True(manifest.Count == 0, $"Manifest rows wait unconsumed: {string.Join(", ", manifest.Select(row => $"{row.Item1} {row.Item2}"))}.");
            var runs = await Publisher.ReadUnfinishedRunsAsync();
            Assert.True(runs.Count == 0, $"Runs are unfinished: {string.Join(", ", runs.Select(run => $"{run.TableName} {run.RunNumber}"))}.");
            var waiting = await admin.QuerySingleAsync<(long, long, long)>($"SELECT (SELECT COUNT(*) FROM {Gcap("PurgeSummary")}), (SELECT COUNT(*) FROM {Gcap("WriterGap")}), (SELECT COUNT(*) FROM {Gcap("PendingCycle")});");
            Assert.True(waiting == (0, 0, 0), $"Waiting: {waiting.Item1} purge summaries, {waiting.Item2} writer gaps, {waiting.Item3} pending cycles.");
        }

        /// <summary>
        /// Asserts the manifest as the processors wrote it, before a publish consumes it: each insert-only table's entries
        /// count, in all, the rows its batches wrote for the world (its devices, or its audit versions); the location
        /// tables, whose unlocated rows the status and fault data batches wrote, have no entry yet; and though the batches
        /// wrote EntityMetadata2 rows, no entry names that table, which is never published.
        /// </summary>
        public async Task AssertTheManifestCountsTheInsertOnlyRowsAsync()
        {
            var counted = (await admin.QueryAsync<(string Table, long Rows)>($"SELECT {Q("TableName")}, SUM({Q("RecordCount")}) FROM {Gcap("BatchManifest")} GROUP BY {Q("TableName")};"))
                .ToDictionary(row => row.Table, row => row.Rows, StringComparer.Ordinal);
            var devices = new { FirstDevice = FirstDeviceId, EndDevice = FirstDeviceId + DeviceCount };
            Task<long> CountByDeviceAsync(string table) => admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, table)} WHERE {Q("DeviceId")} >= @FirstDevice AND {Q("DeviceId")} < @EndDevice;", devices);
            var written = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["LogRecords2"] = await CountByDeviceAsync("LogRecords2"),
                ["StatusData2"] = await CountByDeviceAsync("StatusData2"),
                ["FaultData2"] = await CountByDeviceAsync("FaultData2"),
                ["BinaryData2"] = await CountByDeviceAsync("BinaryData2"),
                ["AuditLogs2"] = await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, "AuditLogs2")} WHERE {Q("Version")} BETWEEN @First AND @Last;", new { First = FirstAuditVersion, Last = FirstAuditVersion + 999_999 }),
            };
            foreach (var (table, rows) in written)
            {
                Assert.True(rows > 0 && counted.GetValueOrDefault(table) == rows, $"{Provider} {table}: the manifest counts {counted.GetValueOrDefault(table)} row(s), the batches wrote {rows}.");
            }
            foreach (var table in new[] { "StatusDataLocations2", "FaultDataLocations2" })
            {
                Assert.True(await CountByDeviceAsync(table) > 0, $"{Provider} {table}: the batches wrote no unlocated rows to check.");
                Assert.False(counted.ContainsKey(table), $"{Provider} {table}: an entry before any location service ran.");
            }
            Assert.True(await CountByDeviceAsync("EntityMetadata2") > 0, $"{Provider}: the batches wrote no EntityMetadata2 rows to check.");
            Assert.False(counted.ContainsKey("EntityMetadata2"), $"{Provider}: the manifest names EntityMetadata2, which is never published.");
        }

        /// <summary>
        /// Asserts that <paramref name="table"/> converges within <paramref name="scope"/>, and that the scope holds at
        /// least <paramref name="atLeast"/> rows, so the check compared what the scenario wrote. The number compared.
        /// </summary>
        public async Task<int> AssertConvergedAsync(TableDeclaration table, ConvergenceScope scope, int atLeast)
        {
            Publisher.MirrorDestination();
            var compared = await ConvergenceCheck.AssertConvergedAsync(admin, Provider, Publisher.LocalRoot, table, scope);
            Assert.True(compared >= atLeast, $"{Provider} {table.TableName}: only {compared} row(s) compared, but the scenario wrote at least {atLeast}.");
            return compared;
        }

        /// <summary>
        /// The number of <paramref name="table"/>'s rows whose <paramref name="column"/> holds <paramref name="value"/>, for
        /// a scenario to show that a change it made reached the database.
        /// </summary>
        public Task<long> CountAsync(string table, string column, object value)
        {
            var parameters = new DynamicParameters();
            if (value is DateTime time)
            {
                parameters.AddDateTime("Value", time);
            }
            else
            {
                parameters.Add("Value", value);
            }
            return admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, table)} WHERE {Q(column)} = @Value;", parameters);
        }

        /// <summary>
        /// The number of <paramref name="table"/>'s rows whose <paramref name="column"/> isn't NULL, for a value the
        /// database resolves, such as a merge's lookup.
        /// </summary>
        public Task<long> CountNotNullAsync(string table, string column) =>
            admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, table)} WHERE {Q(column)} IS NOT NULL;");

        /// <summary>A Geotab device of the world's device <paramref name="number"/>, from 1, named <paramref name="name"/>.</summary>
        public static Geotab.Checkmate.ObjectModel.Device DeviceOf(int number, string name = null)
        {
            var device = Geotab.Checkmate.ObjectModel.Device.FromSerialNumber($"G9770000{number:D4}");
            device.Id = Id.Create(Device(number));
            device.Name = name ?? $"gcap convergence {number}";
            device.ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
            device.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            device.Groups = [];
            return device;
        }

        public async ValueTask DisposeAsync()
        {
            if (Adapter != null)
            {
                await Adapter.DisposeAsync();
            }
            foreach (var copy in copies)
            {
                await copy.DisposeAsync();
            }
            if (admin == null)
            {
                return;
            }
            await DeleteWorldRowsAsync();
            foreach (var sourceName in sourceRows)
            {
                await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "MyGeotabVersionInfo2")} WHERE {Q("DatabaseName")} = @Name;", new { Name = sourceName });
            }
            await admin.ExecuteAsync($"DELETE FROM {Gcap("WriterStatus")} WHERE {Q("MachineName")} {In("@Machines")}; DELETE FROM {Gcap("BatchManifest")};", new { Machines = machines.ToArray() });
            if (tracking != null)
            {
                await RestoreAsync("OServiceTracking2", tracking);
            }
            if (Publisher != null)
            {
                await Publisher.DisposeAsync();
            }
            await admin.DisposeAsync();
        }

        Task RestoreAsync(string table, IReadOnlyList<IDictionary<string, object>> rows) => AdapterTablesDatabaseSupport.RestoreRowsAsync(admin, Provider, table, rows);
    }
}
