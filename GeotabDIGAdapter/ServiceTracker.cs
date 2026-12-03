using Dapper;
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
using System.Data;

namespace GeotabDIGAdapter
{
    /// <summary>
    /// A class that helps manage <typeparamref name="T"/> information for all <see cref="DIGAdapterService"/>s.
    /// </summary>
    public class ServiceTracker<T> : IServiceTracker<T> where T : class, IDbOServiceTracking, new()
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        bool cacheIsStale = false;
        readonly SemaphoreSlim cacheReloadLock = new(1, 1);
        readonly SemaphoreSlim updateLock = new(1, 1);

        readonly IDateTimeHelper dateTimeHelper;
        readonly IExceptionHelper exceptionHelper;
        readonly Func<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, IBaseRepository<T>> dbOServiceTrackingRepositoryFactory;
        readonly IGenericEntityPersister<T> dbOServiceTrackingEntityPersister;
        readonly IGenericGenericDbObjectCache<T, AdapterGenericDbObjectCache<T>> dbOServiceTrackingObjectCache;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;

        /// <inheritdoc/>
        public string Id { get; private set; }

        /// <inheritdoc/>
        public bool IsUpdating { get => updateLock.CurrentCount == 0; }

        /// <summary>
        /// Initializes a new instance of the <see cref="ServiceTracker{T}"/> class.
        /// </summary>
        public ServiceTracker(
            IDateTimeHelper dateTimeHelper,
            IExceptionHelper exceptionHelper,
            IGenericEntityPersister<T> dbOServiceTrackingEntityPersister,
            IGenericGenericDbObjectCache<T, AdapterGenericDbObjectCache<T>> dbOServiceTrackingObjectCache,
            IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
            : this(dateTimeHelper, exceptionHelper, dbOServiceTrackingEntityPersister, dbOServiceTrackingObjectCache, context, uowContext => new BaseRepository<T>(uowContext))
        {
        }

        /// <summary>
        /// *** UNIT TESTING CONSTRUCTOR *** This constructor is designed for unit testing only. It accepts an additional <paramref name="testDbOServiceTrackingRepositoryFactory"/> input, which creates the <see cref="IBaseRepository{T}"/> used to add a batch's metrics to a service tracking record, and which may return a test class. Under normal operation, a <see cref="BaseRepository{T}"/> is created and used within this class when required. Under normal operation, the other constructor should be used in conjunction with Dependency Injection.
        /// </summary>
        public ServiceTracker(
            IDateTimeHelper dateTimeHelper,
            IExceptionHelper exceptionHelper,
            IGenericEntityPersister<T> dbOServiceTrackingEntityPersister,
            IGenericGenericDbObjectCache<T, AdapterGenericDbObjectCache<T>> dbOServiceTrackingObjectCache,
            IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context,
            Func<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>, IBaseRepository<T>> testDbOServiceTrackingRepositoryFactory)
        {
            this.dateTimeHelper = dateTimeHelper;
            this.exceptionHelper = exceptionHelper;
            this.dbOServiceTrackingRepositoryFactory = testDbOServiceTrackingRepositoryFactory;
            this.dbOServiceTrackingEntityPersister = dbOServiceTrackingEntityPersister;
            this.dbOServiceTrackingObjectCache = dbOServiceTrackingObjectCache;
            this.context = context;

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            InitializeDbOServiceTrackingListAsync().Wait();

            Id = Guid.NewGuid().ToString();
            logger.Debug($"{nameof(ServiceTracker<T>)} [Id: {Id}] created.");
        }

        /// <summary>
        /// Builds the SQL statement that adds a batch's metrics to a service's tracking record.
        /// <para>
        /// The batch's counts are added to the totals that the database holds, not to the cached record's, so that the
        /// saved totals don't depend on the cache. The cache is shared by every service, and another service's read can
        /// reload it before this write's transaction commits: on PostgreSQL that read sees the row as it was before the
        /// write, and a total computed from it would lose the batch, or count it again when a failed commit is retried.
        /// For the same reason, no other tracking write saves the metrics (they are marked as not written in
        /// <see cref="DbGdaOServiceTracking"/>): a record written whole would save the cached copy's totals.
        /// </para>
        /// <para>
        /// The statement returns the id of the row it updated, so that a missing row can be told from a write that
        /// succeeded. A repository Execute cannot: it reports success for any statement that did not throw.
        /// </para>
        /// </summary>
        /// <param name="context">The <see cref="AdapterDatabaseUnitOfWorkContext"/> whose database provider the statement is formatted for.</param>
        /// <returns>The SQL statement formatted for the database provider of the <paramref name="context"/>.</returns>
        static string BuildSqlToAddBatchMetrics(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            return context.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.PostgreSQL =>
                    @"UPDATE gda.""OServiceTracking""
                      SET ""EntitiesLastProcessedUtc"" = @EntitiesLastProcessedUtc,
                          ""LastBatchSize"" = @LastBatchSize,
                          ""SuccessCount"" = COALESCE(""SuccessCount"", 0) + @SuccessCount,
                          ""FailureCount"" = COALESCE(""FailureCount"", 0) + @FailureCount,
                          ""RecordLastChangedUtc"" = @RecordLastChangedUtc
                      WHERE ""ServiceId"" = @ServiceId
                      RETURNING ""id"";",
                ConnectionInfo.DataAccessProviderType.SQLServer =>
                    @"UPDATE gda.OServiceTracking
                      SET EntitiesLastProcessedUtc = @EntitiesLastProcessedUtc,
                          LastBatchSize = @LastBatchSize,
                          SuccessCount = COALESCE(SuccessCount, 0) + @SuccessCount,
                          FailureCount = COALESCE(FailureCount, 0) + @FailureCount,
                          RecordLastChangedUtc = @RecordLastChangedUtc
                      OUTPUT inserted.id
                      WHERE ServiceId = @ServiceId;",
                _ => throw new NotSupportedException($"The provider type '{context.ProviderType}' is not supported.")
            };
        }

