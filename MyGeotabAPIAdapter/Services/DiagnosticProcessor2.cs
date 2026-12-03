using Geotab.Checkmate.ObjectModel.Engine;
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
    /// A <see cref="BackgroundService"/> that extracts <see cref="Diagnostic"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class DiagnosticProcessor2 : BackgroundService
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        // The minimum time between the end of one iteration and an out-of-cycle iteration started because data processors reported unknown diagnostic IDs.
        static readonly TimeSpan MinimumIntervalBetweenOutOfCycleUpdates = TimeSpan.FromMinutes(1);

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<DiagnosticProcessor2> awaiter;
        readonly IBaseRepository<DbStgDiagnostic2> dbStgDiagnostic2Repo;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext> dbDiagnosticId2ObjectCache;
        readonly IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnostic2, AdapterDatabaseUnitOfWorkContext> dbDiagnostic2ObjectCache;
        readonly IGenericEntityPersister<DbStgDiagnostic2> dbStgDiagnostic2EntityPersister;
        readonly IGenericGeotabObjectCacher<Diagnostic> diagnosticGeotabObjectCacher;
        readonly IGeotabDiagnosticDbStgDiagnostic2ObjectMapper geotabDiagnosticDbStgDiagnostic2ObjectMapper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;
        readonly IUnknownDiagnosticIdTracker unknownDiagnosticIdTracker;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        // Whether an iteration of this service has merged the Diagnostic cache's changes into the database since the service started. Until one has, each iteration calls the cache's InitializeAsync, even if the cache is already initialized: after a restart, a diagnostic filterer can run the cache's initial refresh first (it initializes the cache itself if it isn't yet), and InitializeAsync, on an initialized cache, leaves that refresh's changed objects for this service to stage, where an update would clear them unstaged. Unknown diagnostic Ids reported meanwhile stay with the tracker, and their forced update runs at the next iteration, as it did after an initial refresh this service ran itself.
        bool diagnosticCacheChangesMerged;

        /// <summary>
        /// Initializes a new instance of the <see cref="DiagnosticProcessor2"/> class.
        /// </summary>
        public DiagnosticProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<DiagnosticProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext> dbDiagnosticId2ObjectCache, IGenericGeotabGUIDCacheableDbObjectCache2<DbDiagnostic2, AdapterDatabaseUnitOfWorkContext> dbDiagnostic2ObjectCache, IGenericEntityPersister<DbStgDiagnostic2> dbStgDiagnostic2EntityPersister, IGeotabDiagnosticDbStgDiagnostic2ObjectMapper geotabDiagnosticDbStgDiagnostic2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IUnknownDiagnosticIdTracker unknownDiagnosticIdTracker, IGenericGeotabObjectCacher<Diagnostic> diagnosticGeotabObjectCacher, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbDiagnosticId2ObjectCache = dbDiagnosticId2ObjectCache;
            this.dbDiagnostic2ObjectCache = dbDiagnostic2ObjectCache;
            this.dbStgDiagnostic2EntityPersister = dbStgDiagnostic2EntityPersister;
            this.geotabDiagnosticDbStgDiagnostic2ObjectMapper = geotabDiagnosticDbStgDiagnostic2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
            this.unknownDiagnosticIdTracker = unknownDiagnosticIdTracker;
            this.diagnosticGeotabObjectCacher = diagnosticGeotabObjectCacher;

            dbStgDiagnostic2Repo = new BaseRepository<DbStgDiagnostic2>(adapterContext);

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

            const string MergeFunctionSQL_Postgres = @"SELECT public.""spMerge_stg_Diagnostics2""(@SetEntityStatusDeletedForMissingDiagnostics::boolean);";
            const string MergeProcedureSQL_SQLServer = @"EXEC [dbo].[spMerge_stg_Diagnostics2] @SetEntityStatusDeletedForMissingDiagnostics = @SetEntityStatusDeletedForMissingDiagnostics;";
            const string TruncateStagingTableSQL_Postgres = @"TRUNCATE TABLE public.""stg_Diagnostics2"";";
            const string TruncateStagingTableSQL_SQLServer = @"TRUNCATE TABLE [dbo].[stg_Diagnostics2];";

            MethodBase methodBase = MethodBase.GetCurrentMethod();
            var delayTimeSpan = TimeSpan.FromMinutes(adapterConfiguration.DiagnosticCacheUpdateIntervalMinutes);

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

                        var dbStgDiagnostic2sToPersist = new List<DbStgDiagnostic2>();

                        // Only propagate the cache to database if the cache has been updated since the last time it was propagated to database.
                        if (diagnosticGeotabObjectCacher.LastUpdatedTimeUTC > diagnosticGeotabObjectCacher.LastPropagatedToDatabaseTimeUtc)
                        {
                            // Iterate through the in-memory cache of Geotab Diagnostic objects that were added or updated in the last cache update, mapping them to corresponding DbStgDiagnostic2 entities and adding them to the list of DbStgDiagnostic2 objects to persist. Note that deduplication logic is contained in the database.
                            foreach (var diagnostic in diagnosticGeotabObjectCacher.GeotabObjectsChangedInLastUpdate)
                            {
                                var newdbStgDiagnostic2 = geotabDiagnosticDbStgDiagnostic2ObjectMapper.CreateEntity(diagnostic);
                                dbStgDiagnostic2sToPersist.Add(newdbStgDiagnostic2);
                            }

                            stopToken.ThrowIfCancellationRequested();
                        }
                        else
                        {
                            logger.Debug($"Diagnostic cache in database is up-to-date.");
                        }

                        // Persist changes to database. Step 1: Persist the DbStgDiagnostic2 entities.
                        if (dbStgDiagnostic2sToPersist.Count != 0)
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
                                        await dbStgDiagnostic2Repo.ExecuteAsync(sql, null, cancellationTokenSource, true, adapterContext);

                                        // DbStgDiagnostic2:
                                        await dbStgDiagnostic2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgDiagnostic2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);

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

                        // Persist changes to database. Step 2: Merge the DbStgDiagnostic2 entities into the DbDiagnostic2 table and update the DbOServiceTracking table.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    if (dbStgDiagnostic2sToPersist.Count != 0)
                                    {
                                        // Define parameters for the merge procedure.
                                        var setEntityStatusDeletedForMissingDiagnostics = false;
                                        if (diagnosticGeotabObjectCacher.LastCacheOperationType == CacheOperationType.Refresh)
                                        {
                                            setEntityStatusDeletedForMissingDiagnostics = true;
                                        }
                                        var parameters = new[]
                                        {
                                        new { SetEntityStatusDeletedForMissingDiagnostics = setEntityStatusDeletedForMissingDiagnostics }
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
                                        if (adapterConfiguration.EnableBatchManifest == true && setEntityStatusDeletedForMissingDiagnostics)
                                        {
                                            manifestRefreshStartedDbUtc = await gcapBatchManifestRecorder.ReadDatabaseUtcNowAsync(adapterContext);
                                        }

                                        // Execute the merge procedure.
                                        await dbStgDiagnostic2Repo.ExecuteAsync(sql, parameters, cancellationTokenSource);

                                        // Cloud Analytics Publisher batch manifest: with the switch on, the merge is recorded in this unit of work, on the connection that runs it.
                                        if (adapterConfiguration.EnableBatchManifest == true)
                                        {
                                            var manifestStamps = GcapTimeRange.Of(dbStgDiagnostic2sToPersist, entity => entity.RecordLastChangedUtc).Value;
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForReference(GcapStreamCatalog.GetByTableName("Diagnostics2"), dbStgDiagnostic2sToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestRefreshStartedDbUtc));
                                        }
                                    }

                                    // DbOServiceTracking:
                                    await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DiagnosticProcessor2, DateTime.UtcNow);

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
                        diagnosticCacheChangesMerged = true;

                        // If there were any changes, force the DbDiagnostic2 and DbDiagnosticId2 caches to be updated so that the changes are immediately available to other consumers. Run tasks in parallel.
                        var dbDiagnosticCacheUpdateTasks = new List<Task>();
                        if (dbStgDiagnostic2sToPersist.Count != 0)
                        {
                            dbDiagnosticCacheUpdateTasks.Add(dbDiagnostic2ObjectCache.UpdateAsync(true));
                        }
                        if (dbStgDiagnostic2sToPersist.Count != 0)
                        {
                            dbDiagnosticCacheUpdateTasks.Add(dbDiagnosticId2ObjectCache.UpdateAsync(true));
                        }
                        await Task.WhenAll(dbDiagnosticCacheUpdateTasks);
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

                // Add a delay equivalent to the configured interval. End it early if data processors report unknown diagnostic IDs, so that the next iteration can force an out-of-cycle cache update to fetch any new diagnostics, but not before the minimum interval between out-of-cycle updates has elapsed.
                await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Update, stopToken, () => unknownDiagnosticIdTracker.HasUnknownDiagnosticIdStrings, MinimumIntervalBetweenOutOfCycleUpdates);
            }
        }

        /// <summary>
        /// Initializes and/or updates any caches used by this class.
        /// </summary>
        /// <returns></returns>
        async Task InitializeOrUpdateCachesAsync(CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            // Update the in-memory caches of database objects that correspond with Geotab objects. Awaited first, one after the other: the service can count as paused for database maintenance during the call to MyGeotab below, so no read from the adapter database may still be running then.
            if (dbDiagnostic2ObjectCache.IsInitialized == false)
            {
                await dbDiagnostic2ObjectCache.InitializeAsync(Databases.AdapterDatabase);
            }
            if (dbDiagnosticId2ObjectCache.IsInitialized == false)
            {
                await dbDiagnosticId2ObjectCache.InitializeAsync(Databases.AdapterDatabase);
            }

            // Update the in-memory cache of Geotab objects obtained via API from the MyGeotab database. Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
            // Until an iteration has merged the cache's changes, initialize rather than update: see diagnosticCacheChangesMerged.
            if (diagnosticGeotabObjectCacher.IsInitialized == false || diagnosticCacheChangesMerged == false)
            {
                await awaiter.WaitForMyGeotabCallAsync(() => diagnosticGeotabObjectCacher.InitializeAsync(cancellationTokenSource, adapterConfiguration.DiagnosticCacheIntervalDailyReferenceStartTimeUTC, adapterConfiguration.DiagnosticCacheUpdateIntervalMinutes, adapterConfiguration.DiagnosticCacheRefreshIntervalMinutes, myGeotabAPIHelper.GetFeedResultLimitDefault, true), stopToken);
            }
            else
            {
                // Check if data processors have reported unknown diagnostic IDs. If so, consume them and force an out-of-cycle update to fetch any new diagnostics from the MyGeotab API.
                bool forceGeotabCacheUpdate = unknownDiagnosticIdTracker.HasUnknownDiagnosticIdStrings;
                if (forceGeotabCacheUpdate)
                {
                    var consumedIds = unknownDiagnosticIdTracker.ConsumeUnknownDiagnosticIdStrings();
                    logger.Info($"Unknown diagnostic IDs were reported by data processors ({consumedIds.Count} unique ID(s)). Forcing out-of-cycle Diagnostic cache update.");
                }
                await awaiter.WaitForMyGeotabCallAsync(() => diagnosticGeotabObjectCacher.UpdateGeotabObjectCacheAsync(cancellationTokenSource, forceUpdate: forceGeotabCacheUpdate), stopToken);
            }
        }

        /// <summary>
        /// Starts the current <see cref="DiagnosticProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.DiagnosticProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.DiagnosticProcessor2, adapterConfiguration.EnableDiagnosticCache);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DiagnosticProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(DiagnosticProcessor2), adapterConfiguration.EnableDiagnosticCache);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableDiagnosticCache == true)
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
        /// Stops the current <see cref="DiagnosticProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(DiagnosticProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
