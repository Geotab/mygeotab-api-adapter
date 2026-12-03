using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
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

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that extracts <see cref="LogRecord"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class LogRecordProcessor2 : BackgroundService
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
        readonly IBackgroundServiceAwaiter<LogRecordProcessor2> awaiter;
        readonly IDbLogRecord2DbEntityMetadata2EntityMapper dbLogRecord2DbEntityMetadata2EntityMapper;
        readonly IExceptionHelper exceptionHelper;
        readonly IForeignKeyServiceDependencyMap logRecordForeignKeyServiceDependencyMap;
        readonly IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister;
        readonly IGenericEntityPersister<DbLogRecord2> dbLogRecord2EntityPersister;
        readonly IGenericGeotabObjectFeeder<LogRecord> logRecordGeotabObjectFeeder;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabLogRecordDbLogRecord2ObjectMapper geotabLogRecordDbLogRecord2ObjectMapper;
        readonly IMinimumIntervalSampler<LogRecord> minimumIntervalSampler;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IStoredFeedRecordIdReader storedFeedRecordIdReader;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="LogRecordProcessor"/> class.
        /// </summary>
        public LogRecordProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<LogRecordProcessor2> awaiter, IDbLogRecord2DbEntityMetadata2EntityMapper dbLogRecord2DbEntityMetadata2EntityMapper, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbEntityMetadata2> dbEntityMetadata2EntityPersister, IGenericEntityPersister<DbLogRecord2> dbLogRecord2EntityPersister, IGeotabDeviceFilterer geotabDeviceFilterer, IGenericGeotabObjectFeeder<LogRecord> logRecordGeotabObjectFeeder, IGeotabLogRecordDbLogRecord2ObjectMapper geotabLogRecordDbLogRecord2ObjectMapper, IMinimumIntervalSampler<LogRecord> minimumIntervalSampler, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IStoredFeedRecordIdReader storedFeedRecordIdReader, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.dbLogRecord2DbEntityMetadata2EntityMapper = dbLogRecord2DbEntityMetadata2EntityMapper;
            this.exceptionHelper = exceptionHelper;
            this.dbEntityMetadata2EntityPersister = dbEntityMetadata2EntityPersister;
            this.dbLogRecord2EntityPersister = dbLogRecord2EntityPersister;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.logRecordGeotabObjectFeeder = logRecordGeotabObjectFeeder;
            this.geotabLogRecordDbLogRecord2ObjectMapper = geotabLogRecordDbLogRecord2ObjectMapper;
            this.minimumIntervalSampler = minimumIntervalSampler;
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
            logRecordForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_LogRecords2_Devices2", AdapterService.DeviceProcessor2)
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
            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.LogRecordFeedIntervalSeconds);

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
                        var dbOServiceTracking = await serviceTracker.GetLogRecordService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (logRecordGeotabObjectFeeder.IsInitialized == false)
                        {
                            await logRecordGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.LogRecordFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            logRecordGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;
                        }

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of LogRecord objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => logRecordGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned LogRecords.
                        var logRecords = logRecordGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbLogRecord2sToPersist = new List<DbLogRecord2>();
                        var logRecord2DbEntityMetadata2sToPersist = new List<DbEntityMetadata2>();
                        if (logRecords.Count != 0)
                        {
                            // Apply tracked device filter and/or interval sampling (if configured in appsettings.json) and then map the LogRecords to DbLogRecord2s.
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            var filteredLogRecords = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, logRecords), stopToken);
                            filteredLogRecords = await minimumIntervalSampler.ApplyMinimumIntervalAsync(cancellationTokenSource, filteredLogRecords);
                            dbLogRecord2sToPersist = geotabLogRecordDbLogRecord2ObjectMapper.CreateEntities(filteredLogRecords);
                            logRecord2DbEntityMetadata2sToPersist = dbLogRecord2DbEntityMetadata2EntityMapper.CreateEntities(dbLogRecord2sToPersist);
                        }

                        stopToken.ThrowIfCancellationRequested();

                        // Set only after the batch's write failed on a duplicate key, for the one more write below that leaves out the records already stored.
                        var skipStoredRecords = false;
                        StoredFeedRecordFilterResult<DbLogRecord2, long> storedRecordSkip = null;

                        // Persist changes to database.
                        Func<Context, CancellationToken, Task> persistBatchAsync = async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    var rowsToPersist = dbLogRecord2sToPersist;
                                    var metadataToPersist = logRecord2DbEntityMetadata2sToPersist;
                                    if (skipStoredRecords)
                                    {
                                        // Read in this unit of work, on the connection that writes the rows, before any write, and again in every attempt: an attempt whose commit the database applied although it was reported as failed leaves its rows stored, and the next attempt finds them. The batch's lists stay as they are, so each attempt starts from the whole batch.
                                        var storedIds = await storedFeedRecordIdReader.GetStoredIdsAsync(adapterContext, StoredFeedRecordTable.LogRecords2, dbLogRecord2sToPersist.ConvertAll(row => (row.id, row.DateTime)), cancellationTokenSource.Token);
                                        storedRecordSkip = StoredFeedRecordFilter.Filter(dbLogRecord2sToPersist, row => row.id, storedIds);
                                        rowsToPersist = storedRecordSkip.KeptRows;
                                        // Mapped again from the rows written: EntityMetadata2 has no unique key, so a skipped record's metadata row would otherwise be written a second time.
                                        metadataToPersist = rowsToPersist.Count != 0 ? dbLogRecord2DbEntityMetadata2EntityMapper.CreateEntities(rowsToPersist) : new List<DbEntityMetadata2>();
                                    }

                                    // DbLogRecord2 and DbEntityMetadata2:
                                    await dbLogRecord2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, rowsToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    await dbEntityMetadata2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, metadataToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                    // DbOServiceTracking (for LogRecordProcessor):
                                    if (dbLogRecord2sToPersist.Count != 0)
                                    {
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.LogRecordProcessor2, logRecordGeotabObjectFeeder.LastFeedRetrievalTimeUtc, logRecordGeotabObjectFeeder.LastFeedVersion);
                                    }
                                    else
                                    {
                                        // No LogRecords were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.LogRecordProcessor2, DateTime.UtcNow, logRecordGeotabObjectFeeder.LastFeedVersion);
                                    }

                                    // Cloud Analytics Publisher batch manifest: with the switch on, a batch with rows is recorded in this unit of work, on the connection that writes its rows. The entry counts the rows this unit of work writes: none, and no entry, when every record was already stored.
                                    if (adapterConfiguration.EnableBatchManifest == true && rowsToPersist.Count != 0)
                                    {
                                        var manifestStream = GcapStreamCatalog.GetByTableName("LogRecords2");
                                        var manifestStamps = GcapTimeRange.Of(rowsToPersist, entity => entity.RecordCreationTimeUtc).Value;
                                        var manifestLocator = GcapLocatorChooser.ChooseForDeviceFeed(manifestStream, rowsToPersist.ConvertAll(entity => (entity.DeviceId, entity.DateTime)));
                                        await gcapBatchManifestRecorder.RecordInsertOnlyFeedBatchAsync(adapterContext, GcapManifestEntry.ForInsertOnlyFeed(manifestStream, logRecordGeotabObjectFeeder.LastFeedVersion, rowsToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestLocator));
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
                        catch (Exception exception) when (dbLogRecord2sToPersist.Count != 0 && DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(exception))
                        {
                            // MyGeotab can send a record again after it was stored, and a commit the database applied although it was reported as failed is retried: either way, the batch's write fails on a duplicate key. The records already stored are skipped, keeping the stored rows, and the others are written by one more write. If that write fails too, its failure goes on to the catch blocks below, as any other failure does. Nothing of this runs on the normal path.
                            logger.Info(StoredFeedRecordFilter.CheckingMessage(nameof(LogRecord), "LogRecords2", dbLogRecord2sToPersist.Count));
                            skipStoredRecords = true;
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(persistBatchAsync, new Context(), stopToken);
                            StoredFeedRecordFilter.LogSkipped(logger, nameof(LogRecord), storedRecordSkip, row => row.GeotabId);
                        }

                        // The batch is committed: the next iteration needs no rollback.
                        feedVersionRollbackRequired = false;

                        // Clear FeedResultData.
                        logRecordGeotabObjectFeeder.FeedResultData.Clear();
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
                        if (!string.IsNullOrEmpty(violatedConstraint) && logRecordForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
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
                if (logRecordGeotabObjectFeeder.FeedCurrent == true)
                {
                    // Add a delay equivalent to the configured interval.
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// Starts the current <see cref="LogRecordProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.LogRecordProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.LogRecordProcessor2, adapterConfiguration.EnableLogRecordFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.LogRecordProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(LogRecordProcessor2), adapterConfiguration.EnableLogRecordFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableLogRecordFeed == true)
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
        /// Stops the current <see cref="LogRecordProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(LogRecordProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