        /// <inheritdoc/>
        public async Task<PrerequisiteServiceOperationCheckResult> CheckOperationOfPrerequisiteServicesAsync(List<DIGAdapterService> prerequisiteServices, bool includeCheckForWhetherServicesHaveProcessedAnyData = false, CancellationToken cancellationToken = default)
        {
            var allPrerequisiteServicesRunning = true;
            var servicesNeverRun = new List<DIGAdapterService>();
            var servicesNotRunning = new List<DIGAdapterService>();
            var servicesWithNoDataProcessed = new List<DIGAdapterService>();

            foreach (var prerequisiteService in prerequisiteServices)
            {
                var serviceHasBeenRun = await ServiceHasBeenRunAsync(prerequisiteService, cancellationToken);
                if (serviceHasBeenRun == false)
                {
                    allPrerequisiteServicesRunning = false;
                    servicesNeverRun.Add(prerequisiteService);
                }

                var serviceIsRunning = await ServiceIsRunningAsync(prerequisiteService, cancellationToken);
                if (serviceIsRunning == false)
                {
                    allPrerequisiteServicesRunning = false;
                    servicesNotRunning.Add(prerequisiteService);
                }

                if (includeCheckForWhetherServicesHaveProcessedAnyData == true)
                {
                    var serviceHasProcessedData = await ServiceHasProcessedDataAsync(prerequisiteService, cancellationToken);
                    if (serviceHasProcessedData == false)
                    {
                        servicesWithNoDataProcessed.Add(prerequisiteService);
                    }
                }
            }

            var result = new PrerequisiteServiceOperationCheckResult
            {
                AllPrerequisiteServicesRunning = allPrerequisiteServicesRunning,
                ServicesNeverRun = servicesNeverRun,
                ServicesNotRunning = servicesNotRunning,
                ServicesWithNoDataProcessed = servicesWithNoDataProcessed,
                RecommendedDelayBeforeNextCheck = TimeSpan.FromSeconds(10),
                ServicesNeverRunStatement = servicesNeverRun.Count > 0 ? $"Services never run: {string.Join(", ", servicesNeverRun)}" : string.Empty,
                ServicesNotRunningStatement = servicesNotRunning.Count > 0 ? $"Services not running: {string.Join(", ", servicesNotRunning)}" : string.Empty,
                ServicesWithNoDataProcessedStatement = servicesWithNoDataProcessed.Count > 0 ? $"Services with no data processed: {string.Join(", ", servicesWithNoDataProcessed)}" : string.Empty
            };
            return result;
        }

