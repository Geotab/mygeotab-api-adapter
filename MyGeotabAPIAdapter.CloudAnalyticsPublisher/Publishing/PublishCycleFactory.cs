using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// What start-up found that the publish cycle needs: the probed destination, the source's name (step 5), the
    /// publisher's version, the adapter database's version as step 2 confirmed it, and its engine.
    /// </summary>
    public sealed record PublishingContext(IDestination Destination, string SourceName, string PublisherVersion, string AdapterDatabaseVersion, DataAccessProviderType Engine);

    /// <summary>
    /// Interface for building the publish cycle once start-up has found its context.
    /// </summary>
    public interface IPublishCycleFactory
    {
        /// <summary>
        /// Builds the cycle.
        /// </summary>
        IPublishCycle Create(PublishingContext context);
    }

    /// <summary>
    /// Builds the publish cycle on the adapter database, through the read gate, with the publisher's settings.
    /// </summary>
    public sealed class PublishCycleFactory : IPublishCycleFactory
    {
        readonly PublisherSettings settings;
        readonly IDatabaseUnitOfWorkContext databaseContext;
        readonly ReadGate gate;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublishCycleFactory"/> class.
        /// </summary>
        public PublishCycleFactory(PublisherSettings settings, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> databaseContext, ReadGate gate, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(databaseContext);
            ArgumentNullException.ThrowIfNull(gate);
            ArgumentNullException.ThrowIfNull(timeProvider);
            this.settings = settings;
            this.databaseContext = databaseContext;
            this.gate = gate;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// The crash tests' seam; none in production.
        /// </summary>
        internal ICycleFaults Faults { get; init; } = NoCycleFaults.Instance;

        /// <summary>
        /// How many files a cycle uploads at once: one in the crash tests that stop a cycle between its files.
        /// </summary>
        internal int UploadParallelism { get; init; } = CycleFinishSettings.DefaultUploadParallelism;

        /// <summary>
        /// Every stream's target file size, in bytes, in place of the settings' megabytes: a few rows' worth in the tests
        /// that cut one batch's group into parts; none in production.
        /// </summary>
        internal long? StreamTargetBytes { get; init; }

        /// <inheritdoc/>
        public IPublishCycle Create(PublishingContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var identity = new PublishingIdentity(context.PublisherVersion, context.AdapterDatabaseVersion, context.Engine, context.SourceName);
            var faults = Faults;
            var state = new PublisherStateStore(databaseContext);
            var manifest = new ManifestStore(databaseContext);
            var source = new SourceStateReader(databaseContext, gate);
            var markers = new MarkerStore(context.Destination, identity.PublisherVersion, timeProvider);
            var files = new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default);
            var reader = new AdapterRowReader(databaseContext, gate, AdapterReadLimits.Default);
            var tableWriters = new ParquetTableWriterFactory(files);
            var estimates = new RowSizeEstimates();
            var writer = new StreamFileWriter(reader, tableWriters, estimates);
            var runs = new RunChunkWriter(reader, tableWriters, estimates, context.Engine);
            var logWriter = new PublicationLogWriter(files);
            var finishSettings = new CycleFinishSettings(settings.WorkingDirectory, UploadParallelism);
            var finisher = new PendingCycleFinisher(state, manifest, markers, context.Destination, new StreamFileRebuilder(writer, runs, identity), logWriter, identity, finishSettings, faults);
            var registrar = new RunRegistrar(state, manifest, markers, faults);
            var scope = new FirstStartPlanner(state, manifest, source, new FirstStartSettings(SwitchedOnTables(settings), settings.InitialExport.From), timeProvider);
            var generation = new GenerationStep(
                new GenerationCheckReader(state, manifest, source, markers, context.Destination),
                new GenerationStarter(state, markers, new SeamPrecondition(source, state), scope, faults, timeProvider, context.SourceName),
                finisher, state, faults, context.SourceName, settings.ConfirmNewGeneration);
            var preparation = new CyclePreparation(generation, state, new RestoredRuns(state, registrar), new TableSwitches(state, registrar, scope, settings.Tables, faults), new ReexportRequests(state, registrar, scope, settings.Reexport, settings.Tables), finisher, context.Destination, settings.WorkingDirectory, faults);
            var startRuns = new CycleStartRuns(state, registrar, new IntervalSnapshots(state, GetSnapshotIntervals(settings), timeProvider), new WriterGapWatch(source, state, settings.RepairLookbackDays, timeProvider), SwitchedOnTables(settings));
            var builder = new CycleBuilder(GetStreams(settings, StreamTargetBytes), GetSkippedStreams(settings), GetRunSettings(settings, timeProvider), state, manifest, source, writer, runs, reader, identity, settings.WorkingDirectory, CycleCaps.Default, faults, timeProvider);
            var committer = new CycleCommitter(state, finisher, logWriter, identity, finishSettings, faults, timeProvider);
            return new PublishCycle(preparation, startRuns, builder, committer, state, source);
        }

        /// <summary>
        /// The streams a cycle builds, in catalog order: the switched-on tables', each with its table's target size, or
        /// <paramref name="targetBytes"/> when given, and its delay beyond the cadence.
        /// </summary>
        internal static IReadOnlyList<CycleStream> GetStreams(PublisherSettings settings, long? targetBytes = null)
        {
            var files = settings.Files;
            return GcapStreamCatalog.Streams
                .Where(stream => settings.Tables.TryGetValue(stream.TableName, out var on) && on)
                .Select(stream => new CycleStream(
                    stream,
                    TableDeclarations.All.Single(table => string.Equals(table.TableName, stream.TableName, StringComparison.Ordinal)),
                    targetBytes ?? files.GetTargetFileSizeMB(stream.TableName) * 1024L * 1024,
                    TimeSpan.FromSeconds(files.GetMaxFileDelaySeconds(stream.TableName) - files.MaxFileDelaySeconds)))
                .ToList();
        }

        /// <summary>
        /// The streams a cycle consumes unread, in catalog order: the switched-off tables'.
        /// </summary>
        internal static IReadOnlyList<GcapStream> GetSkippedStreams(PublisherSettings settings) => GcapStreamCatalog.Streams
            .Where(stream => (settings.Tables.TryGetValue(stream.TableName, out var on) && on) == false)
            .ToList();

        /// <summary>
        /// What the runs need: the switched-on tables' target sizes; a budget of <c>MaxRowsPerSecond</c> that holds one
        /// cadence's worth; and the export window.
        /// </summary>
        internal static CycleRunSettings GetRunSettings(PublisherSettings settings, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var files = settings.Files;
            var targets = SwitchedOnTables(settings).ToDictionary(table => table, table => files.GetTargetFileSizeMB(table) * 1024L * 1024, StringComparer.Ordinal);
            var window = settings.InitialExport;
            return new CycleRunSettings(targets, new RunBudget(settings.MaxRowsPerSecond, TimeSpan.FromSeconds(files.MaxFileDelaySeconds), timeProvider), new ExportWindow(window.EnableWindow, window.WindowStartTimeOfDayUtc, window.WindowMaxMinutes));
        }

        /// <summary>
        /// The switched-on tables that take a snapshot on an interval: class S's, each on its own, and class R's on the
        /// reference interval when it isn't 0.
        /// </summary>
        internal static IReadOnlyDictionary<string, TimeSpan> GetSnapshotIntervals(PublisherSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            var snapshots = settings.Snapshots;
            var on = SwitchedOnTables(settings).ToHashSet(StringComparer.Ordinal);
            var intervals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
            foreach (var table in TableDeclarations.All.Where(table => on.Contains(table.TableName)))
            {
                if (table.TableClass == PublishedTableClass.FullExport && snapshots.IntervalMinutes.TryGetValue(table.TableName, out var minutes))
                {
                    intervals[table.TableName] = TimeSpan.FromMinutes(minutes);
                }
                else if (table.TableClass == PublishedTableClass.Reference && snapshots.ReferenceSnapshotIntervalMinutes > 0)
                {
                    intervals[table.TableName] = TimeSpan.FromMinutes(snapshots.ReferenceSnapshotIntervalMinutes);
                }
            }
            return intervals;
        }

        /// <summary>
        /// The switched-on tables, in catalog order.
        /// </summary>
        internal static IReadOnlyList<string> SwitchedOnTables(PublisherSettings settings) => TableDeclarations.All
            .Where(table => settings.Tables.TryGetValue(table.TableName, out var on) && on)
            .Select(table => table.TableName)
            .ToList();
    }
}
