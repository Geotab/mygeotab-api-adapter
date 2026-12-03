using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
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
    /// A <see cref="BackgroundService"/> that extracts <see cref="Trip"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class TripProcessor2 : BackgroundService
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
        readonly IBackgroundServiceAwaiter<TripProcessor2> awaiter;
        readonly IBaseRepository<DbStgTrip2> dbStgTrip2Repo;
        readonly IExceptionHelper exceptionHelper;
        readonly IForeignKeyServiceDependencyMap tripForeignKeyServiceDependencyMap;
        readonly IGenericEntityPersister<DbStgTrip2> dbStgTrip2EntityPersister;
        readonly IGenericGeotabObjectFeeder<Trip> tripGeotabObjectFeeder;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly IGeotabTripDbStgTrip2ObjectMapper geotabTripDbStgTrip2ObjectMapper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="TripProcessor2"/> class.
        /// </summary>
        public TripProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<TripProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbStgTrip2> dbStgTrip2EntityPersister, IGenericGeotabObjectFeeder<Trip> tripGeotabObjectFeeder, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabIdConverter geotabIdConverter, IGeotabTripDbStgTrip2ObjectMapper geotabTripDbStgTrip2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine,   IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbStgTrip2EntityPersister = dbStgTrip2EntityPersister;
            this.tripGeotabObjectFeeder = tripGeotabObjectFeeder;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.geotabIdConverter = geotabIdConverter;
            this.geotabTripDbStgTrip2ObjectMapper = geotabTripDbStgTrip2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;

            dbStgTrip2Repo = new BaseRepository<DbStgTrip2>(adapterContext);

            this.adapterContext = adapterContext;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            // Setup the foreign key service dependency map.
            tripForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_Trips2_Devices2", AdapterService.DeviceProcessor2)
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

            const string MergeFunctionSQL_Postgres = @"SELECT public.""spMerge_stg_Trips2""();";
            const string MergeProcedureSQL_SQLServer = @"EXEC [dbo].[spMerge_stg_Trips2];";
            const string TruncateStagingTableSQL_Postgres = @"TRUNCATE TABLE public.""stg_Trips2"";";
            const string TruncateStagingTableSQL_SQLServer = @"TRUNCATE TABLE [dbo].[stg_Trips2];";

            MethodBase methodBase = MethodBase.GetCurrentMethod();
            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.TripFeedIntervalSeconds);

            while (!stopToken.IsCancellationRequested)
            {
                // Wait if necessary.
                var prerequisiteServices = new List<AdapterService> 
                {
                    AdapterService.DatabaseMaintenanceService2,
                    AdapterService.DeviceProcessor2, 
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
                        var dbOServiceTracking = await serviceTracker.GetTripService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (tripGeotabObjectFeeder.IsInitialized == false)
                        {
                            await tripGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.TripFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            tripGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;
                        }

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of Trip objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => tripGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned Trips.
                        var trips = tripGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbStgTrip2sToPersist = new List<DbStgTrip2>();
                        if (trips.Count != 0)
                        {
                            // Apply tracked device filter and/or tracked diagnostic filter (if configured in appsettings.json).
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            var filteredTrips = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, trips), stopToken);

                            // Map the Trip objects to DbStgTrip2 entities, in feed order (see MapTripsToStaging).
                            dbStgTrip2sToPersist.AddRange(MapTripsToStaging(filteredTrips, geotabIdConverter, geotabTripDbStgTrip2ObjectMapper, logger));
                        }

                        stopToken.ThrowIfCancellationRequested();

                        // Persist changes to database. Step 1: Persist the DbStgTrip2 entities.
                        if (dbStgTrip2sToPersist.Count != 0)
                        {
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                            {
                                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                                {
                                    try
                                    {
                                        // Truncate staging table in case it contains any data:
                                        var sql = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => TruncateStagingTableSQL_Postgres,
                                            ConnectionInfo.DataAccessProviderType.SQLServer => TruncateStagingTableSQL_SQLServer,
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };
                                        await dbStgTrip2Repo.ExecuteAsync(sql, null, cancellationTokenSource, true, adapterContext);

                                        // DbStgTrip2:
                                        await dbStgTrip2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgTrip2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                        // Commit transactions:
                                        await adapterUOW.CommitAsync();
                                    }
                                    catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                                    {
                                        exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                        await adapterUOW.RollBackAsync();
                                        throw;
                                    }
                                }
                            }, new Context(), stopToken);
                        }

                        // Persist changes to database. Step 2: Merge the DbStgTrip2 entities into the DbTrip2 table and update the DbOServiceTracking table.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    if (dbStgTrip2sToPersist.Count != 0)
                                    {
                                        // Build the SQL statement to execute the merge procedure.
                                        var sql = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => MergeFunctionSQL_Postgres,
                                            ConnectionInfo.DataAccessProviderType.SQLServer => MergeProcedureSQL_SQLServer,
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };

                                        // Execute the merge procedure.
                                        await dbStgTrip2Repo.ExecuteAsync(sql, null, cancellationTokenSource);

                                        // Cloud Analytics Publisher batch manifest: with the switch on, the merge is recorded in this unit of work, on the connection that runs it. A staged row with no Start can't land (the column is NOT NULL), so only the others' keys count.
                                        if (adapterConfiguration.EnableBatchManifest == true && GcapTimeRange.Of(dbStgTrip2sToPersist, entity => entity.Start) is GcapTimeRange manifestKeys)
                                        {
                                            var manifestStream = GcapStreamCatalog.GetByTableName("Trips2");
                                            var manifestStamps = GcapTimeRange.Of(dbStgTrip2sToPersist, entity => entity.RecordLastChangedUtc).Value;
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForPartitionedUpsert(manifestStream, tripGeotabObjectFeeder.LastFeedVersion, dbStgTrip2sToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestKeys.Min, manifestKeys.Max));
                                        }
                                    }
                                  
                                    // DbOServiceTracking:
                                    if (dbStgTrip2sToPersist.Count != 0)
                                    {
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.TripProcessor2, tripGeotabObjectFeeder.LastFeedRetrievalTimeUtc, tripGeotabObjectFeeder.LastFeedVersion);
                                    }
                                    else
                                    {
                                        // No Trips were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.TripProcessor2, DateTime.UtcNow, tripGeotabObjectFeeder.LastFeedVersion);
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
                        }, new Context(), stopToken);

                        // The batch is committed: the next iteration needs no rollback.
                        feedVersionRollbackRequired = false;

                        // Clear FeedResultData.
                        tripGeotabObjectFeeder.FeedResultData.Clear();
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
                        if (!string.IsNullOrEmpty(violatedConstraint) && tripForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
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
                if (tripGeotabObjectFeeder.FeedCurrent == true)
                {
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// Returns <paramref name="trips"/> in the order in which MyGeotab's feed returned them: by <see cref="EntityWithVersion.Version"/>, ascending. The feeder holds a batch in a dictionary keyed by Id, which returns it in no particular order. A Trip that MyGeotab recalculates comes back twice in the feed, its old version deleted and under its old Id, then its new version under a new Id, and both are staged for the same DeviceId + Start. spMerge_stg_Trips2 keeps the one staged last (by RecordLastChangedUtc, which the mapper stamps as each Trip is mapped, then by staging id), so they must be mapped and staged in feed order, or the deleted version can win over the live one. The sort is stable; a Trip without a Version, which the feed does not return, goes last.
        /// </summary>
        /// <param name="trips">The Trips of a feed batch.</param>
        /// <returns>The Trips, ordered by Version.</returns>
        internal static List<Trip> OrderByFeedVersion(IEnumerable<Trip> trips)
        {
            return trips.OrderBy(trip => trip.Version ?? long.MaxValue).ToList();
        }

        /// <summary>
        /// Maps a feed batch of Trips to <see cref="DbStgTrip2"/> entities in feed order (<see cref="OrderByFeedVersion"/>), so that each entity's RecordLastChangedUtc, and its staging id once persisted, follow the feed. A Trip whose Device is null is skipped, with a warning.
        /// </summary>
        /// <param name="trips">The Trips of a feed batch, after the device filter.</param>
        /// <param name="geotabIdConverter">Converts Device and Driver Ids to the adapter's ids.</param>
        /// <param name="geotabTripDbStgTrip2ObjectMapper">Maps a Trip to a <see cref="DbStgTrip2"/>.</param>
        /// <param name="logger">The logger for the warning about a Trip whose Device is null.</param>
        /// <returns>The <see cref="DbStgTrip2"/> entities, in feed order.</returns>
        internal static List<DbStgTrip2> MapTripsToStaging(IEnumerable<Trip> trips, IGeotabIdConverter geotabIdConverter, IGeotabTripDbStgTrip2ObjectMapper geotabTripDbStgTrip2ObjectMapper, Logger logger)
        {
            var dbStgTrip2s = new List<DbStgTrip2>();
            foreach (var trip in OrderByFeedVersion(trips))
            {
                long? tripDeviceId = null;
                if (trip.Device != null)
                {
                    if (trip.Device.GetType() == typeof(NoDevice))
                    {
                        tripDeviceId = AdapterDbSentinelIdsForMYGKnownIds.NoDeviceId;
                    }
                    else if (trip.Device.Id != null)
                    {
                        tripDeviceId = geotabIdConverter.ToLong(trip.Device.Id);
                    }
                }
                if (tripDeviceId == null)
                {
                    logger.Warn($"Could not process {nameof(Trip)} with GeotabId '{trip.Id}' because its {nameof(Trip.Device)} is null.");
                    continue;
                }

                long? tripDriverId = null;
                if (trip.Driver != null)
                {
                    if (trip.Driver.GetType() == typeof(NoDriver))
                    {
                        tripDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                    }
                    else if (trip.Driver.GetType() == typeof(UnknownDriver))
                    {
                        tripDriverId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                    }
                    else if (trip.Driver.GetType() == typeof(NoUser))
                    {
                        tripDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                    }
                    else if (trip.Driver.Id != null)
                    {
                        tripDriverId = geotabIdConverter.ToLong(trip.Driver.Id);
                    }
                }

                var dbStgTrip2 = geotabTripDbStgTrip2ObjectMapper.CreateEntity(trip, (long)tripDeviceId, tripDriverId);
                dbStgTrip2s.Add(dbStgTrip2);
            }
            return dbStgTrip2s;
        }

        /// <summary>
        /// Starts the current <see cref="TripProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.TripProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.TripProcessor2, adapterConfiguration.EnableTripFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.TripProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(TripProcessor2), adapterConfiguration.EnableTripFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableTripFeed == true)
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
        /// Stops the current <see cref="TripProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(TripProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
