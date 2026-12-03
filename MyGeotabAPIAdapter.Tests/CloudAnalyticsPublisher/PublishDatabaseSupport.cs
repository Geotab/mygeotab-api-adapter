using Dapper;
using Microsoft.Extensions.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's world on a scratch adapter database: <c>gcap</c>'s state and manifest and the adapter's tables in the
    /// database, read and written as the publisher's role on PostgreSQL, with a local destination and a working directory.
    /// The cycle is the factory's, as a start builds it; runs are a first start's, or registered through <c>gcap</c>'s
    /// state. It needs a clean slate for LogRecords2 (no manifest rows or purge summaries, no progress, nothing pending),
    /// and puts back every row it touched, another table's manifest entries it added included.
    /// </summary>
    sealed class PublishDatabaseWorld : IAsyncDisposable
    {
        const string BackupSchema = "gcap_test_backup";

        // The root of a fake destination's files, as a customer's prefix would be.
        const string FakePrefix = "geotab/analytics";

        // The tables a backup copies: all of gcap's but its version rows.
        static readonly string[] BackedUpTables = ["PublisherInstance", "PublisherLease", "MaintenanceRequest", "BatchManifest", "PurgeSummary", "WriterStatus", "WriterGap", "StreamProgress", "PublishedTable", "ExportRun", "PendingCycle", "PendingFile"];
        static readonly string[] IdentityTables = ["BatchManifest", "PurgeSummary", "WriterGap", "PendingFile"];
        readonly Dictionary<string, long?> backedUpIdentities = new(StringComparer.Ordinal);

        readonly List<(DateTime Key, DateTime Stamp, int Rows)> batches = [];
        readonly List<long> otherEntries = [];
        readonly List<(string Service, string Machine)> addedStatuses = [];
        DbConnection admin;
        IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;
        ReadGate gate;
        InstanceRow instance;
        HashSet<(string TableName, string ServiceId)> progressBefore;
        HashSet<(string TableName, int RunNumber)> runsBefore;
        HashSet<string> publishedBefore;
        HashSet<long> summariesBefore;
        HashSet<long> writerGapsBefore;
        Func<IReadOnlyDictionary<string, byte[]>> fakeFiles;
        int seeded;
        bool devicesSeeded;

        public string Provider { get; private init; }

        public string LocalRoot { get; private init; }

        public string WorkingDirectory { get; private init; }

        public IDestination Destination { get; private init; }

        /// <summary>
        /// The source name the publishers started from now on carry, as their start reads it from the database.
        /// </summary>
        public string SourceName { get; set; } = "fleet_db";

        public ObservableTimeProvider Clock { get; } = new();

        public List<long> RowIds { get; } = [];

        public List<long> EntryIds { get; } = [];

        bool IsSqlServer => Provider == "SQLServer";

        string Gcap(string table) => IsSqlServer ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";

        string Column(string column) => Quote(Provider, column);

        static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>
        /// The world on <paramref name="provider"/>'s scratch database, publishing to <paramref name="destination"/>: a
        /// local folder, or the S3 or ADLS Gen2 fake ("S3", "AdlsGen2"), whose files the world copies below
        /// <see cref="LocalRoot"/> before each read of the lake (<see cref="MirrorDestination"/>). With
        /// <paramref name="secondInstall"/>, on the engine's second scratch database (<see cref="GcapDatabaseTestSupport"/>).
        /// </summary>
        public static async Task<PublishDatabaseWorld> CreateAsync(string provider, string root, string destination = "Local", bool secondInstall = false)
        {
            var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            var localRoot = Path.Combine(folder, "lake");
            IDestination target;
            Func<IReadOnlyDictionary<string, byte[]>> fakeFiles = null;
            switch (destination)
            {
                case "Local":
                    target = new LocalDestination(localRoot, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
                    break;
                case "S3":
                    var store = new FakeS3("amzn-s3-demo-gcap-database-tests", "us-east-2");
                    target = new S3Destination(store.Client(), store.Bucket, FakePrefix, TimeProvider.System);
                    fakeFiles = () => store.Keys.Where(key => key.EndsWith(".parquet", StringComparison.Ordinal)).ToDictionary(key => key[(FakePrefix.Length + 1)..], store.ContentOf, StringComparer.Ordinal);
                    break;
                case "AdlsGen2":
                    var lake = new FakeAdlsGen2("gcapfakeaccount", "analytics");
                    target = lake.Destination(FakePrefix);
                    fakeFiles = () => lake.Files.Except(lake.TemporaryFiles).Where(path => path.EndsWith(".parquet", StringComparison.Ordinal)).ToDictionary(path => path[(FakePrefix.Length + 1)..], lake.ContentOf, StringComparer.Ordinal);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(destination), destination, "The destination is Local, S3 or AdlsGen2.");
            }
            var world = new PublishDatabaseWorld
            {
                Provider = provider,
                LocalRoot = localRoot,
                WorkingDirectory = Path.Combine(folder, "work"),
                Destination = target,
                fakeFiles = fakeFiles,
            };
            world.admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider, secondInstall);
            world.context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "SQLServer" ? null : "geotabpublisher_client", secondInstall: secondInstall, sqlServerUser: provider == "SQLServer" ? "geotabpublisher_client" : null);
            world.gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(world.context));
            world.gate.Open();
            await world.PrepareAsync();
            return world;
        }

        async Task PrepareAsync()
        {
            // A first start drops the purge summaries its runs cover, so none may be there to lose; nor a writer gap, which
            // a cycle's start would repair.
            var leftovers = await admin.ExecuteScalarAsync<long>($"SELECT (SELECT COUNT(*) FROM {Gcap("BatchManifest")} WHERE {Column("TableName")} = 'LogRecords2') + (SELECT COUNT(*) FROM {Gcap("PurgeSummary")} WHERE {Column("TableName")} = 'LogRecords2') + (SELECT COUNT(*) FROM {Gcap("WriterGap")} WHERE {Column("TableName")} = 'LogRecords2') + (SELECT COUNT(*) FROM {Gcap("PendingCycle")});");
            Assert.True(leftovers == 0, "The scratch database holds LogRecords2 manifest rows, purge summaries or writer gaps, or a pending cycle: clean it before running the publish cycle's database tests.");
            instance = await admin.QuerySingleAsync<InstanceRow>($"SELECT {Column("DestinationId")} AS DestinationId, {Column("SourceName")} AS SourceName, {Column("ClearFingerprintUtc")} AS ClearFingerprintUtc, {Column("PendingGeneration")} AS PendingGeneration, {Column("PendingGenerationToken")} AS PendingGenerationToken, {Column("PendingGenerationReason")} AS PendingGenerationReason, {Column("ResetPending")} AS ResetPending, {Column("LastResetUtc")} AS LastResetUtc, {Column("LastReexportRequestId")} AS LastReexportRequestId, {Column("LastAppliedLogNumber")} AS LastAppliedLogNumber FROM {Gcap("PublisherInstance")} WHERE {Column("id")} = 1;");
            progressBefore = (await admin.QueryAsync<(string, string)>($"SELECT {Column("TableName")}, {Column("ServiceId")} FROM {Gcap("StreamProgress")};")).ToHashSet();
            Assert.DoesNotContain(("LogRecords2", "LogRecordProcessor2"), progressBefore);
            runsBefore = (await admin.QueryAsync<(string, int)>($"SELECT {Column("TableName")}, {Column("RunNumber")} FROM {Gcap("ExportRun")};")).ToHashSet();
            // A row's last snapshot start decides when the table's next snapshot is due, so a catalog table's may not be there.
            publishedBefore = (await admin.QueryAsync<string>($"SELECT {Column("TableName")} FROM {Gcap("PublishedTable")};")).ToHashSet(StringComparer.Ordinal);
            Assert.True(TableDeclarations.All.All(table => publishedBefore.Contains(table.TableName) == false), "The scratch database holds a catalog table's published-table row: clean it before running the publish cycle's database tests.");
            summariesBefore = (await admin.QueryAsync<long>($"SELECT {Column("id")} FROM {Gcap("PurgeSummary")};")).ToHashSet();
            writerGapsBefore = (await admin.QueryAsync<long>($"SELECT {Column("id")} FROM {Gcap("WriterGap")};")).ToHashSet();
            await admin.ExecuteAsync($"UPDATE {Gcap("PublisherInstance")} SET {Column("DestinationId")} = NULL, {Column("SourceName")} = NULL, {Column("ClearFingerprintUtc")} = NULL, {Column("PendingGeneration")} = NULL, {Column("PendingGenerationToken")} = NULL, {Column("PendingGenerationReason")} = NULL, {Column("ResetPending")} = {(IsSqlServer ? "0" : "false")}, {Column("LastAppliedLogNumber")} = NULL WHERE {Column("id")} = 1;");
        }

        /// <summary>
        /// A LogRecords2 batch of <paramref name="rows"/> rows of the first test device, a minute apart from
        /// <paramref name="keyFrom"/>, stamped <paramref name="stamp"/>; written by <see cref="SeedAsync"/>.
        /// </summary>
        public void AddBatch(int rows, DateTime keyFrom, DateTime stamp) => batches.Add((keyFrom, stamp, rows));

        /// <summary>
        /// Inserts the rows of the batches added since the last call, then their manifest entries, as the adapter commits
        /// them; the first call inserts the test devices too.
        /// </summary>
        public async Task SeedAsync()
        {
            var added = batches.Skip(seeded).ToList();
            var rows = new List<IReadOnlyDictionary<string, object>>();
            var next = FirstRowId + RowIds.Count;
            foreach (var (key, stamp, count) in added)
            {
                for (var row = 0; row < count; row++)
                {
                    RowIds.Add(next);
                    rows.Add(ReadPlanScenario.LogRecord(next++, Device(1), key.AddMinutes(row), stamp));
                }
            }
            await InsertLogRecordsAsync(rows);
            seeded = batches.Count;
            foreach (var (key, stamp, count) in added)
            {
                EntryIds.Add(await AddManifestEntryAsync(ReadPlanScenario.Entry(0, count, stamp, key, key.AddMinutes(count - 1), GcapLocator.Window)));
            }
        }

        /// <summary>
        /// Inserts LogRecords2 rows of the first test device at <paramref name="keys"/>, stamped as the scenario's are, with no
        /// manifest entry: rows from before the stream began, which only a run reads. Their ids follow the rows before them.
        /// </summary>
        public async Task<List<long>> InsertRowsAsync(params DateTime[] keys)
        {
            Assert.True(seeded > 0, "Seed the batches, and so the test devices, before inserting rows of no batch.");
            return await InsertRowsAsync(keys.Select(key => (key, ReadPlanScenario.Stamp)).ToList());
        }

        /// <summary>
        /// Inserts LogRecords2 rows of the first test device, each at its key and stamp, with no manifest entry: the rows of
        /// batches the adapter's safety net purged, or of writes no entry announced. Their ids follow the rows before them.
        /// </summary>
        public async Task<List<long>> InsertRowsAsync(IReadOnlyList<(DateTime Key, DateTime Stamp)> rows)
        {
            var ids = rows.Select((_, index) => FirstRowId + RowIds.Count + index).ToList();
            await InsertLogRecordsAsync(rows.Select((row, index) => (IReadOnlyDictionary<string, object>)ReadPlanScenario.LogRecord(ids[index], Device(1), row.Key, row.Stamp)).ToList());
            RowIds.AddRange(ids);
            return ids;
        }

        /// <summary>
        /// Deletes the world's LogRecords2 rows <paramref name="ids"/>, as a restore of the adapter's tables from before
        /// they were written would.
        /// </summary>
        public async Task DeleteRowsAsync(IReadOnlyList<long> ids)
        {
            Assert.All(ids, id => Assert.Contains(id, RowIds));
            // Npgsql takes the list as one array; Dapper spreads it into SQL Server's IN.
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "LogRecords2")} WHERE {Column("id")} {(IsSqlServer ? "IN @Ids" : "= ANY(@Ids)")};", new { Ids = ids.ToArray() });
            RowIds.RemoveAll(id => ids.Contains(id));
        }

        // The world's first rows come with the test devices.
        async Task InsertLogRecordsAsync(IReadOnlyList<IReadOnlyDictionary<string, object>> rows)
        {
            if (devicesSeeded)
            {
                await AdapterTablesDatabaseSupport.InsertLogRecordsAsync(admin, Provider, rows);
            }
            else
            {
                await AdapterTablesDatabaseSupport.SeedAsync(admin, Provider, rows);
                devicesSeeded = true;
            }
        }

        /// <summary>
        /// Inserts DiagnosticIds2 rows under <paramref name="ids"/>, each after the Diagnostics2 row its key refers to, with
        /// test GeotabIds, which the world removes.
        /// </summary>
        public async Task InsertDiagnosticIdsAsync(params long[] ids)
        {
            foreach (var id in ids)
            {
                var geotabId = $"{OtherTablesDatabaseSupport.GeotabIdPrefix}-run-{id}";
                await OtherTablesDatabaseSupport.InsertAsync(admin, Provider, "Diagnostics2", new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["GeotabId"] = geotabId,
                    ["GeotabGUIDString"] = geotabId,
                    ["HasShimId"] = false,
                    ["DiagnosticName"] = "gcap run test",
                    ["DiagnosticSourceId"] = "gcap",
                    ["DiagnosticSourceName"] = "gcap",
                    ["DiagnosticUnitOfMeasureId"] = "gcap",
                    ["DiagnosticUnitOfMeasureName"] = "gcap",
                    ["EntityStatus"] = 1,
                    ["RecordLastChangedUtc"] = ReadPlanScenario.Stamp,
                });
                await OtherTablesDatabaseSupport.InsertAsync(admin, Provider, "DiagnosticIds2", new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["GeotabGUIDString"] = geotabId,
                    ["GeotabId"] = geotabId,
                    ["HasShimId"] = false,
                    ["RecordLastChangedUtc"] = ReadPlanScenario.Stamp,
                });
            }
        }

        /// <summary>
        /// Registers <paramref name="requests"/> through <c>gcap</c>'s state against the destination's marker, as the
        /// publisher does.
        /// </summary>
        public async Task<RegisteredRuns> RegisterAsync(params RunRequest[] requests)
        {
            var markers = new MarkerStore(Destination, PublisherService.PublisherVersion, Clock);
            var registrar = new RunRegistrar(new PublisherStateStore(context), new ManifestStore(context), markers, NoCycleFaults.Instance);
            return await registrar.RegisterAsync(await markers.ReadAsync(Token), requests, Token);
        }

        public Task<ManifestEntry> ReadManifestEntryAsync(long id) => new ManifestStore(context).ReadEntryAsync(id, Token);

        /// <summary>
        /// The runs registered since the world was created, by table and run number, from <c>gcap</c>'s rows.
        /// </summary>
        public async Task<List<(string TableName, int RunNumber, RunState State, long RecordsWritten, bool Completed, string ResumeAfter, long PositionTag, string Reason)>> ReadRunsAsync()
        {
            var rows = await admin.QueryAsync<RunRow>($"SELECT {Column("TableName")} AS TableName, {Column("RunNumber")} AS RunNumber, {Column("State")} AS State, {Column("RecordsWritten")} AS RecordsWritten, {Column("CompletedUtc")} AS CompletedUtc, {Column("ResumeAfter")} AS ResumeAfter, {Column("PositionTag")} AS PositionTag, {Column("Reason")} AS Reason FROM {Gcap("ExportRun")};");
            return rows
                .Where(row => runsBefore.Contains((row.TableName, row.RunNumber)) == false)
                .Select(row => (row.TableName, row.RunNumber, (RunState)row.State, row.RecordsWritten, row.CompletedUtc != null, row.ResumeAfter, row.PositionTag, row.Reason))
                .OrderBy(row => row.TableName, StringComparer.Ordinal)
                .ThenBy(row => row.RunNumber)
                .ToList();
        }

        /// <summary>
        /// A manifest entry of <paramref name="table"/>'s stream, recording <paramref name="recordCount"/> rows keyed from
        /// <paramref name="keyMin"/> to <paramref name="keyMax"/>, stamped as the scenario's are, with no row behind it: an
        /// entry of a switched-off table, whose rows no cycle reads. The world deletes it. Its id.
        /// </summary>
        public async Task<long> AddStreamEntryAsync(string table, int recordCount, DateTime? keyMin, DateTime? keyMax)
        {
            var stream = GcapStreamCatalog.GetByTableName(table);
            var locator = stream.TableClass == GcapTableClass.InsertOnlyFeed ? GcapLocator.Window : GcapLocator.None;
            var kind = stream.TableClass == GcapTableClass.Location ? GcapManifestEntry.LocationIntentEntryKind : GcapManifestEntry.BatchEntryKind;
            var id = await AddManifestEntryAsync(new ManifestEntry(0, table, stream.ServiceId, kind, null, recordCount, ReadPlanScenario.Stamp, ReadPlanScenario.Stamp, null, null, keyMin, keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), ReadPlanScenario.Stamp));
            otherEntries.Add(id);
            return id;
        }

        async Task<long> AddManifestEntryAsync(ManifestEntry entry)
        {
            var parameters = new DynamicParameters(new { entry.TableName, entry.ServiceId, entry.EntryKind, entry.FeedVersion, entry.RecordCount, LocatorKind = (short)entry.LocatorKind, entry.Locator })
                .AddDateTime("StampMin", entry.StampMin)
                .AddDateTime("StampMax", entry.StampMax)
                .AddDateTime("BracketMin", entry.BracketMin)
                .AddDateTime("BracketMax", entry.BracketMax)
                .AddDateTime("KeyMin", entry.KeyMin)
                .AddDateTime("KeyMax", entry.KeyMax);
            var columns = $"{Column("TableName")}, {Column("ServiceId")}, {Column("EntryKind")}, {Column("FeedVersion")}, {Column("RecordCount")}, {Column("StampMin")}, {Column("StampMax")}, {Column("BracketMin")}, {Column("BracketMax")}, {Column("KeyMin")}, {Column("KeyMax")}, {Column("LocatorKind")}, {Column("Locator")}";
            var values = "@TableName, @ServiceId, @EntryKind, @FeedVersion, @RecordCount, @StampMin, @StampMax, @BracketMin, @BracketMax, @KeyMin, @KeyMax, @LocatorKind, @Locator";
            var text = IsSqlServer
                ? $"INSERT INTO {Gcap("BatchManifest")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("BatchManifest")} ({columns}) VALUES ({values}) RETURNING \"id\";";
            return await admin.ExecuteScalarAsync<long>(text, parameters);
        }

        /// <summary>
        /// A fresh publisher's cycle, as a start builds it, with the crash tests' faults. Its first start registers no run:
        /// no history, and the unpartitioned tables, always exported whole, switched off; <paramref name="settings"/>
        /// replace any of its settings. It uploads <paramref name="uploadParallelism"/> files at once, and cuts its stream
        /// files at <paramref name="streamTargetBytes"/> when given.
        /// </summary>
        public PublishCycle Start(TestCycleFaults faults, IReadOnlyDictionary<string, string> settings = null, int uploadParallelism = CycleFinishSettings.DefaultUploadParallelism, long? streamTargetBytes = null)
        {
            var values = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = Provider,
                ["DatabaseSettings:DatabaseConnectionString"] = IsSqlServer ? "Server=db.example;Database=unused;User Id=publisher;Password=unused" : "Host=db.example;Database=unused;Username=publisher;Password=unused",
                ["PublisherSettings:Destination:Type"] = "Local",
                ["PublisherSettings:Destination:Local:RootPath"] = LocalRoot,
                ["PublisherSettings:WorkingDirectory"] = WorkingDirectory,
                ["PublisherSettings:InitialExport:From"] = "None",
            };
            foreach (var table in TableDeclarations.All.Where(table => table.PartitionKey == null))
            {
                values[$"PublisherSettings:Tables:{table.TableName}"] = "false";
            }
            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                values[key] = value;
            }
            var read = PublisherSettingsReader.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), WorkingDirectory);
            var factory = new PublishCycleFactory(read, context, gate, Clock) { Faults = faults, UploadParallelism = uploadParallelism, StreamTargetBytes = streamTargetBytes };
            return (PublishCycle)factory.Create(new PublishingContext(Destination, SourceName, PublisherService.PublisherVersion, DatabaseValidator.RequiredDatabaseVersion, GcapDatabaseTestSupport.ProviderType(Provider)));
        }

        public Task<MarkerRead> ReadMarkerAsync() => new MarkerStore(Destination, PublisherService.PublisherVersion, Clock).ReadAsync(Token);

        public Task<long> ReadCursorAsync(string table = "LogRecords2") => admin.ExecuteScalarAsync<long>($"SELECT {Column("LastConsumedId")} FROM {Gcap("StreamProgress")} WHERE {Column("TableName")} = @Table;", new { Table = table });

        public Task<DateTime?> ReadSkippedKeyAsync(string table) => admin.ExecuteScalarAsync<DateTime?>($"SELECT {Column("SkippedKeyMin")} FROM {Gcap("PublishedTable")} WHERE {Column("TableName")} = @Table;", new { Table = table });

        /// <summary>
        /// A purge summary, as the adapter's safety net writes one; its id.
        /// </summary>
        public Task<long> AddPurgeSummaryAsync(string table, string service, long firstId, long lastId, DateTime stampMin, DateTime stampMax, DateTime? keyMin, DateTime? keyMax, string keyRanges, int batches = 2, long rows = 400)
        {
            var parameters = new DynamicParameters(new { Table = table, Service = service, FirstId = firstId, LastId = lastId, Batches = batches, Rows = rows, KeyRanges = keyRanges })
                .AddDateTime("StampMin", stampMin)
                .AddDateTime("StampMax", stampMax)
                .AddDateTime("KeyMin", keyMin)
                .AddDateTime("KeyMax", keyMax);
            var columns = $"{Column("TableName")}, {Column("ServiceId")}, {Column("FirstManifestId")}, {Column("LastManifestId")}, {Column("BatchCount")}, {Column("RecordCountTotal")}, {Column("StampMin")}, {Column("StampMax")}, {Column("KeyMin")}, {Column("KeyMax")}, {Column("KeyRanges")}";
            const string values = "@Table, @Service, @FirstId, @LastId, @Batches, @Rows, @StampMin, @StampMax, @KeyMin, @KeyMax, @KeyRanges";
            return admin.ExecuteScalarAsync<long>(IsSqlServer
                ? $"INSERT INTO {Gcap("PurgeSummary")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("PurgeSummary")} ({columns}) VALUES ({values}) RETURNING {Column("id")};", parameters);
        }

        public Task<long> CountPurgeSummariesAsync(string table) => admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("PurgeSummary")} WHERE {Column("TableName")} = @Table;", new { Table = table });

        /// <summary>
        /// A writer gap, as a copy of the adapter starting with the switch on records one; its id.
        /// </summary>
        public Task<long> AddWriterGapAsync(string table, string service, string machine, DateTime? announcedUtc, DateTime unannouncedUtc)
        {
            var parameters = new DynamicParameters(new { Table = table, Service = service, Machine = machine })
                .AddDateTime("AnnouncedUtc", announcedUtc)
                .AddDateTime("UnannouncedUtc", unannouncedUtc);
            var columns = $"{Column("ServiceId")}, {Column("TableName")}, {Column("MachineName")}, {Column("AnnouncedUtc")}, {Column("UnannouncedUtc")}";
            const string values = "@Service, @Table, @Machine, @AnnouncedUtc, @UnannouncedUtc";
            return admin.ExecuteScalarAsync<long>(IsSqlServer
                ? $"INSERT INTO {Gcap("WriterGap")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("WriterGap")} ({columns}) VALUES ({values}) RETURNING {Column("id")};", parameters);
        }

        /// <summary>
        /// A writer status, as a copy of the adapter with the switch on keeps one, stopped at its last heartbeat, its
        /// heartbeat <paramref name="silentFor"/> before the database's clock.
        /// </summary>
        public Task AddStoppedWriterStatusAsync(string service, string machine, TimeSpan silentFor)
        {
            addedStatuses.Add((service, machine));
            var columns = $"{Column("ServiceId")}, {Column("MachineName")}, {Column("AdapterVersion")}, {Column("Enabled")}, {Column("StartedUtc")}, {Column("HeartbeatUtc")}, {Column("StoppedUtc")}, {Column("RecordLastChangedUtc")}";
            var heartbeat = IsSqlServer
                ? $"DATEADD(SECOND, -{(long)silentFor.TotalSeconds}, SYSUTCDATETIME())"
                : $"(clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '{(long)silentFor.TotalSeconds} seconds'";
            return admin.ExecuteAsync($"INSERT INTO {Gcap("WriterStatus")} ({columns}) VALUES (@Service, @Machine, '5.3.0.0', {(IsSqlServer ? "1" : "true")}, {heartbeat}, {heartbeat}, {heartbeat}, {heartbeat});", new { Service = service, Machine = machine });
        }

        /// <summary>
        /// The unfinished runs registered since the world was created, as the publisher's state reads them.
        /// </summary>
        public async Task<List<ExportRunRow>> ReadUnfinishedRunsAsync() =>
            (await new PublisherStateStore(context).ReadUnfinishedRunsAsync(Token)).Where(run => runsBefore.Contains((run.TableName, run.RunNumber)) == false).ToList();

        /// <summary>
        /// The retirement holds the adapter's utilities read for <paramref name="table"/>: each reason and its lowest key.
        /// </summary>
        public async Task<List<(string Reason, DateTime HoldFrom)>> ReadRetirementHoldsAsync(string table)
        {
            var rows = await admin.QueryAsync<(string, DateTime)>($"SELECT {Column("Reason")}, {Column("HoldFrom")} FROM {Gcap("RetirementHold")} WHERE {Column("TableName")} = @Table;", new { Table = table });
            return rows.Select(row => (row.Item1, row.Item2)).OrderBy(row => row.Item1, StringComparer.Ordinal).ToList();
        }

        public Task<DateTime?> ReadLastSnapshotStartedAsync(string table) => admin.ExecuteScalarAsync<DateTime?>($"SELECT {Column("LastSnapshotStartedUtc")} FROM {Gcap("PublishedTable")} WHERE {Column("TableName")} = @Table;", new { Table = table });

        /// <summary>
        /// Each catalog table's published-table row: its name and its switch, by name.
        /// </summary>
        public async Task<List<(string TableName, bool Enabled)>> ReadPublishedSwitchesAsync()
        {
            var rows = await admin.QueryAsync<(string, bool)>($"SELECT {Column("TableName")}, {Column("Enabled")} FROM {Gcap("PublishedTable")};");
            return rows.Where(row => TableDeclarations.All.Any(table => table.TableName == row.Item1)).OrderBy(row => row.Item1, StringComparer.Ordinal).ToList();
        }

        public Task<long> CountAsync(string table, string where = null) => admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap(table)}{(where == null ? string.Empty : " WHERE " + where)};");

        public Task<long> CountAdapterRowsAsync(string table) => admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {TableName(Provider, table)};");

        public Task<long?> ReadLastAppliedLogNumberAsync() => admin.ExecuteScalarAsync<long?>($"SELECT {Column("LastAppliedLogNumber")} FROM {Gcap("PublisherInstance")} WHERE {Column("id")} = 1;");

        public Task<PendingState> ReadPendingAsync() => new PublisherStateStore(context).ReadPendingAsync(Token);

        /// <summary>
        /// Backs up <c>gcap</c>'s tables but its version rows, as copies in a schema of their own, with the last value each
        /// identity issued, or that it has issued none; <see cref="RestoreGcapAsync"/> puts them back, the identities
        /// included, as a restore of that backup does. The adapter's tables aren't backed up: the tests that restore leave them as the backup found them.
        /// The world drops the copies.
        /// </summary>
        public async Task BackupGcapAsync()
        {
            await DropGcapBackupAsync();
            await admin.ExecuteAsync(IsSqlServer ? $"EXEC(N'CREATE SCHEMA [{BackupSchema}]');" : $"CREATE SCHEMA \"{BackupSchema}\";");
            foreach (var table in BackedUpTables)
            {
                await admin.ExecuteAsync(IsSqlServer ? $"SELECT * INTO [{BackupSchema}].[{table}] FROM [gcap].[{table}];" : $"CREATE TABLE \"{BackupSchema}\".\"{table}\" AS TABLE gcap.\"{table}\";");
            }
            backedUpIdentities.Clear();
            foreach (var table in IdentityTables)
            {
                // Null when the identity has issued nothing yet, as on a fresh database before any test has written the table.
                backedUpIdentities[table] = await admin.ExecuteScalarAsync<long?>(IsSqlServer
                    ? $"SELECT CAST(last_value AS bigint) FROM sys.identity_columns WHERE object_id = OBJECT_ID(N'[gcap].[{table}]');"
                    : $"SELECT pg_sequence_last_value(pg_get_serial_sequence('gcap.\"{table}\"', 'id')::regclass);");
            }
        }

        /// <summary>
        /// Puts <c>gcap</c>'s tables back as <see cref="BackupGcapAsync"/> copied them, whatever they hold now, and each
        /// identity back to its last value then, so it issues again the ids it issued since: one that had issued none
        /// issues its first id next.
        /// </summary>
        public async Task RestoreGcapAsync()
        {
            Assert.True(backedUpIdentities.Count == IdentityTables.Length, "Back gcap up before restoring it.");
            foreach (var table in BackedUpTables)
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap(table)};");
                if (IsSqlServer)
                {
                    var columns = string.Join(", ", await admin.QueryAsync<string>("SELECT QUOTENAME([name]) FROM sys.columns WHERE [object_id] = OBJECT_ID(@Table) ORDER BY [column_id];", new { Table = $"[gcap].[{table}]" }));
                    var identity = IdentityTables.Contains(table);
                    await admin.ExecuteAsync($"{(identity ? $"SET IDENTITY_INSERT [gcap].[{table}] ON; " : string.Empty)}INSERT INTO [gcap].[{table}] ({columns}) SELECT {columns} FROM [{BackupSchema}].[{table}];{(identity ? $" SET IDENTITY_INSERT [gcap].[{table}] OFF;" : string.Empty)}");
                }
                else
                {
                    await admin.ExecuteAsync($"INSERT INTO gcap.\"{table}\" SELECT * FROM \"{BackupSchema}\".\"{table}\";");
                }
            }
            foreach (var (table, last) in backedUpIdentities)
            {
                if (IsSqlServer)
                {
                    var (seed, increment, now) = await admin.QuerySingleAsync<(long, long, long?)>($"SELECT CAST(seed_value AS bigint), CAST(increment_value AS bigint), CAST(last_value AS bigint) FROM sys.identity_columns WHERE object_id = OBJECT_ID(N'[gcap].[{table}]');");
                    if (now == null)
                    {
                        // It has issued nothing since either, and a reseed now would give its first row the reseed's value.
                        continue;
                    }
                    // Rows have been inserted since the table was created, so the next value is the reseed's plus the
                    // increment: one that had issued none issues its seed next.
                    var reseed = last ?? seed - increment;
                    await admin.ExecuteAsync($"DBCC CHECKIDENT (N'[gcap].[{table}]', RESEED, {reseed.ToString(System.Globalization.CultureInfo.InvariantCulture)});");
                }
                else
                {
                    // A sequence set back uncalled at its start issues its start next, as one never called does.
                    await admin.ExecuteAsync(last is long value
                        ? $"SELECT setval(pg_get_serial_sequence('gcap.\"{table}\"', 'id'), {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}, true);"
                        : $"SELECT setval(s.seq, (SELECT seqstart FROM pg_sequence WHERE seqrelid = s.seq), false) FROM (SELECT pg_get_serial_sequence('gcap.\"{table}\"', 'id')::regclass AS seq) AS s;");
                }
            }
        }

        async Task DropGcapBackupAsync()
        {
            await admin.ExecuteAsync(IsSqlServer
                ? $"DECLARE @drop nvarchar(max) = N''; SELECT @drop += N'DROP TABLE [{BackupSchema}].' + QUOTENAME([name]) + N'; ' FROM sys.tables WHERE [schema_id] = SCHEMA_ID(N'{BackupSchema}'); EXEC sys.sp_executesql @drop; IF SCHEMA_ID(N'{BackupSchema}') IS NOT NULL EXEC(N'DROP SCHEMA [{BackupSchema}]');"
                : $"DROP SCHEMA IF EXISTS \"{BackupSchema}\" CASCADE;");
        }

        /// <summary>
        /// The adapter's clear, as far as the world's rows go: its LogRecords2 rows deleted, then <c>gcap</c>'s reset, called
        /// as the clear script calls it. The reset deletes every table's manifest rows, purge summaries, cursors and runs
        /// and the writers' records, so it isn't called while any of those it would delete isn't the world's.
        /// </summary>
        public async Task ClearAdapterDatabaseAsync()
        {
            var others = (await admin.QueryAsync<long>($"SELECT {Column("id")} FROM {Gcap("BatchManifest")} WHERE {Column("TableName")} <> 'LogRecords2';")).Where(id => otherEntries.Contains(id) == false).ToList();
            var writers = await admin.ExecuteScalarAsync<long>($"SELECT (SELECT COUNT(*) FROM {Gcap("WriterStatus")}) + (SELECT COUNT(*) FROM {Gcap("MaintenanceRequest")} WHERE {Column("RequestId")} IS NOT NULL);");
            Assert.True(others.Count == 0 && writers == 0 && progressBefore.Count == 0 && runsBefore.Count == 0 && summariesBefore.Count == 0 && writerGapsBefore.Count == 0, "The reset would delete rows the world didn't add (another table's manifest rows, cursors, runs, purge summaries, writer gaps or writer statuses, or a maintenance request): clean the scratch database before running the cleared cycle's database tests.");
            await admin.ExecuteAsync($"DELETE FROM {TableName(Provider, "LogRecords2")} WHERE {Column("DeviceId")} >= @FirstDevice AND {Column("DeviceId")} < @EndDevice;", new { FirstDevice = FirstDeviceId, EndDevice = FirstDeviceId + DeviceCount });
            await admin.ExecuteAsync(IsSqlServer ? "EXEC [gcap].[spResetForAdapterClear];" : "SELECT gcap.\"fnResetForAdapterClear\"();");
        }

        /// <summary>
        /// Asserts that <c>gcap</c>'s reset would delete no cursor, run, purge summary or writer gap from before the world
        /// began, and no open maintenance request: for a world whose clear covers every table's rows.
        /// </summary>
        public async Task AssertTheResetDeletesOnlyTheWorldsAsync()
        {
            var requests = await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("MaintenanceRequest")} WHERE {Column("RequestId")} IS NOT NULL;");
            Assert.True(progressBefore.Count == 0 && runsBefore.Count == 0 && summariesBefore.Count == 0 && writerGapsBefore.Count == 0 && requests == 0, "The reset would delete rows the world didn't add (cursors, runs, purge summaries or writer gaps from before it, or a maintenance request): clean the scratch database before running a test that clears it.");
        }

        /// <summary>
        /// The destination's files below <paramref name="folder"/>, by path below its root.
        /// </summary>
        public List<string> PublishedPaths(string folder)
        {
            MirrorDestination();
            return Directory.Exists(Path.Combine(LocalRoot, folder))
                ? Directory.EnumerateFiles(Path.Combine(LocalRoot, folder), "*.parquet", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(LocalRoot, path).Replace('\\', '/')).Order().ToList()
                : [];
        }

        /// <summary>
        /// For a fake destination, copies its Parquet files as they stand below <see cref="LocalRoot"/>, in place of the
        /// last copy, so the lake's readers read them as they read a local destination's; nothing for a local one.
        /// </summary>
        public void MirrorDestination()
        {
            if (fakeFiles == null)
            {
                return;
            }
            if (Directory.Exists(LocalRoot))
            {
                Directory.Delete(LocalRoot, recursive: true);
            }
            foreach (var (path, content) in fakeFiles())
            {
                var file = Path.Combine(LocalRoot, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllBytes(file, content);
            }
        }

        /// <summary>
        /// Runs <paramref name="sql"/>, with <c>{0}</c> the files below <paramref name="folder"/>, through DuckDB.
        /// </summary>
        public List<object[]> Query(string folder, string sql)
        {
            var paths = PublishedPaths(folder);
            if (paths.Count == 0)
            {
                return [];
            }
            var copies = Path.Combine(Path.GetDirectoryName(LocalRoot), "read-back", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(copies);
            for (var index = 0; index < paths.Count; index++)
            {
                File.Copy(Path.Combine(LocalRoot, paths[index]), Path.Combine(copies, index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".parquet"));
            }
            return ParquetReadBack.Query(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, ParquetReadBack.Literal(Path.Combine(copies, "*.parquet"))));
        }

        public async ValueTask DisposeAsync()
        {
            if (admin == null)
            {
                return;
            }
            await OtherTablesDatabaseSupport.CleanUpAsync(admin, Provider);
            await DropGcapBackupAsync();
            await admin.ExecuteAsync($"DELETE FROM {Gcap("PendingFile")}; DELETE FROM {Gcap("PendingCycle")}; DELETE FROM {Gcap("BatchManifest")} WHERE {Column("TableName")} = 'LogRecords2';");
            foreach (var id in otherEntries)
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("BatchManifest")} WHERE {Column("id")} = @Id;", new { Id = id });
            }
            foreach (var (service, machine) in addedStatuses)
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("WriterStatus")} WHERE {Column("ServiceId")} = @Service AND {Column("MachineName")} = @Machine;", new { Service = service, Machine = machine });
            }
            foreach (var (table, number) in (await admin.QueryAsync<(string, int)>($"SELECT {Column("TableName")}, {Column("RunNumber")} FROM {Gcap("ExportRun")};")).Where(key => runsBefore?.Contains(key) == false).ToList())
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("ExportRun")} WHERE {Column("TableName")} = @Table AND {Column("RunNumber")} = @Number;", new { Table = table, Number = number });
            }
            foreach (var (table, service) in (await admin.QueryAsync<(string, string)>($"SELECT {Column("TableName")}, {Column("ServiceId")} FROM {Gcap("StreamProgress")};")).Where(key => progressBefore?.Contains(key) == false).ToList())
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("StreamProgress")} WHERE {Column("TableName")} = @Table AND {Column("ServiceId")} = @Service;", new { Table = table, Service = service });
            }
            foreach (var table in (await admin.QueryAsync<string>($"SELECT {Column("TableName")} FROM {Gcap("PublishedTable")};")).Where(table => publishedBefore?.Contains(table) == false).ToList())
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("PublishedTable")} WHERE {Column("TableName")} = @Table;", new { Table = table });
            }
            foreach (var id in (await admin.QueryAsync<long>($"SELECT {Column("id")} FROM {Gcap("PurgeSummary")};")).Where(id => summariesBefore?.Contains(id) == false).ToList())
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("PurgeSummary")} WHERE {Column("id")} = @Id;", new { Id = id });
            }
            foreach (var id in (await admin.QueryAsync<long>($"SELECT {Column("id")} FROM {Gcap("WriterGap")};")).Where(id => writerGapsBefore?.Contains(id) == false).ToList())
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap("WriterGap")} WHERE {Column("id")} = @Id;", new { Id = id });
            }
            if (instance != null)
            {
                var parameters = new DynamicParameters(new { instance.DestinationId, instance.SourceName, instance.PendingGeneration, instance.PendingGenerationToken, instance.PendingGenerationReason, instance.ResetPending, instance.LastReexportRequestId, instance.LastAppliedLogNumber })
                    .AddDateTime("ClearFingerprintUtc", instance.ClearFingerprintUtc)
                    .AddDateTime("LastResetUtc", instance.LastResetUtc);
                await admin.ExecuteAsync($"UPDATE {Gcap("PublisherInstance")} SET {Column("DestinationId")} = @DestinationId, {Column("SourceName")} = @SourceName, {Column("ClearFingerprintUtc")} = @ClearFingerprintUtc, {Column("PendingGeneration")} = @PendingGeneration, {Column("PendingGenerationToken")} = @PendingGenerationToken, {Column("PendingGenerationReason")} = @PendingGenerationReason, {Column("ResetPending")} = @ResetPending, {Column("LastResetUtc")} = @LastResetUtc, {Column("LastReexportRequestId")} = @LastReexportRequestId, {Column("LastAppliedLogNumber")} = @LastAppliedLogNumber WHERE {Column("id")} = 1;", parameters);
            }
            await admin.DisposeAsync();
        }

        sealed class RunRow
        {
            public string TableName { get; set; }
            public int RunNumber { get; set; }
            public short State { get; set; }
            public long RecordsWritten { get; set; }
            public DateTime? CompletedUtc { get; set; }
            public string ResumeAfter { get; set; }
            public long PositionTag { get; set; }
            public string Reason { get; set; }
        }

        sealed class InstanceRow
        {
            public Guid? DestinationId { get; set; }
            public string SourceName { get; set; }
            public DateTime? ClearFingerprintUtc { get; set; }
            public long? PendingGeneration { get; set; }
            public string PendingGenerationToken { get; set; }
            public string PendingGenerationReason { get; set; }
            public bool ResetPending { get; set; }
            public DateTime? LastResetUtc { get; set; }
            public string LastReexportRequestId { get; set; }
            public long? LastAppliedLogNumber { get; set; }
        }
    }
}
