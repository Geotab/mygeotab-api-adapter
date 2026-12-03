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
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that extracts <see cref="DutyStatusLog"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class DutyStatusLogProcessor2 : BackgroundService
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
		readonly IBackgroundServiceAwaiter<DutyStatusLogProcessor2> awaiter;
        readonly IBaseRepository<DbStgDutyStatusLog2> dbStgDutyStatusLog2Repo;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericEntityPersister<DbStgDutyStatusLog2> dbStgDutyStatusLog2EntityPersister;
        readonly IGenericGeotabObjectFeeder<DutyStatusLog> dutyStatusLogGeotabObjectFeeder;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly IGeotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper geotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
		readonly IForeignKeyServiceDependencyMap dutyStatusLogForeignKeyServiceDependencyMap;
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="DutyStatusLogProcessor2"/> class.
        /// </summary>
		public DutyStatusLogProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<DutyStatusLogProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbStgDutyStatusLog2> dbStgDutyStatusLog2EntityPersister, IGenericGeotabObjectFeeder<DutyStatusLog> dutyStatusLogGeotabObjectFeeder, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabIdConverter geotabIdConverter, IGeotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper geotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
			this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbStgDutyStatusLog2EntityPersister = dbStgDutyStatusLog2EntityPersister;
            this.dutyStatusLogGeotabObjectFeeder = dutyStatusLogGeotabObjectFeeder;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.geotabIdConverter = geotabIdConverter;
            this.geotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper = geotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
			
			dbStgDutyStatusLog2Repo = new BaseRepository<DbStgDutyStatusLog2>(adapterContext);

            this.adapterContext = adapterContext;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
			
			// Setup the foreign key service dependency map.
            dutyStatusLogForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_DutyStatusLogs2_Devices2", AdapterService.DeviceProcessor2)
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

            const string MergeFunctionSQL_Postgres = @"SELECT public.""spMerge_stg_DutyStatusLogs2""();";
            const string MergeProcedureSQL_SQLServer = @"EXEC [dbo].[spMerge_stg_DutyStatusLogs2];";
            const string TruncateStagingTableSQL_Postgres = @"TRUNCATE TABLE public.""stg_DutyStatusLogs2"";";
            const string TruncateStagingTableSQL_SQLServer = @"TRUNCATE TABLE [dbo].[stg_DutyStatusLogs2];";
			
			MethodBase methodBase = MethodBase.GetCurrentMethod();
			var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.DutyStatusLogFeedIntervalSeconds);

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
                        var dbOServiceTracking = await serviceTracker.GetDutyStatusLogService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (dutyStatusLogGeotabObjectFeeder.IsInitialized == false)
                        {
                            await dutyStatusLogGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.DutyStatusLogFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            dutyStatusLogGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;
                        }

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of DutyStatusLog objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => dutyStatusLogGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned DutyStatusLogs.
                        var dutyStatusLogs = dutyStatusLogGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbStgDutyStatusLog2sToPersist = new List<DbStgDutyStatusLog2>();
                        if (dutyStatusLogs.Count != 0)
                        {
                            // Apply tracked device filter (if configured in appsettings.json).
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            var filteredDutyStatusLogs = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, dutyStatusLogs), stopToken);
							
							// Map the DutyStatusLog objects to DbStgDutyStatusLog2 entities.
                            foreach (var dutyStatusLog in filteredDutyStatusLogs)
                            {
                                // Process dutyStatusLog.Device:
                                long? dutyStatusLogDeviceId = null;
                                if (dutyStatusLog.Device != null)
                                {
                                    if (dutyStatusLog.Device.GetType() == typeof(NoDevice))
                                    {
                                        dutyStatusLogDeviceId = AdapterDbSentinelIdsForMYGKnownIds.NoDeviceId;
                                    }
                                    else if (dutyStatusLog.Device.Id != null)
                                    {
                                        dutyStatusLogDeviceId = geotabIdConverter.ToLong(dutyStatusLog.Device.Id);
                                    }
                                }

                                // Process dutyStatusLog.DriverId:
                                long? dutyStatusLogDriverId = null;
                                if (dutyStatusLog.Driver != null)
                                {
                                    if (dutyStatusLog.Driver.GetType() == typeof(NoDriver))
                                    {
                                        dutyStatusLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                    }
                                    else if (dutyStatusLog.Driver.GetType() == typeof(UnknownDriver))
                                    {
                                        dutyStatusLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                    }
                                    else if (dutyStatusLog.Driver.GetType() == typeof(NoUser))
                                    {
                                        dutyStatusLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                    }
                                    else if (dutyStatusLog.Driver.Id != null)
                                    {
                                        dutyStatusLogDriverId = geotabIdConverter.ToLong(dutyStatusLog.Driver.Id);
                                    }
                                }

                                // Process dutyStatusLog.EditRequestedByUser:
                                long? dutyStatusLogEditRequestedByUserId = null;
                                if (dutyStatusLog.EditRequestedByUser != null)
                                {
                                    if (dutyStatusLog.EditRequestedByUser.GetType() == typeof(NoDriver))
                                    {
                                        dutyStatusLogEditRequestedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                    }
                                    else if (dutyStatusLog.EditRequestedByUser.GetType() == typeof(UnknownDriver))
                                    {
                                        dutyStatusLogEditRequestedByUserId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                    }
                                    else if (dutyStatusLog.EditRequestedByUser.GetType() == typeof(NoUser))
                                    {
                                        dutyStatusLogEditRequestedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                    }
                                    else if (dutyStatusLog.EditRequestedByUser.Id != null)
                                    {
                                        dutyStatusLogEditRequestedByUserId = geotabIdConverter.ToLong(dutyStatusLog.EditRequestedByUser.Id);
                                    }
                                }

                                var dbStgDutyStatusLog2 = geotabDutyStatusLogDbStgDutyStatusLog2ObjectMapper.CreateEntity(dutyStatusLog, dutyStatusLogDeviceId, dutyStatusLogDriverId, dutyStatusLogEditRequestedByUserId);
                                dbStgDutyStatusLog2sToPersist.Add(dbStgDutyStatusLog2);
                            }
                        }
						
						stopToken.ThrowIfCancellationRequested();
						
						// Persist changes to database. Step 1: Persist the DbStgDutyStatusLog2 entities.
						if (dbStgDutyStatusLog2sToPersist.Count != 0)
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
                                        await dbStgDutyStatusLog2Repo.ExecuteAsync(sql, null, cancellationTokenSource, true, adapterContext);
										
										// DbStgDutyStatusLog2:
										await dbStgDutyStatusLog2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgDutyStatusLog2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);
										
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
						
						// Persist changes to database. Step 2: Merge the DbStgDutyStatusLo2 entities into the DbDutyStatusLo2 table and update the DbOServiceTracking table.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    if (dbStgDutyStatusLog2sToPersist.Count != 0)
                                    {
                                        // Build the SQL statement to execute the merge procedure.
                                        var sql = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => MergeFunctionSQL_Postgres,
                                            ConnectionInfo.DataAccessProviderType.SQLServer => MergeProcedureSQL_SQLServer,
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };

                                        // Execute the merge procedure.
                                        await dbStgDutyStatusLog2Repo.ExecuteAsync(sql, null, cancellationTokenSource);

                                        // Cloud Analytics Publisher batch manifest: with the switch on, the merge is recorded in this unit of work, on the connection that runs it.
                                        if (adapterConfiguration.EnableBatchManifest == true && GcapTimeRange.Of(dbStgDutyStatusLog2sToPersist, entity => entity.DateTime) is GcapTimeRange manifestKeys)
                                        {
                                            var manifestStream = GcapStreamCatalog.GetByTableName("DutyStatusLogs2");
                                            var manifestStamps = GcapTimeRange.Of(dbStgDutyStatusLog2sToPersist, entity => entity.RecordLastChangedUtc).Value;
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForPartitionedUpsert(manifestStream, dutyStatusLogGeotabObjectFeeder.LastFeedVersion, dbStgDutyStatusLog2sToPersist.Count, manifestStamps.Min, manifestStamps.Max, manifestKeys.Min, manifestKeys.Max));
                                        }
                                    }

									// DbOServiceTracking:
									if (dbStgDutyStatusLog2sToPersist.Count != 0)
									{
										await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DutyStatusLogProcessor2, dutyStatusLogGeotabObjectFeeder.LastFeedRetrievalTimeUtc, dutyStatusLogGeotabObjectFeeder.LastFeedVersion);
									}
									else
									{
										// No DutyStatusLogs were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
										await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DutyStatusLogProcessor2, DateTime.UtcNow, dutyStatusLogGeotabObjectFeeder.LastFeedVersion);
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
                        dutyStatusLogGeotabObjectFeeder.FeedResultData.Clear();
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
                        if (!string.IsNullOrEmpty(violatedConstraint) && dutyStatusLogForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
                        {
                            await awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(prerequisiteService, stopToken);
                            // After waiting, this iteration's attempt is considered "handled" by waiting. The next iteration will be the actual retry of the operation.
                            logger.Warn($"Iteration handling for FK violation on '{violatedConstraint}' complete (waited for {prerequisiteService}). Ready for next iteration.");
                        }
                        else
                        {
                            // FK violation occurred, but constraint name not found OR not included in the dependency map.
                            string reason = string.IsNullOrEmpty(violatedConstraint) ? "constraint name not extractable" : $"constraint '{violatedConstraint}' not included in dutyStatusLogForeignKeyServiceDependencyMap";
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
                if (dutyStatusLogGeotabObjectFeeder.FeedCurrent == true)
                {
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// Starts the current <see cref="DutyStatusLogProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.DutyStatusLogProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.DutyStatusLogProcessor2, adapterConfiguration.EnableDutyStatusLogFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DutyStatusLogProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(DutyStatusLogProcessor2), adapterConfiguration.EnableDutyStatusLogFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableDutyStatusLogFeed == true)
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
        /// Stops the current <see cref="DutyStatusLogProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(DutyStatusLogProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }
    }
}
