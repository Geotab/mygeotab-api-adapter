using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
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
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BinaryData = Geotab.Checkmate.ObjectModel.BinaryData;

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that extracts <see cref="BinaryData"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class BinaryDataProcessor2 : BackgroundService
    {
        bool feedVersionRollbackRequired = false;

        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<BinaryDataProcessor2> awaiter;
        readonly IExceptionHelper exceptionHelper;
        readonly IForeignKeyServiceDependencyMap binaryDataForeignKeyServiceDependencyMap;
        readonly IGenericEntityPersister<DbBinaryData2> dbBinaryData2EntityPersister;
        readonly IGenericGeotabObjectFeeder<BinaryData> binaryDataGeotabObjectFeeder;
        readonly IGeotabBinaryDataDbBinaryData2ObjectMapper geotabBinaryDataDbBinaryData2ObjectMapper;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IStoredFeedRecordIdReader storedFeedRecordIdReader;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="BinaryDataProcessor"/> class.
        /// </summary>
        public BinaryDataProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<BinaryDataProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister, IGenericEntityPersister<DbBinaryData2> dbBinaryData2EntityPersister, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabIdConverter geotabIdConverter, IGenericGeotabObjectFeeder<BinaryData> binaryDataGeotabObjectFeeder, IGeotabBinaryDataDbBinaryData2ObjectMapper geotabBinaryDataDbBinaryData2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IStoredFeedRecordIdReader storedFeedRecordIdReader, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbBinaryData2EntityPersister = dbBinaryData2EntityPersister;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.geotabIdConverter = geotabIdConverter;
            this.binaryDataGeotabObjectFeeder = binaryDataGeotabObjectFeeder;
            this.geotabBinaryDataDbBinaryData2ObjectMapper = geotabBinaryDataDbBinaryData2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;

            this.adapterContext = adapterContext;
            this.storedFeedRecordIdReader = storedFeedRecordIdReader;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            // Setup the foreign key service dependency map.
            binaryDataForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_BinaryData2_Devices2", AdapterService.DeviceProcessor2)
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
            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.BinaryDataFeedIntervalSeconds);

            while (!stopToken.IsCancellationRequested)
            {
                // Wait if necessary.
                var prerequisiteServices = new List<AdapterService>
                {
                    AdapterService.DatabaseMaintenanceService2,
                    AdapterService.DeviceProcessor2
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
                        var dbOServiceTracking = await serviceTracker.GetBinaryDataService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (binaryDataGeotabObjectFeeder.IsInitialized == false)
                        {
                            await binaryDataGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.BinaryDataFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            binaryDataGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;
                        }

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of BinaryData objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => binaryDataGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned BinaryDatas.
                        var binaryDatas = binaryDataGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbBinaryData2sToPersist = new List<DbBinaryData2>();
                        if (binaryDatas.Count != 0)
                        {
                            // Apply tracked device filter (if configured in appsettings.json).
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            var filteredBinaryDatas = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, binaryDatas), stopToken);

                            // Map the BinaryDatas to DbBinaryData2s.
                            foreach (var binaryData in filteredBinaryDatas)
                            {
                                long? binaryDataDeviceId = null;
                                if (binaryData.Device != null && binaryData.Device.Id != null)
                                {
                                    binaryDataDeviceId = geotabIdConverter.ToLong(binaryData.Device.Id);
                                }

                                if (binaryDataDeviceId == null)
                                {
                                    logger.Warn($"Could not process {nameof(BinaryData)} with GeotabId {binaryData.Id}' because its {nameof(BinaryData.Device)} is null.");
                                    continue;
                                }

                                var dbBinaryData2 = geotabBinaryDataDbBinaryData2ObjectMapper.CreateEntity(binaryData, binaryDataDeviceId.Value);
                                dbBinaryData2sToPersist.Add(dbBinaryData2);
                            }
                        }

                        stopToken.ThrowIfCancellationRequested();

                        // Set only after the batch's write failed on a duplicate key, for the one more write below that leaves out the records already stored.
                        var skipStoredRecords = false;
                        StoredFeedRecordFilterResult<DbBinaryData2, Guid> storedRecordSkip = null;

                        // Persist changes to database.
                        Func<Context, CancellationToken, Task> persistBatchAsync = async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    var rowsToPersist = dbBinaryData2sToPersist;
                                    if (skipStoredRecords)
                                    {
                                        // Read in this unit of work, on the connection that writes the rows, before any write, and again in every attempt: an attempt whose commit the database applied although it was reported as failed leaves its rows stored, and the next attempt finds them. The batch's list stays as it is, so each attempt starts from the whole batch.
                                        var storedIds = await storedFeedRecordIdReader.GetStoredIdsAsync(adapterContext, StoredFeedRecordTable.BinaryData2, dbBinaryData2sToPersist.ConvertAll(row => (row.id, row.DateTime)), cancellationTokenSource.Token);
                                        storedRecordSkip = StoredFeedRecordFilter.Filter(dbBinaryData2sToPersist, row => row.id, storedIds);
                                        rowsToPersist = storedRecordSkip.KeptRows;
                                    }

                                    // DbBinaryData2:
                                    await dbBinaryData2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, rowsToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    // DbOServiceTracking:
                                    if (dbBinaryData2sToPersist.Count != 0)
                                    {
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.BinaryDataProcessor2, binaryDataGeotabObjectFeeder.LastFeedRetrievalTimeUtc, binaryDataGeotabObjectFeeder.LastFeedVersion);
                                    }
                                    else
                                    {
                                        // No BinaryDatas were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.BinaryDataProcessor2, DateTime.UtcNow, binaryDataGeotabObjectFeeder.LastFeedVersion);
                                    }

                                    // Cloud Analytics Publisher batch manifest: with the switch on, a batch with rows is recorded in this unit of work, on the connection that writes its rows. The entry counts the rows this unit of work writes: none, and no entry, when every record was already stored.
                                    if (adapterConfiguration.EnableBatchManifest == true && rowsToPersist.Count != 0)
                                    {
                                        var manifestStream = GcapStreamCatalog.GetByTableName("BinaryData2");
                                        var manifestStamps = GcapTimeRange.Of(rowsToPersist, entity => entity.RecordCreationTimeUtc).Value;
                                        var manifestLocator = GcapLocatorChooser.ChooseForWindowsOnly(manifestStream, rowsToPersist.ConvertAll(entity => entity.DateTime));
                                        await gcapBatchManifestRecorder.RecordInsertOnlyFeedBatchAsync(adapterContext, GcapManifestEntry.ForInsertOnlyFeed(manifestStream, binaryDataGeotabObjectFeeder.LastFeedVersion, rowsToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestLocator));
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
                        catch (Exception exception) when (dbBinaryData2sToPersist.Count != 0 && DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(exception))
                        {
                            // MyGeotab can send a record again after it was stored, and a commit the database applied although it was reported as failed is retried: either way, the batch's write fails on a duplicate key. The records already stored are skipped, keeping the stored rows, and the others are written by one more write. If that write fails too, its failure goes on to the catch blocks below, as any other failure does. Nothing of this runs on the normal path.
                            logger.Info(StoredFeedRecordFilter.CheckingMessage(nameof(BinaryData), "BinaryData2", dbBinaryData2sToPersist.Count));
                            skipStoredRecords = true;
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(persistBatchAsync, new Context(), stopToken);
                            StoredFeedRecordFilter.LogSkipped(logger, nameof(BinaryData), storedRecordSkip, row => row.GeotabId);
                        }

                        // The batch is committed: the next iteration needs no rollback.
                        feedVersionRollbackRequired = false;

                        // Clear FeedResultData.
                        binaryDataGeotabObjectFeeder.FeedResultData.Clear();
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
                        if (!string.IsNullOrEmpty(violatedConstraint) && binaryDataForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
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
                            stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                        }
                    }
                    else
                    {
                        // Not an FK violation. Treat as fatal.
                        exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
                        stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                    }
                }

                // If the feed is up-to-date, add a delay equivalent to the configured interval.
                if (binaryDataGeotabObjectFeeder.FeedCurrent == true)
                {
                    // Add a delay equivalent to the configured interval.
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// Starts the current <see cref="BinaryDataProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.BinaryDataProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.BinaryDataProcessor2, adapterConfiguration.EnableBinaryDataFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.BinaryDataProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(BinaryDataProcessor2), adapterConfiguration.EnableBinaryDataFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableBinaryDataFeed == true)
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
        /// Stops the current <see cref="BinaryDataProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(BinaryDataProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
