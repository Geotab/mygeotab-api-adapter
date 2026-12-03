using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A whole publisher's world in memory: <c>gcap</c>'s state and manifest, the adapter's tables, its version rows and
    /// clock, a destination and a working directory. The seam's precondition holds, nothing is published yet, and
    /// LogRecords2's batches, or any table's rows and entries, are added as a test needs them. A crash drops the
    /// <see cref="Publisher"/>; the world survives it, as the databases and the destination do. What the destination holds
    /// is read back through DuckDB.
    /// </summary>
    sealed class PublishWorld
    {
        public static readonly PublishingIdentity Identity = CycleWorld.Identity;
        public static readonly DateTime Stamp = ReadPlanScenario.Stamp;
        public const long DeviceId = 7_700_000_007;
        const string Prefix = "geotab/analytics";

        Func<IReadOnlyDictionary<string, byte[]>> published;
        string scratch;
        long nextRowId = 1_000_001;

        public InMemoryPublisherState State { get; } = new(CycleWorld.InstanceId);

        public InMemorySourceState Source { get; } = new() { DatabaseUtcNow = Stamp.AddMinutes(1) };

        public InMemoryAdapterTables Tables { get; } = new();

        public IDestination Destination { get; private init; }

        /// <summary>The local destination's root folder; null for the others.</summary>
        public string LocalRoot { get; private init; }

        public string WorkingDirectory { get; private init; }

        public ObservableTimeProvider Clock { get; } = new();

        /// <summary>How many days before a writer gap's stamps its repair's keys reach, as the setting gives it.</summary>
        public int RepairLookbackDays { get; set; } = 30;

        /// <summary>Called before each statement the publishers' reader reads, while set.</summary>
        public Action<ReadStatement> BeforeRead { get; set; }

        public static PublishWorld Create(string kind, string root, bool seamReady = true)
        {
            var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            IDestination destination;
            Func<IReadOnlyDictionary<string, byte[]>> published;
            switch (kind)
            {
                case "Local":
                    var localRoot = Path.Combine(folder, "lake");
                    destination = new LocalDestination(localRoot, LocalFileSystems.ForCurrentPlatform(), TimeProvider.System);
                    published = () => Directory.Exists(localRoot)
                        ? Directory.EnumerateFiles(localRoot, "*.parquet", SearchOption.AllDirectories).ToDictionary(path => Path.GetRelativePath(localRoot, path).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal)
                        : new Dictionary<string, byte[]>();
                    break;
                case "S3":
                    var store = new FakeS3("amzn-s3-demo-gcap-publish-tests", "us-east-2");
                    destination = new S3Destination(store.Client(), store.Bucket, Prefix, TimeProvider.System);
                    published = () => store.Keys.Where(key => key.EndsWith(".parquet", StringComparison.Ordinal)).ToDictionary(key => key[(Prefix.Length + 1)..], store.ContentOf, StringComparer.Ordinal);
                    break;
                case "AdlsGen2":
                    var lake = new FakeAdlsGen2("gcapfakeaccount", "analytics");
                    destination = lake.Destination(Prefix);
                    published = () => lake.Files.Except(lake.TemporaryFiles).Where(path => path.EndsWith(".parquet", StringComparison.Ordinal)).ToDictionary(path => path[(Prefix.Length + 1)..], lake.ContentOf, StringComparer.Ordinal);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }
            var world = new PublishWorld { Destination = destination, LocalRoot = kind == "Local" ? Path.Combine(folder, "lake") : null, WorkingDirectory = Path.Combine(folder, "work"), published = published, scratch = Path.Combine(folder, "read-back") };
            world.Source.LowestKey = world.Tables.LowestKey;
            // Unless the seam is ready, the adapter's services write without announcing it.
            foreach (var service in SeamPrecondition.ServiceIds)
            {
                world.Source.TrackingRows.Add(new TrackingRow(service, "ADAPTER-1", Stamp));
                if (seamReady)
                {
                    world.State.AddWriterStatus(new WriterStatusRow(service, "ADAPTER-1", true, Stamp, Stamp, null, Stamp));
                }
            }
            return world;
        }

        /// <summary>
        /// A LogRecords2 batch: <paramref name="rows"/> rows of one device, a minute apart from <paramref name="keyFrom"/>,
        /// stamped <paramref name="stamp"/>, and its manifest entry, a window, recording <paramref name="recordCount"/>
        /// rows (by default, all of them).
        /// </summary>
        /// <returns>The entry's id.</returns>
        public long AddBatch(int rows, DateTime keyFrom, DateTime? stamp = null, int? recordCount = null)
        {
            var batchStamp = stamp ?? Stamp;
            for (var row = 0; row < rows; row++)
            {
                Tables.Add("LogRecords2", ReadPlanScenario.LogRecord(nextRowId++, DeviceId, keyFrom.AddMinutes(row), batchStamp));
            }
            var keyTo = keyFrom.AddMinutes(Math.Max(rows - 1, 0));
            return State.AddManifestEntry(ReadPlanScenario.Entry(0, recordCount ?? rows, batchStamp, keyFrom, keyTo, GcapLocator.Window));
        }

        /// <summary>
        /// A manifest entry whose batch wrote no row: no keys, nothing to read.
        /// </summary>
        public long AddEmptyBatch(string tableName = "LogRecords2", DateTime? stamp = null)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            var batchStamp = stamp ?? Stamp;
            return State.AddManifestEntry(new ManifestEntry(0, stream.TableName, stream.ServiceId, GcapManifestEntry.BatchEntryKind, null, 0, batchStamp, batchStamp, null, null, null, null, GcapLocatorKind.Window, GcapLocatorCodec.Encode(GcapLocator.Window), batchStamp));
        }

        /// <summary>
        /// A manifest entry recording <paramref name="recordCount"/> rows that the adapter's table doesn't hold: no keys,
        /// so its group reads nothing and comes up short.
        /// </summary>
        public long AddEntry(string tableName, int recordCount)
        {
            var stream = GcapStreamCatalog.GetByTableName(tableName);
            return State.AddManifestEntry(new ManifestEntry(0, stream.TableName, stream.ServiceId, GcapManifestEntry.BatchEntryKind, null, recordCount, Stamp, Stamp, null, null, null, null, GcapLocatorKind.Window, GcapLocatorCodec.Encode(GcapLocator.Window), Stamp));
        }

        /// <summary>
        /// A row of <paramref name="table"/>: <paramref name="values"/>, and null in its other declared columns. The row is
        /// returned, so a test can change it, as a later update would.
        /// </summary>
        public Dictionary<string, object> AddRow(string table, IReadOnlyDictionary<string, object> values)
        {
            var declaration = TableDeclarations.All.Single(candidate => candidate.TableName == table);
            var row = declaration.Columns.ToDictionary(column => column.Name, column => values.TryGetValue(column.Name, out var value) ? value : null);
            Tables.Add(table, row);
            return row;
        }

        /// <summary>
        /// A manifest entry of <paramref name="table"/>'s stream: a location intent for a location table, otherwise a
        /// batch, a window by default for an insert-only feed.
        /// </summary>
        /// <returns>The entry's id.</returns>
        public long AddStreamEntry(string table, int recordCount, DateTime stampMin, DateTime stampMax, DateTime? keyMin, DateTime? keyMax, GcapLocator locator = null, DateTime? bracketMin = null, DateTime? bracketMax = null)
        {
            var stream = GcapStreamCatalog.GetByTableName(table);
            locator ??= stream.TableClass == GcapTableClass.InsertOnlyFeed ? GcapLocator.Window : GcapLocator.None;
            var kind = stream.TableClass == GcapTableClass.Location ? GcapManifestEntry.LocationIntentEntryKind : GcapManifestEntry.BatchEntryKind;
            return State.AddManifestEntry(new ManifestEntry(0, table, stream.ServiceId, kind, null, recordCount, stampMin, stampMax, bracketMin, bracketMax, keyMin, keyMax, locator.Kind, GcapLocatorCodec.Encode(locator), Stamp));
        }

        /// <summary>
        /// A fresh publisher on the world: what a start builds, and a crash drops. Its runs read the streamed tables and
        /// <paramref name="runTables"/>, all at <paramref name="targetBytes"/>, within a budget of
        /// <paramref name="maxRowsPerSecond"/> over <paramref name="runCadence"/> (a minute by default) and
        /// <paramref name="window"/>, always open by default, in pages of <paramref name="runPageSize"/> rows. A first start
        /// registers runs of those tables, the partitioned ones' history from <paramref name="initialExport"/>, none by
        /// default. The tables in <paramref name="intervals"/> are run tables too, and take a snapshot on their interval;
        /// none does by default. The run tables are switched on, and the others off; a run table's purge summaries become
        /// repairs at each cycle's start. A cycle consumes the switched-off tables' streams unread, or
        /// <paramref name="skippedTables"/>' when given. The start-up registers <paramref name="reexport"/> unless it has
        /// run; there's none by default.
        /// </summary>
        public Publisher Start(CycleCaps caps = null, TimeSpan extraDelay = default, long targetBytes = 128L * 1024 * 1024, IReadOnlyList<string> tables = null, int uploadParallelism = 1, IReadOnlyList<string> runTables = null, int maxRowsPerSecond = 1_000_000, TimeSpan? runCadence = null, ExportWindow window = null, ExportStart initialExport = null, IReadOnlyDictionary<string, TimeSpan> intervals = null, IReadOnlyList<string> skippedTables = null, ReexportSettings reexport = null, int runPageSize = RunChunkWriter.PageSize)
        {
            var streams = (tables ?? ["LogRecords2"]).Select(table => new CycleStream(GcapStreamCatalog.GetByTableName(table), TableDeclarations.All.Single(declaration => declaration.TableName == table), targetBytes, extraDelay)).ToList();
            var runTargets = streams.Select(stream => stream.Table.TableName).Concat(runTables ?? []).Concat(intervals?.Keys ?? []).Distinct().ToDictionary(table => table, _ => targetBytes, StringComparer.Ordinal);
            var switches = TableDeclarations.All.ToDictionary(table => table.TableName, table => runTargets.ContainsKey(table.TableName), StringComparer.Ordinal);
            var faults = new TestCycleFaults();
            var markers = new MarkerStore(Destination, Identity.PublisherVersion, Clock);
            var files = new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default);
            var reader = new FakeAdapterRowReader(Tables, beforeRead: statement => BeforeRead?.Invoke(statement));
            var tableWriters = new ParquetTableWriterFactory(files);
            var estimates = new RowSizeEstimates();
            var writer = new StreamFileWriter(reader, tableWriters, estimates);
            var runs = new RunChunkWriter(reader, tableWriters, estimates, Identity.SourceEngine);
            var logWriter = new PublicationLogWriter(files);
            var finishSettings = new CycleFinishSettings(WorkingDirectory, uploadParallelism);
            var finisher = new PendingCycleFinisher(State, State, markers, Destination, new StreamFileRebuilder(writer, runs, Identity), logWriter, Identity, finishSettings, faults);
            var committer = new CycleCommitter(State, finisher, logWriter, Identity, finishSettings, faults, Clock);
            var registrar = new RunRegistrar(State, State, markers, faults);
            var scope = new FirstStartPlanner(State, State, Source, new FirstStartSettings(runTargets.Keys.ToList(), initialExport ?? ExportStart.None), Clock);
            var generation = new GenerationStep(
                new GenerationCheckReader(State, State, Source, markers, Destination),
                new GenerationStarter(State, markers, new SeamPrecondition(Source, State), scope, faults, Clock, Identity.SourceName),
                finisher, State, faults, Identity.SourceName, null);
            var reexports = new ReexportRequests(State, registrar, scope, reexport ?? new ReexportSettings(null, [], ExportStart.All), switches);
            var preparation = new CyclePreparation(generation, State, new RestoredRuns(State, registrar), new TableSwitches(State, registrar, scope, switches, faults), reexports, finisher, Destination, WorkingDirectory, faults);
            var startRuns = new CycleStartRuns(State, registrar, new IntervalSnapshots(State, intervals ?? new Dictionary<string, TimeSpan>(), Clock), new WriterGapWatch(Source, State, RepairLookbackDays, Clock), runTargets.Keys.ToList());
            var runSettings = new CycleRunSettings(runTargets, new RunBudget(maxRowsPerSecond, runCadence ?? TimeSpan.FromMinutes(1), Clock), window ?? ExportWindow.Always) { PageSize = runPageSize };
            var skipped = skippedTables?.Select(GcapStreamCatalog.GetByTableName).ToList() ?? GcapStreamCatalog.Streams.Where(stream => runTargets.ContainsKey(stream.TableName) == false).ToList();
            var builder = new CycleBuilder(streams, skipped, runSettings, State, State, Source, writer, runs, reader, Identity, WorkingDirectory, caps ?? CycleCaps.Default, faults, Clock);
            return new Publisher(new PublishCycle(preparation, startRuns, builder, committer, State, Source), faults, markers);
        }

        /// <summary>The destination's Parquet files, by path below its root.</summary>
        public IReadOnlyDictionary<string, byte[]> Published => published();

        /// <summary>
        /// Every row the destination's files of <paramref name="table"/> hold: its id and position, in id order.
        /// </summary>
        public List<(long Id, long Position)> PublishedRows(string table) =>
            Query(table + "/", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}")
                .Select(row => ((long)row[0], (long)row[1])).ToList();

        /// <summary>
        /// Every row the destination's files of <paramref name="table"/> hold: its id, a long or a uuid, and its position,
        /// by position, then id.
        /// </summary>
        public List<(object Id, long Position)> PublishedIds(string table) =>
            Query(table + "/", $"SELECT id, {PublisherColumns.Position} FROM read_parquet({{0}})")
                .Select(row => (row[0], (long)row[1]))
                .OrderBy(row => row.Item2)
                .ThenBy(row => row.Item1 is long number ? number.ToString("D20", System.Globalization.CultureInfo.InvariantCulture) : Convert.ToString(row.Item1, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Every row the destination's files of <paramref name="table"/> hold: its id, position and kind, in id order.
        /// </summary>
        public List<(long Id, long Position, string Kind)> PublishedKinds(string table) =>
            Query(table + "/", $"SELECT id, {PublisherColumns.Position}, {PublisherColumns.Kind} FROM read_parquet({{0}}) ORDER BY id, {PublisherColumns.Position}")
                .Select(row => ((long)row[0], (long)row[1], (string)row[2])).ToList();

        /// <summary>
        /// The publication log's gap events: their table, kind and keys, in microseconds since the epoch, in log and event
        /// order.
        /// </summary>
        public List<(string TableName, string Kind, long? KeyFrom, long? KeyTo)> PublishedGapKeys() =>
            Query(OutputNames.PublicationLogFolder + "/", "SELECT table_name, kind, epoch_us(key_from), epoch_us(key_to) FROM read_parquet({0}) WHERE event = 'gap' ORDER BY log_number, event_number")
                .Select(row => ((string)row[0], (string)row[1], (long?)row[2], (long?)row[3])).ToList();

        /// <summary>
        /// The publication log's events, in log and event order.
        /// </summary>
        public List<LoggedEvent> PublishedLog() =>
            Query(OutputNames.PublicationLogFolder + "/", "SELECT log_number, event_number, event, table_name, file_path, position_first, position_last, row_count, reason, detail FROM read_parquet({0}) ORDER BY log_number, event_number")
                .Select(row => new LoggedEvent((long)row[0], (int)row[1], (string)row[2], (string)row[3], (string)row[4], (long?)row[5], (long?)row[6], (long?)row[7], (string)row[8], (string)row[9])).ToList();

        /// <summary>
        /// Runs <paramref name="sql"/>, with <c>{0}</c> the published files whose paths start with <paramref name="folder"/>,
        /// through DuckDB.
        /// </summary>
        public List<object[]> Query(string folder, string sql)
        {
            var directory = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            // Numbered copies: the published names would pass the path length DuckDB opens on Windows.
            var copies = 0;
            foreach (var (path, bytes) in Published.Where(file => file.Key.StartsWith(folder, StringComparison.Ordinal)))
            {
                File.WriteAllBytes(Path.Combine(directory, copies.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".parquet"), bytes);
                copies++;
            }
            return copies == 0 ? [] : ParquetReadBack.Query(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, ParquetReadBack.Literal(Path.Combine(directory, "*.parquet"))));
        }

        /// <summary>The ids of the rows the adapter's LogRecords2 holds, in order.</summary>
        public List<long> SourceRowIds() => Tables.Rows("LogRecords2").Select(row => (long)row["id"]).Order().ToList();
    }

    sealed record Publisher(PublishCycle Cycle, TestCycleFaults Faults, MarkerStore Markers);

    sealed record LoggedEvent(long LogNumber, int EventNumber, string Event, string TableName, string FilePath, long? PositionFirst, long? PositionLast, long? RowCount, string Reason, string Detail);
}
