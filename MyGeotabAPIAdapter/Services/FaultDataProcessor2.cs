using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Enums;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using NLog;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that extracts <see cref="FaultData"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database.
    /// </summary>
    class FaultDataProcessor2 : BackgroundService
    {
        bool feedVersionRollbackRequired = false;

        // The feed version saved by the last successful iteration in this process: the records held in unresolvedDiagnosticRecordBuffer from batches at or before it are the ones a stop loses for good, since the feed won't fetch them again.
        long? lastSavedFeedVersion;

        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<FaultDataProcessor2> awaiter;
        readonly IDbFaultData2DbEntityMetadata2EntityMapper dbFaultData2DbEntityMetadata2EntityMapper;
        readonly IExceptionHelper exceptionHelper;
        readonly IForeignKeyServiceDependencyMap faultDataForeignKeyServiceDependencyMap;
        readonly IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister;
        readonly IGenericEntityPersister<DbFaultData2> dbFaultData2EntityPersister;
        readonly IGenericEntityPersister<DbFaultDataLocation2> dbFaultDataLocation2EntityPersister;
        readonly IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext> dbDiagnosticId2ObjectCache;
        readonly IGenericGeotabObjectFeeder<FaultData> faultDataGeotabObjectFeeder;
        readonly IGenericGeotabObjectHydrator<Controller> controllerGeotabObjectHydrator;
        readonly IGenericGeotabObjectHydrator<FailureMode> failureModeGeotabObjectHydrator;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabDiagnosticFilterer geotabDiagnosticFilterer;
        readonly IGeotabFaultDataDbFaultData2ObjectMapper geotabFaultDataDbFaultData2ObjectMapper;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;
        readonly IUnknownDiagnosticIdTracker unknownDiagnosticIdTracker;
        readonly UnresolvedDiagnosticRecordBuffer<DeferredFaultData> unresolvedDiagnosticRecordBuffer;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IStoredFeedRecordIdReader storedFeedRecordIdReader;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="FaultDataProcessor2"/> class.
        /// </summary>
        public FaultDataProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<FaultDataProcessor2> awaiter, IDbFaultData2DbEntityMetadata2EntityMapper dbFaultData2DbEntityMetadata2EntityMapper, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister, IGenericEntityPersister<DbFaultData2> dbFaultData2EntityPersister, IGenericEntityPersister<DbFaultDataLocation2> dbFaultDataLocation2EntityPersister, IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext> dbDiagnosticId2ObjectCache, IGenericGeotabObjectFeeder<FaultData> faultDataGeotabObjectFeeder, IGenericGeotabObjectHydrator<Controller> controllerGeotabObjectHydrator, IGenericGeotabObjectHydrator<FailureMode> failureModeGeotabObjectHydrator, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabDiagnosticFilterer geotabDiagnosticFilterer, IGeotabFaultDataDbFaultData2ObjectMapper geotabFaultDataDbFaultData2ObjectMapper, IGeotabIdConverter geotabIdConverter, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IUnknownDiagnosticIdTracker unknownDiagnosticIdTracker, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IStoredFeedRecordIdReader storedFeedRecordIdReader, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
            : this(adapterConfiguration, adapterEnvironment, awaiter, dbFaultData2DbEntityMetadata2EntityMapper, exceptionHelper, dbEntityMetadata2EntityPersister, dbFaultData2EntityPersister, dbFaultDataLocation2EntityPersister, dbDiagnosticId2ObjectCache, faultDataGeotabObjectFeeder, controllerGeotabObjectHydrator, failureModeGeotabObjectHydrator, geotabDeviceFilterer, geotabDiagnosticFilterer, geotabFaultDataDbFaultData2ObjectMapper, geotabIdConverter, myGeotabAPIHelper, serviceTracker, stateMachine, unknownDiagnosticIdTracker, adapterContext, storedFeedRecordIdReader, gcapBatchManifestRecorder, gcapWriterStatusReporter, adapterStopTokens, TimeProvider.System)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="FaultDataProcessor2"/> class, with the clock that its <see cref="UnresolvedDiagnosticRecordBuffer{TItem}"/> runs on. Internal, so that dependency injection, which uses public constructors only, keeps using the one above; tests pass a fake clock here.
        /// </summary>
        internal FaultDataProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<FaultDataProcessor2> awaiter, IDbFaultData2DbEntityMetadata2EntityMapper dbFaultData2DbEntityMetadata2EntityMapper, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister, IGenericEntityPersister<DbFaultData2> dbFaultData2EntityPersister, IGenericEntityPersister<DbFaultDataLocation2> dbFaultDataLocation2EntityPersister, IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext> dbDiagnosticId2ObjectCache, IGenericGeotabObjectFeeder<FaultData> faultDataGeotabObjectFeeder, IGenericGeotabObjectHydrator<Controller> controllerGeotabObjectHydrator, IGenericGeotabObjectHydrator<FailureMode> failureModeGeotabObjectHydrator, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabDiagnosticFilterer geotabDiagnosticFilterer, IGeotabFaultDataDbFaultData2ObjectMapper geotabFaultDataDbFaultData2ObjectMapper, IGeotabIdConverter geotabIdConverter, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IUnknownDiagnosticIdTracker unknownDiagnosticIdTracker, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IStoredFeedRecordIdReader storedFeedRecordIdReader, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.dbFaultData2DbEntityMetadata2EntityMapper = dbFaultData2DbEntityMetadata2EntityMapper;
            this.exceptionHelper = exceptionHelper;
            this.dbEntityMetadata2EntityPersister = dbEntityMetadata2EntityPersister;
            this.dbFaultData2EntityPersister = dbFaultData2EntityPersister;
            this.dbFaultDataLocation2EntityPersister = dbFaultDataLocation2EntityPersister;
            this.dbDiagnosticId2ObjectCache = dbDiagnosticId2ObjectCache;
            this.faultDataGeotabObjectFeeder = faultDataGeotabObjectFeeder;
            this.controllerGeotabObjectHydrator = controllerGeotabObjectHydrator;
            this.failureModeGeotabObjectHydrator = failureModeGeotabObjectHydrator;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.geotabDiagnosticFilterer = geotabDiagnosticFilterer;
            this.geotabFaultDataDbFaultData2ObjectMapper = geotabFaultDataDbFaultData2ObjectMapper;
            this.geotabIdConverter = geotabIdConverter;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
            this.unknownDiagnosticIdTracker = unknownDiagnosticIdTracker;
            unresolvedDiagnosticRecordBuffer = new UnresolvedDiagnosticRecordBuffer<DeferredFaultData>(timeProvider);

            this.adapterContext = adapterContext;
            this.storedFeedRecordIdReader = storedFeedRecordIdReader;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            // Setup the foreign key service dependency map.
            faultDataForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_FaultData2_Devices2", AdapterService.DeviceProcessor2),
                    new ForeignKeyServiceDependency("FK_FaultData2_DiagnosticIds2", AdapterService.DiagnosticProcessor2)
                ]
            );
        }

        /// <summary>
        /// Iteratively executes the business logic until the service is stopped.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // The adapter's shared stop signal ends this service's waits and retries as soon as the adapter begins to stop,
            // whichever service the host stops first (see IAdapterStopTokens). The linked token goes to the waits, the loop and
            // the retry policies only: a database command already running keeps its own token and is left to finish. A stop's
            // cancellation passes the catches in the policies' actions unlogged and is rethrown below as itself, not as a failure.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;

            MethodBase methodBase = MethodBase.GetCurrentMethod();
            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.FaultDataFeedIntervalSeconds);

            while (!stopToken.IsCancellationRequested)
            {
                // Wait if necessary.
                var prerequisiteServices = new List<AdapterService>
                {
                    AdapterService.DatabaseMaintenanceService2,
                    AdapterService.ControllerProcessor2,
                    AdapterService.DeviceProcessor2,
                    AdapterService.DiagnosticProcessor2,
                    AdapterService.FailureModeProcessor2,
                    AdapterService.UserProcessor2
                };
                await awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stopToken);
                await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(stopToken);
                var connectivityRestored = await awaiter.WaitForConnectivityRestorationIfNeededAsync(stopToken);
                if (connectivityRestored == true)
                {
                    feedVersionRollbackRequired = true;
                    connectivityRestored = false;
                }

                // The awaiter's waits return at a stop without throwing: start no iteration after one.
                stopToken.ThrowIfCancellationRequested();

                try
                {
                    logger.Trace($"Started iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

                    using (var cancellationTokenSource = new CancellationTokenSource())
                    {
                        await InitializeOrUpdateCachesAsync(cancellationTokenSource);

                        var dbOServiceTracking = await serviceTracker.GetFaultDataService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (faultDataGeotabObjectFeeder.IsInitialized == false)
                        {
                            await faultDataGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.FaultDataFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            faultDataGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;

                            // Records held from batches after the saved feed version are fetched again, so they are dropped: one kept could otherwise be written before its copy is delivered again, and the copy would then be written a second time. Records from batches at or before it are kept: the feed won't deliver them again.
                            var droppedRecordCount = unresolvedDiagnosticRecordBuffer.DropFromBatchesAfter(dbOServiceTracking.LastProcessedFeedVersion);
                            if (droppedRecordCount > 0)
                            {
                                logger.Debug($"{droppedRecordCount} {nameof(FaultData)} record(s) waiting for their diagnostics were dropped by the rollback to feed version '{dbOServiceTracking.LastProcessedFeedVersion}': they will be fetched again.");
                            }
                        }

                        unresolvedDiagnosticRecordBuffer.Advance();

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of FaultData objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => faultDataGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned FaultDatas.
                        var faultDatas = faultDataGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbFaultData2sToPersist = new List<DbFaultData2>();
                        var dbFaultDataLocation2sToPersist = new List<DbFaultDataLocation2>();
                        var faultData2DbEntityMetadata2sToPersist = new List<DbEntityMetadata2>();
                        // The Ids of the held records mapped in this iteration, which are removed from the buffer only once the write has returned.
                        var faultDataIdsWrittenFromBuffer = new List<string>();
                        var filteredFaultDatas = new List<FaultData>();
                        if (faultDatas.Count != 0)
                        {
                            // Apply tracked device filter and/or tracked diagnostic filter (if configured in appsettings.json). The buffer holds only records that passed these filters, and they are never filtered again.
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            filteredFaultDatas = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, faultDatas), stopToken);
                            // Through the awaiter too: the filter can wait on the shared diagnostic cache's call to MyGeotab.
                            filteredFaultDatas = await awaiter.WaitForMyGeotabCallAsync(() => geotabDiagnosticFilterer.ApplyDiagnosticFilterAsync(cancellationTokenSource, filteredFaultDatas), stopToken);

                            // Hydrate child objects.
                            foreach (var filteredFaultData in filteredFaultDatas)
                            {
                                var hydratedController = controllerGeotabObjectHydrator.HydrateEntity(filteredFaultData.Controller, NoController.Value);
                                filteredFaultData.Controller = hydratedController;
                                var hydratedFailureMode = failureModeGeotabObjectHydrator.HydrateEntity(filteredFaultData.FailureMode, NoFailureMode.Value);
                                filteredFaultData.FailureMode = hydratedFailureMode;
                            }
                        }

                        // A held record that the feed delivered again is handled from its new copy only, so that it is written once. Its deferral time is kept, in case it is held again.
                        var supersededDeferralTimes = unresolvedDiagnosticRecordBuffer.Count != 0 && filteredFaultDatas.Count != 0
                            ? unresolvedDiagnosticRecordBuffer.Supersede(filteredFaultDatas.Select(faultData => faultData.Id.ToString()))
                            : new Dictionary<string, TimeSpan>();

                        // Map the FaultData objects to DbFaultData2 entities.
                        // Phase 1: Attempt cache lookup for all records; defer any with unknown diagnostics.
                        var deferredFaultDatas = new List<DeferredFaultData>();
                        foreach (var faultData in filteredFaultDatas)
                        {
                            long? faultDataDeviceId = null;
                            if (faultData.Device != null)
                            {
                                if (faultData.Device.GetType() == typeof(NoDevice))
                                {
                                    faultDataDeviceId = AdapterDbSentinelIdsForMYGKnownIds.NoDeviceId;
                                }
                                else if (faultData.Device.Id != null)
                                {
                                    faultDataDeviceId = geotabIdConverter.ToLong(faultData.Device.Id);
                                }
                            }
                            if (faultDataDeviceId == null)
                            {
                                logger.Warn($"Could not process {nameof(FaultData)} with GeotabId '{faultData.Id}' because its {nameof(FaultData.Device)} is null.");
                                continue;
                            }

                            long? faultDataDismissUserId = null;
                            if (faultData.DismissUser != null)
                            {
                                if (faultData.DismissUser.GetType() == typeof(NoDriver))
                                {
                                    faultDataDismissUserId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                }
                                else if (faultData.DismissUser.GetType() == typeof(UnknownDriver))
                                {
                                    faultDataDismissUserId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                }
                                else if (faultData.DismissUser.GetType() == typeof(NoUser))
                                {
                                    faultDataDismissUserId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                }
                                else if (faultData.DismissUser.Id != null)
                                {
                                    faultDataDismissUserId = geotabIdConverter.ToLong(faultData.DismissUser.Id);
                                }
                            }

                            // Check for NoDiagnostic (not a cache miss — legitimately invalid data).
                            var faultDataDiagnostic = faultData.Diagnostic;
                            if (faultDataDiagnostic != null)
                            {
                                if (faultDataDiagnostic.GetType() == typeof(NoDiagnostic))
                                {
                                    logger.Warn($"Could not process {nameof(FaultData)} with GeotabId '{faultData.Id}' because its {nameof(FaultData.Diagnostic)} is {nameof(NoDiagnostic)}.");
                                    continue;
                                }
                            }

                            var faultDataDiagnosticDbId = await TryResolveDiagnosticDbIdAsync(faultData.Diagnostic.Id);
                            if (faultDataDiagnosticDbId == null)
                            {
                                deferredFaultDatas.Add(new DeferredFaultData(faultData, (long)faultDataDeviceId, faultDataDismissUserId));
                                continue;
                            }
                            MapFaultDataToDbEntities(faultData, (long)faultDataDeviceId, (long)faultDataDiagnosticDbId, faultDataDismissUserId, dbFaultData2sToPersist, dbFaultDataLocation2sToPersist);
                        }

                        // Phase 2: If any records were deferred, or records are held from earlier batches, refresh the DB cache (at most once a minute) and retry them; hold those still unresolved.
                        if (deferredFaultDatas.Count > 0 || unresolvedDiagnosticRecordBuffer.Count > 0)
                        {
                            await ResolveDeferredAndHeldFaultDatasAsync(deferredFaultDatas, supersededDeferralTimes, faultDataIdsWrittenFromBuffer, dbFaultData2sToPersist, dbFaultDataLocation2sToPersist);
                        }

                        stopToken.ThrowIfCancellationRequested();

                        if (dbFaultData2sToPersist.Count != 0)
                        {
                            faultData2DbEntityMetadata2sToPersist = dbFaultData2DbEntityMetadata2EntityMapper.CreateEntities(dbFaultData2sToPersist);
                        }

                        // Set only after the batch's write failed on a duplicate key, for the one more write below that leaves out the records already stored.
                        var skipStoredRecords = false;
                        StoredFeedRecordFilterResult<DbFaultData2, long> storedRecordSkip = null;

                        // Persist changes to database.
                        Func<Context, CancellationToken, Task> persistBatchAsync = async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    var rowsToPersist = dbFaultData2sToPersist;
                                    var locationsToPersist = dbFaultDataLocation2sToPersist;
                                    var metadataToPersist = faultData2DbEntityMetadata2sToPersist;
                                    if (skipStoredRecords)
                                    {
                                        // Read in this unit of work, on the connection that writes the rows, before any write, and again in every attempt: an attempt whose commit the database applied although it was reported as failed leaves its rows stored, and the next attempt finds them. The batch's lists stay as they are, so each attempt starts from the whole batch.
                                        var storedIds = await storedFeedRecordIdReader.GetStoredIdsAsync(adapterContext, StoredFeedRecordTable.FaultData2, dbFaultData2sToPersist.ConvertAll(row => (row.id, row.DateTime)), cancellationTokenSource.Token);
                                        storedRecordSkip = StoredFeedRecordFilter.Filter(dbFaultData2sToPersist, row => row.id, storedIds);
                                        rowsToPersist = storedRecordSkip.KeptRows;
                                        locationsToPersist = StoredFeedRecordFilter.KeepFirstOfKeptIds(dbFaultDataLocation2sToPersist, location => location.id, storedRecordSkip.KeptIds);
                                        // Mapped again from the rows written: EntityMetadata2 has no unique key, so a skipped record's metadata row would otherwise be written a second time.
                                        metadataToPersist = rowsToPersist.Count != 0 ? dbFaultData2DbEntityMetadata2EntityMapper.CreateEntities(rowsToPersist) : new List<DbEntityMetadata2>();
                                    }

                                    // DbFaultData2, DbFaultDataLocation2 and DbEntityMetadata2:
                                    await dbFaultData2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, rowsToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    await dbFaultDataLocation2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, locationsToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    await dbEntityMetadata2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, metadataToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    // DbOServiceTracking:
                                    if (dbFaultData2sToPersist.Count != 0)
                                    {
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.FaultDataProcessor2, faultDataGeotabObjectFeeder.LastFeedRetrievalTimeUtc, faultDataGeotabObjectFeeder.LastFeedVersion);
                                    }
                                    else
                                    {
                                        // No FaultDatas were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.FaultDataProcessor2, DateTime.UtcNow, faultDataGeotabObjectFeeder.LastFeedVersion);
                                    }

                                    // Cloud Analytics Publisher batch manifest: with the switch on, a batch with rows is recorded in this unit of work, on the connection that writes its rows. The entry counts the rows this unit of work writes: none, and no entry, when every record was already stored.
                                    if (adapterConfiguration.EnableBatchManifest == true && rowsToPersist.Count != 0)
                                    {
                                        var manifestStream = GcapStreamCatalog.GetByTableName("FaultData2");
                                        var manifestStamps = GcapTimeRange.Of(rowsToPersist, entity => entity.RecordCreationTimeUtc).Value;
                                        var manifestLocator = GcapLocatorChooser.ChooseForDeviceFeed(manifestStream, rowsToPersist.ConvertAll(entity => (entity.DeviceId, entity.DateTime)));
                                        await gcapBatchManifestRecorder.RecordInsertOnlyFeedBatchAsync(adapterContext, GcapManifestEntry.ForInsertOnlyFeed(manifestStream, faultDataGeotabObjectFeeder.LastFeedVersion, rowsToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestLocator));
                                    }

                                    // Commit transactions:
                                    await adapterUOW.CommitAsync();
                                }
                                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                                {
                                    feedVersionRollbackRequired = true;
                                    await adapterUOW.RollBackAsync();
                                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                    throw;
                                }
                            }
                        };
                        try
                        {
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(persistBatchAsync, new Context(), stopToken);
                        }
                        catch (Exception exception) when (dbFaultData2sToPersist.Count != 0 && DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(exception))
                        {
                            // MyGeotab can send a record again after it was stored, and a commit the database applied although it was reported as failed is retried: either way, the batch's write fails on a duplicate key. The records already stored are skipped, keeping the stored rows, and the others are written by one more write. If that write fails too, its failure goes on to the catch blocks below, as any other failure does. Nothing of this runs on the normal path.
                            logger.Info(StoredFeedRecordFilter.CheckingMessage(nameof(FaultData), "FaultData2", dbFaultData2sToPersist.Count));
                            skipStoredRecords = true;
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(persistBatchAsync, new Context(), stopToken);
                            StoredFeedRecordFilter.LogSkipped(logger, nameof(FaultData), storedRecordSkip, row => row.GeotabId);
                        }

                        // The batch is committed: the next iteration needs no rollback.
                        feedVersionRollbackRequired = false;

                        // The write has returned: the held records it wrote leave the buffer now, and not inside the retried action above, so that a failed attempt can't lose them. That includes any skipped because they were already stored: the stored row stands for them. If the write threw, they stay held, and the rollback at the start of the next iteration drops only the records from batches after the saved feed version, which the feed fetches again.
                        unresolvedDiagnosticRecordBuffer.Remove(faultDataIdsWrittenFromBuffer);
                        lastSavedFeedVersion = faultDataGeotabObjectFeeder.LastFeedVersion;

                        // Clear FeedResultData.
                        faultDataGeotabObjectFeeder.FeedResultData.Clear();
                    }

                    logger.Trace($"Completed iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");
                }
                catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    // The adapter is stopping: not a failure, so the cancellation is rethrown as itself and the service ends cancelled.
                    logger.Warn($"{CurrentClassName} process cancelled.");
                    throw;
                }
                catch (OperationCanceledException)
                {
                    string errorMessage = $"{CurrentClassName} process cancelled.";
                    logger.Warn(errorMessage);
                    throw new Exception(errorMessage);
                }
                catch (AdapterDatabaseConnectionException databaseConnectionException)
                {
                    exceptionHelper.LogException(databaseConnectionException, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(databaseConnectionException, NLogLogLevelName.Error);
                }
                catch (MyGeotabConnectionException myGeotabConnectionException)
                {
                    exceptionHelper.LogException(myGeotabConnectionException, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(myGeotabConnectionException, NLogLogLevelName.Error);

                }
                catch (Exception ex)
                {
                    var exceptionToAnalyze = ex.InnerException ?? ex;
                    if (ForeignKeyExceptionHelper.IsForeignKeyViolationException(exceptionToAnalyze))
                    {
                        var violatedConstraint = ForeignKeyExceptionHelper.GetConstraintNameFromException(exceptionToAnalyze);
                        if (!string.IsNullOrEmpty(violatedConstraint) && faultDataForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
                        {
                            await awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(prerequisiteService, stopToken);
                            // After waiting, this iteration's attempt is considered "handled" by waiting. The next iteration will be the actual retry of the operation.
                            logger.Debug($"Iteration handling for FK violation on '{violatedConstraint}' complete (waited for {prerequisiteService}). Ready for next iteration.");
                        }
                        else
                        {
                            // FK violation occurred, but constraint name not found OR not included in the dependency map.
                            string reason = string.IsNullOrEmpty(violatedConstraint) ? "constraint name not extractable" : $"constraint '{violatedConstraint}' not included in tripForeignKeyServiceDependencyMap";
                            exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, $"{DefaultErrorMessagePrefix} Unhandled FK violation: {reason}.");
                            LogHeldRecordsLostOnFatalStop();
                            stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                        }
                    }
                    else
                    {
                        // Not an FK violation. Treat as fatal.
                        exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
                        LogHeldRecordsLostOnFatalStop();
                        stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                    }
                }

                // If the feed is up-to-date, add a delay equivalent to the configured interval.
                if (faultDataGeotabObjectFeeder.FeedCurrent == true)
                {
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// Initializes and/or updates any caches used by this class.
        /// </summary>
        /// <returns></returns>
        async Task InitializeOrUpdateCachesAsync(CancellationTokenSource cancellationTokenSource)
        {
            var dbObjectCacheInitializationAndUpdateTasks = new List<Task>();

            // Update the in-memory cache of database objects that correspond with Geotab objects.
            if (dbDiagnosticId2ObjectCache.IsInitialized == false)
            {
                dbObjectCacheInitializationAndUpdateTasks.Add(dbDiagnosticId2ObjectCache.InitializeAsync(Databases.AdapterDatabase));
            }

            await Task.WhenAll(dbObjectCacheInitializationAndUpdateTasks);
        }

        /// <summary>
        /// Maps a <see cref="FaultData"/> object to <see cref="DbFaultData2"/> and <see cref="DbFaultDataLocation2"/> entities and adds them to the respective lists.
        /// </summary>
        void MapFaultDataToDbEntities(FaultData faultData, long faultDataDeviceId, long faultDataDiagnosticDbId, long? faultDataDismissUserId, List<DbFaultData2> dbFaultData2sToPersist, List<DbFaultDataLocation2> dbFaultDataLocation2sToPersist)
        {
            var dbFaultData2 = geotabFaultDataDbFaultData2ObjectMapper.CreateEntity(faultData, faultDataDeviceId, faultDataDiagnosticDbId, faultDataDismissUserId, adapterConfiguration.PopulateEffectOnComponentAndRecommendation);
            dbFaultData2sToPersist.Add(dbFaultData2);

            DbFaultDataLocation2 dbFaultDataLocation2 = new()
            {
                id = dbFaultData2.id,
                DeviceId = dbFaultData2.DeviceId,
                DateTime = dbFaultData2.DateTime,
                DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                LongLatProcessed = false,
                RecordLastChangedUtc = dbFaultData2.RecordCreationTimeUtc
            };
            dbFaultDataLocation2sToPersist.Add(dbFaultDataLocation2);
        }

        /// <summary>
        /// Phase 2 of the mapping. Refreshes the database cache of diagnostic Ids, at most once a minute (each refresh reads the whole DiagnosticIds2 table; a record that has to wait for the next one stays held and loses nothing). Then maps, with this batch, the held records whose diagnostics have arrived and the deferred records of this batch that now resolve, and holds the deferred records still unresolved, unless their diagnostic was given up on. Then skips, each with a warning, the held records that reached the age bound and those over the capacity bound, giving up their diagnostics; neither bound touches a record being written. Every diagnostic still awaited is registered with the <see cref="IUnknownDiagnosticIdTracker"/> on every iteration: that is what wakes DiagnosticProcessor2 early, whatever its configured update interval.
        /// </summary>
        async Task ResolveDeferredAndHeldFaultDatasAsync(List<DeferredFaultData> deferredFaultDatas, Dictionary<string, TimeSpan> supersededDeferralTimes, List<string> faultDataIdsWrittenFromBuffer, List<DbFaultData2> dbFaultData2sToPersist, List<DbFaultDataLocation2> dbFaultDataLocation2sToPersist)
        {
            var maximumActiveAgeMinutes = UnresolvedDiagnosticRecordBuffer<DeferredFaultData>.MaximumActiveAge.TotalMinutes;
            var givenUpMemoryMinutes = UnresolvedDiagnosticRecordBuffer<DeferredFaultData>.GivenUpMemory.TotalMinutes;

            if (unresolvedDiagnosticRecordBuffer.IsForcedCacheRefreshDue())
            {
                logger.Debug($"{deferredFaultDatas.Count} {nameof(FaultData)} record(s) deferred due to unknown diagnostic IDs, and {unresolvedDiagnosticRecordBuffer.Count} held from earlier batches. Forcing DB cache refresh and retrying.");
                await dbDiagnosticId2ObjectCache.UpdateAsync(true);
                unresolvedDiagnosticRecordBuffer.RecordForcedCacheRefresh();
            }

            // Held records whose diagnostics have arrived are mapped now, so that they are stamped as this batch's rows and covered by its manifest entry.
            foreach (var heldRecord in unresolvedDiagnosticRecordBuffer.Entries)
            {
                var heldFaultData = heldRecord.Item;
                var heldFaultDataDiagnosticDbId = await TryResolveDiagnosticDbIdAsync(heldFaultData.FaultData.Diagnostic.Id);
                if (heldFaultDataDiagnosticDbId == null)
                {
                    continue;
                }
                MapFaultDataToDbEntities(heldFaultData.FaultData, heldFaultData.DeviceId, (long)heldFaultDataDiagnosticDbId, heldFaultData.DismissUserId, dbFaultData2sToPersist, dbFaultDataLocation2sToPersist);
                faultDataIdsWrittenFromBuffer.Add(heldRecord.RecordId);
            }

            var skippedDiagnosticIdStrings = new List<string>();
            var newlyHeldRecordIds = new List<string>();
            foreach (var deferredFaultData in deferredFaultDatas)
            {
                var faultData = deferredFaultData.FaultData;
                var faultDataDiagnosticId = faultData.Diagnostic.Id;
                var faultDataDiagnosticDbId = await TryResolveDiagnosticDbIdAsync(faultDataDiagnosticId);
                if (faultDataDiagnosticDbId != null)
                {
                    logger.Debug($"{nameof(FaultData)} with GeotabId '{faultData.Id}' resolved on retry after DB cache refresh.");
                    MapFaultDataToDbEntities(faultData, deferredFaultData.DeviceId, (long)faultDataDiagnosticDbId, deferredFaultData.DismissUserId, dbFaultData2sToPersist, dbFaultDataLocation2sToPersist);
                    continue;
                }

                // Checked only now, after the refresh, so that a diagnostic given up on that has since arrived doesn't get its records skipped.
                var faultDataDiagnosticIdString = geotabIdConverter.ToGuidString(faultDataDiagnosticId);
                if (unresolvedDiagnosticRecordBuffer.IsGivenUp(faultDataDiagnosticIdString))
                {
                    logger.Warn($"Could not process {nameof(FaultData)} with GeotabId '{faultData.Id}' because a {nameof(DbDiagnosticId2)} with a {nameof(DbDiagnosticId2.GeotabId)} matching the {nameof(FaultData.Diagnostic)}.{nameof(FaultData.Diagnostic.Id)} '{faultDataDiagnosticId}' could not be found; its diagnostic was given up on, and its records are skipped until it arrives or until {givenUpMemoryMinutes} minutes of processing time pass without its records. Record skipped.");
                    skippedDiagnosticIdStrings.Add(faultDataDiagnosticIdString);
                    continue;
                }

                // A record delivered again keeps the age of its earlier copy.
                var faultDataId = faultData.Id.ToString();
                unresolvedDiagnosticRecordBuffer.Add(faultDataId, faultDataDiagnosticIdString, deferredFaultData, faultDataGeotabObjectFeeder.LastFeedVersion, supersededDeferralTimes.TryGetValue(faultDataId, out var deferredAt) ? deferredAt : null);
                newlyHeldRecordIds.Add(faultDataId);
            }

            var skippedRecordIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expiredRecord in unresolvedDiagnosticRecordBuffer.RemoveExpired(faultDataIdsWrittenFromBuffer))
            {
                skippedRecordIds.Add(expiredRecord.RecordId);
                logger.Warn($"Could not process {nameof(FaultData)} with GeotabId '{expiredRecord.Item.FaultData.Id}' because a {nameof(DbDiagnosticId2)} with a {nameof(DbDiagnosticId2.GeotabId)} matching the {nameof(FaultData.Diagnostic)}.{nameof(FaultData.Diagnostic.Id)} '{expiredRecord.Item.FaultData.Diagnostic.Id}' could not be found within {maximumActiveAgeMinutes} minutes of processing time. Record skipped.");
                skippedDiagnosticIdStrings.Add(expiredRecord.DiagnosticIdString);
            }

            foreach (var (diagnosticIdString, trimmedRecords) in unresolvedDiagnosticRecordBuffer.TrimToCapacity(faultDataIdsWrittenFromBuffer))
            {
                skippedRecordIds.UnionWith(trimmedRecords.Select(trimmedRecord => trimmedRecord.RecordId));
                logger.Warn($"{trimmedRecords.Count} {nameof(FaultData)} record(s) whose {nameof(FaultData.Diagnostic)}.{nameof(FaultData.Diagnostic.Id)} '{trimmedRecords[0].Item.FaultData.Diagnostic.Id}' could not be found were skipped, and its further records are skipped until it arrives: more than {UnresolvedDiagnosticRecordBuffer<DeferredFaultData>.Capacity} records were waiting for their diagnostics.");
                skippedDiagnosticIdStrings.Add(diagnosticIdString);
            }

            // Register every diagnostic still awaited, and those just skipped or given up on, for out-of-cycle DiagnosticProcessor2 sync.
            var faultDataIdsBeingWritten = new HashSet<string>(faultDataIdsWrittenFromBuffer, StringComparer.Ordinal);
            var awaitedDiagnosticIdStrings = unresolvedDiagnosticRecordBuffer.Entries
                .Where(heldRecord => faultDataIdsBeingWritten.Contains(heldRecord.RecordId) == false)
                .Select(heldRecord => heldRecord.DiagnosticIdString)
                .Concat(skippedDiagnosticIdStrings)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (awaitedDiagnosticIdStrings.Count > 0)
            {
                unknownDiagnosticIdTracker.RegisterUnknownDiagnosticIdStrings(awaitedDiagnosticIdStrings);
            }

            // Only the records still held count: the bounds above may already have skipped some of those held in this iteration.
            var stillHeldRecordCount = newlyHeldRecordIds.Count(recordId => skippedRecordIds.Contains(recordId) == false);
            if (stillHeldRecordCount > 0)
            {
                logger.Info($"{stillHeldRecordCount} {nameof(FaultData)} record(s) refer to diagnostics not yet in the adapter database; they will be retried for up to {maximumActiveAgeMinutes} minutes of processing time.");
            }
            if (faultDataIdsWrittenFromBuffer.Count > 0)
            {
                logger.Info($"{faultDataIdsWrittenFromBuffer.Count} {nameof(FaultData)} record(s) whose diagnostics have arrived are written with this batch.");
            }
        }

        /// <summary>
        /// Before a fatal exception stops the process, warns how many held records it loses for good: those from batches at or before the last saved feed version, which the feed won't fetch again.
        /// </summary>
        void LogHeldRecordsLostOnFatalStop()
        {
            var lostRecordCount = unresolvedDiagnosticRecordBuffer.CountFromBatchesAtOrBefore(lastSavedFeedVersion);
            if (lostRecordCount > 0)
            {
                logger.Warn($"{lostRecordCount} {nameof(FaultData)} record(s) waiting for their diagnostics will be lost: the process is stopping.");
            }
        }

        /// <summary>
        /// Attempts to resolve the database ID for a diagnostic from the <see cref="dbDiagnosticId2ObjectCache"/>. Returns <c>null</c> if the diagnostic is not found in the cache.
        /// </summary>
        async Task<long?> TryResolveDiagnosticDbIdAsync(Id diagnosticId)
        {
            var diagnosticGeotabIdType = geotabIdConverter.GetGeotabIdType(diagnosticId);
            if (diagnosticGeotabIdType == GeotabIdType.GuidId)
            {
                var diagnosticGuid = geotabIdConverter.ToGuid(diagnosticId);
                return await dbDiagnosticId2ObjectCache.GetObjectIdByGeotabGUIDAsync(diagnosticGuid);
            }
            else if (diagnosticGeotabIdType == GeotabIdType.NamedGuidId || diagnosticGeotabIdType == GeotabIdType.ShimId)
            {
                var diagnosticGuidString = geotabIdConverter.ToGuidString(diagnosticId);
                return await dbDiagnosticId2ObjectCache.GetObjectIdByGeotabGUIDStringAsync(diagnosticGuidString);
            }
            return null;
        }

        /// <summary>
        /// Starts the current <see cref="FaultDataProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.FaultDataProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.FaultDataProcessor2, adapterConfiguration.EnableFaultDataFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.FaultDataProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
                        await adapterUOW.CommitAsync();
                    }
                    catch (Exception ex)
                    {
                        exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                        await adapterUOW.RollBackAsync();
                        throw;
                    }
                }
            }, new Context());

            // Register this service with the StateMachine. Set mustPauseForDatabaseMaintenance to true if the service is enabled or false otherwise.
            stateMachine.RegisterService(nameof(FaultDataProcessor2), adapterConfiguration.EnableFaultDataFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableFaultDataFeed == true)
            {
                logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
                await base.StartAsync(cancellationToken);
            }
            else
            {
                logger.Warn($"******** WARNING - SERVICE DISABLED: The {CurrentClassName} service has not been enabled and will NOT be started.");
            }
        }

        /// <summary>
        /// Stops the current <see cref="FaultDataProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(FaultDataProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            await base.StopAsync(cancellationToken);

            // The buffer is read only once the loop, its only other user, has ended. Held records from batches after the last saved feed version are fetched again after a restart, so they aren't counted.
            if (ExecuteTask == null || ExecuteTask.IsCompleted)
            {
                var droppedRecordCount = unresolvedDiagnosticRecordBuffer.CountFromBatchesAtOrBefore(lastSavedFeedVersion);
                if (droppedRecordCount > 0)
                {
                    logger.Warn($"{droppedRecordCount} {nameof(FaultData)} record(s) waiting for their diagnostics are dropped by this stop and will not be fetched again.");
                }
            }
            else
            {
                logger.Warn($"{CurrentClassName} stopped before its loop had ended: any {nameof(FaultData)} records waiting for their diagnostics are dropped by this stop; their number was not read.");
            }
        }
    }
}
