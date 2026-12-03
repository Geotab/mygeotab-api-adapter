using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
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

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that extracts <see cref="ZoneType"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class ZoneTypeProcessor2 : BackgroundService
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<ZoneTypeProcessor2> awaiter;
        readonly IBaseRepository<DbStgZoneType2> dbStgZoneType2Repo;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericGenericDbObjectCache<DbZoneType2, AdapterGenericDbObjectCache<DbZoneType2>> dbZoneType2ObjectCache;
        readonly IGenericEntityPersister<DbStgZoneType2> dbStgZoneType2EntityPersister;
        readonly IGenericGeotabObjectCacher<ZoneType> zoneTypeGeotabObjectCacher;
        readonly IGeotabZoneTypeDbStgZoneType2ObjectMapper geotabZoneTypeDbStgZoneType2ObjectMapper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="ZoneTypeProcessor2"/> class.
        /// </summary>
        public ZoneTypeProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<ZoneTypeProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericGenericDbObjectCache<DbZoneType2, AdapterGenericDbObjectCache<DbZoneType2>> dbZoneType2ObjectCache, IGenericEntityPersister<DbStgZoneType2> dbStgZoneType2EntityPersister, IGeotabZoneTypeDbStgZoneType2ObjectMapper geotabZoneTypeDbStgZoneType2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericGeotabObjectCacher<ZoneType> zoneTypeGeotabObjectCacher, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbZoneType2ObjectCache = dbZoneType2ObjectCache;
            this.dbStgZoneType2EntityPersister = dbStgZoneType2EntityPersister;
            this.geotabZoneTypeDbStgZoneType2ObjectMapper = geotabZoneTypeDbStgZoneType2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
            this.zoneTypeGeotabObjectCacher = zoneTypeGeotabObjectCacher;

            dbStgZoneType2Repo = new BaseRepository<DbStgZoneType2>(adapterContext);

            this.adapterContext = adapterContext;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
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

            const string MergeFunctionSQL_Postgres = @"SELECT public.""spMerge_stg_ZoneTypes2""(@SetEntityStatusDeletedForMissingZoneTypes::boolean);";
            const string MergeProcedureSQL_SQLServer = @"EXEC [dbo].[spMerge_stg_ZoneTypes2] @SetEntityStatusDeletedForMissingZoneTypes = @SetEntityStatusDeletedForMissingZoneTypes;";
            const string TruncateStagingTableSQL_Postgres = @"TRUNCATE TABLE public.""stg_ZoneTypes2"";";
            const string TruncateStagingTableSQL_SQLServer = @"TRUNCATE TABLE [dbo].[stg_ZoneTypes2];";

            MethodBase methodBase = MethodBase.GetCurrentMethod();
            var delayTimeSpan = TimeSpan.FromMinutes(adapterConfiguration.ZoneTypeCacheUpdateIntervalMinutes);

            while (!stopToken.IsCancellationRequested)
            {
                // Wait if necessary.
                var prerequisiteServices = new List<AdapterService> 
                { 
                    AdapterService.DatabaseMaintenanceService2 
                };
                await awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stopToken);
                await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(stopToken);
                await awaiter.WaitForConnectivityRestorationIfNeededAsync(stopToken);

                // The awaiter's waits return at a stop without throwing: start no iteration after one.
                stopToken.ThrowIfCancellationRequested();

                try
                {
                    logger.Trace($"Started iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

                    using (var cancellationTokenSource = new CancellationTokenSource())
                    {
                        await InitializeOrUpdateCachesAsync(cancellationTokenSource, stopToken);

                        var dbStgZoneType2sToPersist = new List<DbStgZoneType2>();

                        // Only propagate the cache to database if the cache has been updated since the last time it was propagated to database.
                        if (zoneTypeGeotabObjectCacher.LastUpdatedTimeUTC > zoneTypeGeotabObjectCacher.LastPropagatedToDatabaseTimeUtc)
                        {
                            // Iterate through the in-memory cache of Geotab ZoneType objects that were added or updated in the last cache update, mapping them to corresponding DbStgZoneType2 entities and adding them to the list of DbStgZoneType2 objects to persist. Note that deduplication logic is contained in the database.
                            foreach (var zoneType in zoneTypeGeotabObjectCacher.GeotabObjectsChangedInLastUpdate)
                            {
                                var newdbStgZoneType2 = geotabZoneTypeDbStgZoneType2ObjectMapper.CreateEntity(zoneType);
                                dbStgZoneType2sToPersist.Add(newdbStgZoneType2);
                            }

                            stopToken.ThrowIfCancellationRequested();
                        }
                        else
                        {
                            logger.Debug($"ZoneType cache in database is up-to-date.");
                        }

                        // Persist changes to database. Step 1: Persist the DbStgZoneType2 entities.
                        if (dbStgZoneType2sToPersist.Count != 0)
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
                                        await dbStgZoneType2Repo.ExecuteAsync(sql, null, cancellationTokenSource, true, adapterContext);

                                        // DbStgZoneType2:
                                        await dbStgZoneType2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgZoneType2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);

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

                        // Persist changes to database. Step 2: Merge the DbStgZoneType2 entities into the DbZoneType2 table and update the DbOServiceTracking table.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    if (dbStgZoneType2sToPersist.Count != 0)
                                    {
                                        // Define parameters for the merge procedure.
                                        var setEntityStatusDeletedForMissingZoneTypes = false;
                                        if (zoneTypeGeotabObjectCacher.LastCacheOperationType == CacheOperationType.Refresh)
                                        {
                                            setEntityStatusDeletedForMissingZoneTypes = true;
                                        }
                                        var parameters = new[]
                                        {
                                        new { SetEntityStatusDeletedForMissingZoneTypes = setEntityStatusDeletedForMissingZoneTypes }
                                    };

                                        // Build the SQL statement to execute the merge procedure.
                                        var sql = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => MergeFunctionSQL_Postgres,
                                            ConnectionInfo.DataAccessProviderType.SQLServer => MergeProcedureSQL_SQLServer,
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };

                                        // Cloud Analytics Publisher batch manifest: a refresh marks the rows missing from it deleted and stamps them with the database's clock, so with the switch on, its
                                        // entry needs that clock as the merge starts.
                                        DateTime? manifestRefreshStartedDbUtc = null;
                                        if (adapterConfiguration.EnableBatchManifest == true && setEntityStatusDeletedForMissingZoneTypes)
                                        {
                                            manifestRefreshStartedDbUtc = await gcapBatchManifestRecorder.ReadDatabaseUtcNowAsync(adapterContext);
                                        }

                                        // Execute the merge procedure.
                                        await dbStgZoneType2Repo.ExecuteAsync(sql, parameters, cancellationTokenSource);

                                        // Cloud Analytics Publisher batch manifest: with the switch on, the merge is recorded in this unit of work, on the connection that runs it.
                                        if (adapterConfiguration.EnableBatchManifest == true)
                                        {
                                            var manifestStamps = GcapTimeRange.Of(dbStgZoneType2sToPersist, entity => entity.RecordLastChangedUtc).Value;
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForReference(GcapStreamCatalog.GetByTableName("ZoneTypes2"), dbStgZoneType2sToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestRefreshStartedDbUtc));
                                        }
                                    }

                                    // DbOServiceTracking:
                                    await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.ZoneTypeProcessor2, DateTime.UtcNow);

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

                        // If there were any changes, force the DbZoneType2 cache to be updated so that the changes are immediately available to other consumers.
                        if (dbStgZoneType2sToPersist.Count != 0)
                        {
                            await dbZoneType2ObjectCache.UpdateAsync(true);
                        }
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
                    exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
                    stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
                }

                // Add a delay equivalent to the configured interval.
                await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Update, stopToken);
            }
        }

        /// <summary>
        /// Initializes and/or updates any caches used by this class.
        /// </summary>
        /// <returns></returns>
        async Task InitializeOrUpdateCachesAsync(CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            // Update the in-memory cache of database objects that correspond with Geotab objects. Awaited first, on its own: the service can count as paused for database maintenance during the call to MyGeotab below, so no read from the adapter database may still be running then.
            if (dbZoneType2ObjectCache.IsInitialized == false)
            {
                await dbZoneType2ObjectCache.InitializeAsync(Databases.AdapterDatabase);
            }

            // Update the in-memory cache of Geotab objects obtained via API from the MyGeotab database. Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
            if (zoneTypeGeotabObjectCacher.IsInitialized == false)
            {
                await awaiter.WaitForMyGeotabCallAsync(() => zoneTypeGeotabObjectCacher.InitializeAsync(cancellationTokenSource, adapterConfiguration.ZoneTypeCacheIntervalDailyReferenceStartTimeUTC, adapterConfiguration.ZoneTypeCacheUpdateIntervalMinutes, adapterConfiguration.ZoneTypeCacheRefreshIntervalMinutes, myGeotabAPIHelper.GetFeedResultLimitDefault, false), stopToken);
            }
            else
            {
                await awaiter.WaitForMyGeotabCallAsync(() => zoneTypeGeotabObjectCacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource), stopToken);
            }
        }

        /// <summary>
        /// Starts the current <see cref="ZoneTypeProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.ZoneTypeProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.ZoneTypeProcessor2, adapterConfiguration.EnableZoneTypeCache);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.ZoneTypeProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(ZoneTypeProcessor2), adapterConfiguration.EnableZoneTypeCache);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableZoneTypeCache == true)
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
        /// Stops the current <see cref="ZoneTypeProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(ZoneTypeProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