        /// <inheritdoc/>
        public async Task<List<T>> GetDbOServiceTrackingListAsync(CancellationToken cancellationToken = default)
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync(cancellationToken);
            // The cache refreshes itself from the database once its update interval has elapsed, through a retry policy
            // that doesn't take this token but ends when the adapter stops (the cache takes IAdapterStopTokens.Stopping). A
            // cancellation abandons the wait for that refresh; the refresh itself ends at the stop, and until then holds only
            // the cache's own update lock, which no read waits for.
            var result = await dbOServiceTrackingObjectCache.GetObjectsAsync().WaitAsync(cancellationToken);
            return result;
        }

        /// <inheritdoc/>
        public async Task<T> GetDbOServiceTrackingRecordAsync(DIGAdapterService digAdapterService, CancellationToken cancellationToken = default)
        {
            await ReloadDbOServiceTrackingObjectCacheIfStaleAsync(cancellationToken);
            // A cancellation abandons the wait for the cache's own refresh, as in GetDbOServiceTrackingListAsync.
            var dbOServiceTracking = await dbOServiceTrackingObjectCache.GetObjectAsync(digAdapterService.ToString()).WaitAsync(cancellationToken);
            return dbOServiceTracking;
        }

        /// <inheritdoc/>
        public async Task InitializeDbOServiceTrackingListAsync()
        {
            await dbOServiceTrackingObjectCache.InitializeAsync(Databases.AdapterDatabase);

            // Make sure that a OServiceTracking record exists for each of the services. For any that don't have a record (e.g. when the application is run for the first time), create a new record.
            var dbOServiceTrackingsToPersist = new List<T>();
            var services = Enum.GetValues(typeof(DIGAdapterService));
            foreach (var service in services)
            {
                var existingService = await dbOServiceTrackingObjectCache.GetObjectAsync(service.ToString());
                if (existingService == null)
                {
                    T newDbOServiceTracking = new()
                    {
                        DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                        ServiceId = service.ToString()!,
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
                await ReloadDbOServiceTrackingObjectCacheIfStaleAsync(CancellationToken.None);
            }
        }

        /// <summary>
        /// Copies the values that the update methods of this class change in a cached entity from <paramref name="source"/> to <paramref name="target"/>, and the metrics of a <see cref="DbGdaOServiceTracking"/>, which no update method changes in a cached entity.
        /// </summary>
        /// <param name="source">The <typeparamref name="T"/> entity to copy the values from.</param>
        /// <param name="target">The <typeparamref name="T"/> entity to copy the values to.</param>
        static void CopyUpdatableValues(T source, T target)
        {
            target.AdapterVersion = source.AdapterVersion;
            target.AdapterMachineName = source.AdapterMachineName;
            target.EntitiesLastProcessedUtc = source.EntitiesLastProcessedUtc;
            target.LastProcessedFeedVersion = source.LastProcessedFeedVersion;
            target.RecordLastChangedUtc = source.RecordLastChangedUtc;
            target.DatabaseWriteOperationType = source.DatabaseWriteOperationType;

            if (source is DbGdaOServiceTracking sourceGdaTracking && target is DbGdaOServiceTracking targetGdaTracking)
            {
                targetGdaTracking.LastBatchSize = sourceGdaTracking.LastBatchSize;
                targetGdaTracking.SuccessCount = sourceGdaTracking.SuccessCount;
                targetGdaTracking.FailureCount = sourceGdaTracking.FailureCount;
            }
        }

        /// <summary>
        /// Persists the <paramref name="dbOServiceTrackingToUpdate"/>, a cached entity whose values have been changed, to database. If the write fails, the entity gets back the <paramref name="valuesBeforeUpdate"/> before the exception is rethrown, so that the cache doesn't go on reporting values that failed to save.
        /// </summary>
        /// <param name="context">The <see cref="AdapterDatabaseUnitOfWorkContext"/> to use.</param>
        /// <param name="dbOServiceTrackingToUpdate">The cached <typeparamref name="T"/> entity to persist to database.</param>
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
        /// <param name="dbOServiceTrackingsToPersist">The list of <typeparamref name="T"/> entities to persist to database.</param>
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
                        await dbOServiceTrackingEntityPersister.PersistEntitiesToDatabaseAsync(context, dbOServiceTrackingsToPersist, cancellationTokenSource, MyGeotabAPIAdapter.Logging.LogLevel.Debug);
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
        /// <param name="cancellationToken">Ends the wait for the reload lock and for the reload, which reads the database through the cache's retry policy. That policy doesn't take this token: its retries end when the adapter stops, through the shared stop signal that the cache takes (<c>IAdapterStopTokens.Stopping</c>). A reload whose wait is abandoned at the stop therefore ends too; one abandoned by this token alone would go on, or keep retrying, with nobody waiting for it, holding only the cache's own update lock, which no read waits for. The cache stays flagged as stale, but while an abandoned reload still holds that lock, a later reload returns at once without reading the database and the flag is then cleared, so this token must be cancelled only when the adapter stops.</param>
        /// <returns></returns>
        async Task ReloadDbOServiceTrackingObjectCacheIfStaleAsync(CancellationToken cancellationToken)
        {
            // Abort if cache is current.
            if (cacheIsStale == false)
            {
                return;
            }

            await cacheReloadLock.WaitAsync(cancellationToken);
            try
            {
                if (cacheIsStale == true)
                {
                    await dbOServiceTrackingObjectCache.UpdateAsync(true).WaitAsync(cancellationToken);
                    cacheIsStale = false;
                }
            }
            finally
            {
                cacheReloadLock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasBeenRunAsync(DIGAdapterService digAdapterService, CancellationToken cancellationToken = default)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
            return dbOServiceTracking.EntitiesHaveBeenProcessed;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasProcessedDataAsync(DIGAdapterService digAdapterService, CancellationToken cancellationToken = default)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
            if (dbOServiceTracking.LastProcessedFeedVersion != null)
            {
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceHasProcessedDataSinceAsync(DIGAdapterService digAdapterService, DateTime sinceDateTime, CancellationToken cancellationToken = default)
        {
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
            var entitiesLastProcessedUtc = dbOServiceTracking.EntitiesLastProcessedUtc;

            if (entitiesLastProcessedUtc.HasValue && entitiesLastProcessedUtc > sinceDateTime)
            {
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task<bool> ServiceIsRunningAsync(DIGAdapterService digAdapterService, CancellationToken cancellationToken = default)
        {
            const int CutoffDays = 2;
            var dbOServiceTracking = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
            var processorLastProcessedEntitiesUtc = (DateTime)dbOServiceTracking.EntitiesLastProcessedUtc!;
            var processorIsRunning = !dateTimeHelper.TimeIntervalHasElapsed(processorLastProcessedEntitiesUtc, DateTimeIntervalType.Days, CutoffDays);
            return processorIsRunning;
        }

#nullable enable
        /// <inheritdoc/>
        public async Task UpdateDbOServiceTrackingRecordAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, DIGAdapterService digAdapterService, DateTime? entitiesLastProcessedUtc = null, long? lastProcessedFeedVersion = null, CancellationToken cancellationToken = default)
        {
            var dbOServiceTrackingToUpdate = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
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
        public async Task UpdateDbOServiceTrackingRecordAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, DIGAdapterService digAdapterService, string? adapterVersion = null, string? adapterMachineName = null, CancellationToken cancellationToken = default)
        {
            var dbOServiceTrackingToUpdate = await GetDbOServiceTrackingRecordAsync(digAdapterService, cancellationToken);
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
        public async Task UpdateDbOServiceTrackingRecordWithMetricsAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, DIGAdapterService digAdapterService, DateTime entitiesLastProcessedUtc, int lastBatchSize, int successCount, int failureCount)
        {
            // Only the DIG Adapter's tracking record carries the metrics columns.
            if (typeof(T) != typeof(DbGdaOServiceTracking))
            {
                throw new NotSupportedException($"{nameof(UpdateDbOServiceTrackingRecordWithMetricsAsync)} supports only {nameof(DbGdaOServiceTracking)}, not {typeof(T).Name}.");
            }

            // The database adds the batch's counts to its totals, in the caller's transaction (see BuildSqlToAddBatchMetrics). The cached record isn't changed: if the transaction rolls back, neither the database nor the cache holds the batch, and a retry adds it once.
            var sql = BuildSqlToAddBatchMetrics(context);

            // The times are typed explicitly, for both providers. SqlClient would otherwise send a DateTime as datetime, rounded to 1/300 of a second. Npgsql sends a DateTime whose Kind is Utc as timestamptz, which the database converts in the session's time zone before storing it in a timestamp without time zone, so the Kind is cleared.
            var parameters = new DynamicParameters();
            parameters.Add("ServiceId", digAdapterService.ToString());
            parameters.Add("EntitiesLastProcessedUtc", DateTime.SpecifyKind(entitiesLastProcessedUtc, DateTimeKind.Unspecified), DbType.DateTime2);
            parameters.Add("LastBatchSize", lastBatchSize);
            parameters.Add("SuccessCount", successCount);
            parameters.Add("FailureCount", failureCount);
            parameters.Add("RecordLastChangedUtc", DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified), DbType.DateTime2);

            using (var cancellationTokenSource = new CancellationTokenSource())
            {
                // One write at a time, as for the other tracking writes. The lock is released even if the write fails, so that a failure doesn't leave every later write waiting.
                await updateLock.WaitAsync();
                try
                {
                    var dbOServiceTrackingRepo = dbOServiceTrackingRepositoryFactory(context);
                    var updatedRows = await dbOServiceTrackingRepo.QueryAsync(sql, parameters, cancellationTokenSource, false, context);
                    var updatedRowCount = updatedRows.Count();
                    if (updatedRowCount != 1)
                    {
                        throw new Exception($"The batch metrics of the {digAdapterService} were not saved: {updatedRowCount} service tracking records were updated instead of 1. Its service tracking record may be missing.");
                    }
                }
                finally
                {
                    updateLock.Release();
                }
            }

            // The cached record doesn't hold this write, so the next read reloads it from the database. A read before the caller commits can still find the row without the write, and the cache then shows the older values until it is next refreshed (after the next tracking write, or by its own periodic refresh); the saved totals don't depend on them.
            cacheIsStale = true;
        }

        /// <inheritdoc/>
        public async Task WaitIfUpdatingAsync()
        {
            await updateLock.WaitAsync();
            updateLock.Release();
        }
    }
}
