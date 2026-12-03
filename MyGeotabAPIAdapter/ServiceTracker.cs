using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// A class that helps manage <see cref="T"/> information for all <see cref="AdapterService"/>s.
    /// </summary>
    public class ServiceTracker<T> : IServiceTracker<T> where T : class, IDbOServiceTracking, new()
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        bool cacheIsStale = false;
        readonly SemaphoreSlim cacheReloadLock = new(1, 1);
        readonly SemaphoreSlim updateLock = new(1, 1);

        readonly IAdapterStopTokens adapterStopTokens;
        readonly IDateTimeHelper dateTimeHelper;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericEntityPersister<T> dbOServiceTrackingEntityPersister;
        readonly IGenericGenericDbObjectCache<T, AdapterGenericDbObjectCache<T>> dbOServiceTrackingObjectCache;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        // Only the services that track themselves in OServiceTracking2 write the tables that the Cloud Analytics Publisher reads.
        static readonly bool tracksPublishingServices = typeof(T) == typeof(DbOServiceTracking2);

        /// <inheritdoc/>
        public string Id { get; private set; }

        /// <inheritdoc/>
        public bool IsUpdating { get => updateLock.CurrentCount == 0; }

        /// <summary>
        /// Initializes a new instance of the <see cref="ServiceTracker"/> class. The <see cref="IAdapterStopTokens"/> ends a wait for the cache reload lock when the adapter stops; the reload itself ends through the cache, which takes the same stop signal.
        /// </summary>
        public ServiceTracker(IDateTimeHelper dateTimeHelper, IExceptionHelper exceptionHelper, IGenericEntityPersister<T> dbOServiceTrackingEntityPersister, IGenericGenericDbObjectCache<T, AdapterGenericDbObjectCache<T>> dbOServiceTrackingObjectCache, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.dateTimeHelper = dateTimeHelper;
            this.exceptionHelper = exceptionHelper;
            this.dbOServiceTrackingEntityPersister = dbOServiceTrackingEntityPersister;
            this.dbOServiceTrackingObjectCache = dbOServiceTrackingObjectCache;
            this.context = context;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            InitializeDbOServiceTrackingListAsync().Wait();

            Id = Guid.NewGuid().ToString();
            logger.Debug($"{nameof(ServiceTracker<T>)} [Id: {Id}] created.");
        }

        /// <inheritdoc/>
        public async Task<PrerequisiteServiceOperationCheckResult> CheckOperationOfPrerequisiteServicesAsync(List<AdapterService> prerequisiteServices, bool includeCheckForWhetherServicesHaveProcessedAnyData = false)
        {
            var allPrerequisiteServicesRunning = true;
            var servicesNeverRun = new List<AdapterService>();
            var servicesNotRunning = new List<AdapterService>();
            var servicesWithNoDataProcessed = new List<AdapterService>();

            foreach (var prerequisiteService in prerequisiteServices)
            {
                var serviceHasBeenRun = await ServiceHasBeenRunAsync(prerequisiteService);
                if (serviceHasBeenRun == false)
                {
                    allPrerequisiteServicesRunning = false;
                    servicesNeverRun.Add(prerequisiteService);
                }

                var serviceIsRunning = await ServiceIsRunningAsync(prerequisiteService);
                if (serviceIsRunning == false)
                {
                    allPrerequisiteServicesRunning = false;
                    servicesNotRunning.Add(prerequisiteService);
                }

                if (includeCheckForWhetherServicesHaveProcessedAnyData == true)
                {
                    var serviceHasProcessedData = await ServiceHasProcessedDataAsync(prerequisiteService);
                    if (serviceHasProcessedData == false)
                    {
                        servicesWithNoDataProcessed.Add(prerequisiteService);
                    }
                }
            }

            var result = new PrerequisiteServiceOperationCheckResult(allPrerequisiteServicesRunning, servicesNeverRun, servicesNotRunning, servicesWithNoDataProcessed);
            return result;
        }

        /// <inheritdoc/>
        public async Task<T> GetAuditLogService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.AuditLogProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetBinaryDataServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.BinaryDataProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetBinaryDataService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.BinaryDataProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetChargeEventServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ChargeEventProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetChargeEventService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ChargeEventProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDatabaseMaintenanceService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DatabaseMaintenanceService2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<List<T>> GetDbOServiceTrackingListAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var result = await dbOServiceTrackingObjectCache.GetObjectsAsync();
            return result;
        }

        /// <inheritdoc/>
        public async Task<T> GetDbOServiceTrackingRecordAsync(AdapterService adapterService)
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(adapterService.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDebugDataServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DebugDataProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDeviceServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DeviceProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDeviceService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DeviceProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDeviceStatusInfoServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DeviceStatusInfoProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDeviceStatusInfoService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DeviceStatusInfoProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDiagnosticServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DiagnosticProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDiagnosticService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DiagnosticProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDriverChangeServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DriverChangeProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDriverChangeService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DriverChangeProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDutyStatusAvailabilityServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DutyStatusAvailabilityProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDutyStatusAvailabilityService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DutyStatusAvailabilityProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDutyStatusLogServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DutyStatusLogProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDutyStatusLogService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DutyStatusLogProcessor2.ToString());
            return dbOServiceTracking;
        }
        /// <inheritdoc/>
        public async Task<T> GetDVIRLogServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DVIRLogProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetDVIRLogService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.DVIRLogProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetExceptionEventServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ExceptionEventProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetExceptionEventService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ExceptionEventProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetFaultDataLocationService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.FaultDataLocationService2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetFaultDataServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.FaultDataProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetFaultDataService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.FaultDataProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetFuelAndEnergyUsedService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.FuelAndEnergyUsedProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetGroupServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.GroupProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetGroupService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.GroupProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetLogRecordServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.LogRecordProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetLogRecordService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.LogRecordProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetRuleServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.RuleProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetRuleService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.RuleProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetShipmentLogService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ShipmentLogProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetStatusDataLocationService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.StatusDataLocationService2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetStatusDataServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.StatusDataProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetStatusDataService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.StatusDataProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetTripServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.TripProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetTripService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.TripProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetUserServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.UserProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetUserService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.UserProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetZoneServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ZoneProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetZoneService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ZoneProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetZoneTypeServiceInfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ZoneTypeProcessor.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task<T> GetZoneTypeService2InfoAsync()
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(AdapterService.ZoneTypeProcessor2.ToString());
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task InitializeDbOServiceTrackingListAsync()
        {
            await dbOServiceTrackingObjectCache.InitializeAsync(Databases.AdapterDatabase);

            // Make sure that a OServiceTracking record exists for each of the services. For any that don't have a record (e.g. when the application is run for the first time), create a new record.
            var dbOServiceTrackingsToPersist = new List<T>();
            var services = Enum.GetValues(typeof(AdapterService));
            foreach (var service in services)
            {
                var existingService = await dbOServiceTrackingObjectCache.GetObjectAsync(service.ToString());
                if (existingService == null)
                {
                    T newDbOServiceTracking = new()
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        ServiceId = service.ToString(),
                        RecordLastChangedUtc = DateTime.UtcNow
                    };
                    dbOServiceTrackingsToPersist.Add(newDbOServiceTracking);
                }
            }

            if (dbOServiceTrackingsToPersist.Count != 0)
            {
                using (var cancellationTokenSource = new CancellationTokenSource())
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
                    {
                        using (var uow = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                await PersistDbOServiceTrackingRecordsToDatabaseAsync(context, dbOServiceTrackingsToPersist);

                                // Commit transactions:
                                await uow.CommitAsync();
                            }
                            catch (Exception ex)
                            {
                                exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                                await uow.RollBackAsync();
                                throw;
                            }
                        }
                    }, new Context());
                }
                await ReloadDbOServiceTrackingObjectCacheIfStaleAsync();
            }
        }

        /// <summary>
        /// Copies the values that the update methods of this class change from <paramref name="source"/> to <paramref name="target"/>.
        /// </summary>
        /// <param name="source">The <see cref="T"/> entity to copy the values from.</param>
        /// <param name="target">The <see cref="T"/> entity to copy the values to.</param>
        static void CopyUpdatableValues(T source, T target)
        {
            target.AdapterVersion = source.AdapterVersion;
            target.AdapterMachineName = source.AdapterMachineName;
            target.EntitiesLastProcessedUtc = source.EntitiesLastProcessedUtc;
            target.LastProcessedFeedVersion = source.LastProcessedFeedVersion;
            target.RecordLastChangedUtc = source.RecordLastChangedUtc;
            target.DatabaseWriteOperationType = source.DatabaseWriteOperationType;
        }

        /// <summary>
        /// Persists the <paramref name="dbOServiceTrackingToUpdate"/>, a cached entity whose values have been changed, to database. If the write fails, the entity gets back the <paramref name="valuesBeforeUpdate"/> before the exception is rethrown, so that the cache doesn't go on reporting values that failed to save; callers such as a service rolling back its data feed rely on it. With the Cloud Analytics Publisher's batch manifest switched on, the write of a service that has recorded its writer status is announced in the same unit of work.
        /// </summary>
        /// <param name="context">The <see cref="AdapterDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="dbOServiceTrackingToUpdate">The cached <see cref="T"/> entity to persist to database.</param>
        /// <param name="valuesBeforeUpdate">A copy of the values that <paramref name="dbOServiceTrackingToUpdate"/> held before it was changed.</param>
        /// <returns></returns>
        async Task PersistDbOServiceTrackingRecordUpdateAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, T dbOServiceTrackingToUpdate, T valuesBeforeUpdate)
        {
            var dbOServiceTrackingsToUpdate = new List<T>
            {
                dbOServiceTrackingToUpdate
            };
            try
            {
                await PersistDbOServiceTrackingRecordsToDatabaseAsync(context, dbOServiceTrackingsToUpdate);

                // Cloud Analytics Publisher batch manifest: with the switch on, the write is announced in this copy's writer status row, in the same transaction, so that the
                // publisher can tell it from a write by a copy of the adapter that doesn't record its batches.
                if (tracksPublishingServices && gcapWriterStatusReporter.AnnouncesTrackingWritesOf(dbOServiceTrackingToUpdate.ServiceId))
                {
                    await gcapWriterStatusReporter.AnnounceTrackingWriteAsync(context, dbOServiceTrackingToUpdate.ServiceId, dbOServiceTrackingToUpdate.id);
                }
            }
            catch
            {
                CopyUpdatableValues(valuesBeforeUpdate, dbOServiceTrackingToUpdate);
                throw;
            }
        }

        /// <summary>
        /// Persists the <paramref name="dbOServiceTrackingsToPersist"/> to database.
        /// </summary>
        /// <param name="context">The <see cref="AdapterDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="dbOServiceTrackingsToPersist">The list of <see cref="T"/> entities to persist to database.</param>
        /// <returns></returns>
        async Task PersistDbOServiceTrackingRecordsToDatabaseAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, List<T> dbOServiceTrackingsToPersist)
        {
            if (dbOServiceTrackingsToPersist.Count != 0)
            {
                using (var cancellationTokenSource = new CancellationTokenSource())
                {
                    // Persist one batch at a time. The lock is released even if the write fails, so that a failure doesn't leave every later write waiting.
                    await updateLock.WaitAsync();
                    try
                    {
                        await dbOServiceTrackingEntityPersister.PersistEntitiesToDatabaseAsync(context, dbOServiceTrackingsToPersist, cancellationTokenSource, Logging.LogLevel.Debug);
                    }
                    finally
                    {
                        updateLock.Release();
                    }
                }
                cacheIsStale = true;
            }
        }

        /// <summary>
        /// Reloads the <see cref="dbOServiceTrackingObjectCache"/> if it has been flagged as stale.
        /// </summary>
        /// <returns></returns>
        async Task ReloadDbOServiceTrackingObjectCacheIfStaleAsync()
        {
            // Abort if cache is current.
            if (cacheIsStale == false)
            {
                return;
            }

            // The adapter's stop ends this wait, so that a read made while another reload holds the lock, and keeps retrying through a database outage, doesn't hold up the stop. The reload's own retries end through the cache.
            await cacheReloadLock.WaitAsync(adapterStopTokens.Stopping);
            try
            {
                if (cacheIsStale == true)
                {
                    await dbOServiceTrackingObjectCache.UpdateAsync(true);
                    cacheIsStale = false;
                }
            }
            finally
            {
                cacheReloadLock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasBeenRunAsync(AdapterService adapterService)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(adapterService);
            return dbOServiceTracking.EntitiesHaveBeenProcessed;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasProcessedDataAsync(AdapterService adapterService)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(adapterService);
            if (dbOServiceTracking.LastProcessedFeedVersion != null)
            {
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasProcessedDataSinceAsync(AdapterService adapterService, DateTime sinceDateTime)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(adapterService);
            var entitiesLastProcessedUtc = dbOServiceTracking.EntitiesLastProcessedUtc;

            if (entitiesLastProcessedUtc.HasValue && entitiesLastProcessedUtc > sinceDateTime)
            {
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceIsRunningAsync(AdapterService adapterService)
        {
            const int CutoffDays = 2;
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(adapterService);
            var processorLastProcessedEntitiesUtc = (DateTime)dbOServiceTracking.EntitiesLastProcessedUtc;
            var processorIsRunning = !dateTimeHelper.TimeIntervalHasElapsed(processorLastProcessedEntitiesUtc, DateTimeIntervalType.Days, CutoffDays);
            return processorIsRunning;
        }

#nullable enable
        /// <inheritdoc/>
        public async Task UpdateDbOServiceTrackingRecordAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, AdapterService adapterService, DateTime? entitiesLastProcessedUtc = null, long? lastProcessedFeedVersion = null)
        {
            var dbOServiceTrackingToUpdate = await GetDbOServiceTrackingRecordAsync(adapterService);
            var valuesBeforeUpdate = new T();
            CopyUpdatableValues(dbOServiceTrackingToUpdate, valuesBeforeUpdate);

            if (entitiesLastProcessedUtc != null)
            {
                dbOServiceTrackingToUpdate.EntitiesLastProcessedUtc = entitiesLastProcessedUtc;
            }

            if (lastProcessedFeedVersion != null)
            {
                dbOServiceTrackingToUpdate.LastProcessedFeedVersion = lastProcessedFeedVersion;
            }

            dbOServiceTrackingToUpdate.RecordLastChangedUtc = DateTime.UtcNow;
            dbOServiceTrackingToUpdate.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update;

            await PersistDbOServiceTrackingRecordUpdateAsync(context, dbOServiceTrackingToUpdate, valuesBeforeUpdate);
        }
#nullable disable

#nullable enable
        /// <inheritdoc/>
        public async Task UpdateDbOServiceTrackingRecordAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, AdapterService adapterService, string? adapterVersion = null, string? adapterMachineName = null)
        {
            var dbOServiceTrackingToUpdate = await GetDbOServiceTrackingRecordAsync(adapterService);
            var valuesBeforeUpdate = new T();
            CopyUpdatableValues(dbOServiceTrackingToUpdate, valuesBeforeUpdate);

            if (adapterVersion != null)
            {
                dbOServiceTrackingToUpdate.AdapterVersion = adapterVersion;
            }

            if (adapterMachineName != null)
            {
                dbOServiceTrackingToUpdate.AdapterMachineName = adapterMachineName;
            }

            dbOServiceTrackingToUpdate.RecordLastChangedUtc = DateTime.UtcNow;
            dbOServiceTrackingToUpdate.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update;

            await PersistDbOServiceTrackingRecordUpdateAsync(context, dbOServiceTrackingToUpdate, valuesBeforeUpdate);
        }
#nullable disable

        /// <inheritdoc/>
        public async Task WaitIfUpdatingAsync()
        {
            await updateLock.WaitAsync();
            updateLock.Release();
        }
    }
}
