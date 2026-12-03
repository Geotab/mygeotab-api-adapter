using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Exceptions;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// A generic class that handles processing of Geotab <see cref="Entity"/>s that can be classified as "reference data" that should be cached locally for optimal efficiency. These object types are typically user-generated in the Geotab system, remain relatively static and can be updated from time to time. As such, it is necessary to periodically update and refresh the local cache to maintain synchronicity. Examples include <see cref="User"/>, <see cref="Device"/> and <see cref="Zone"/>.
    /// </summary>
    /// <typeparam name="T">The type of Geotab <see cref="Entity"/> to be processed by this <see cref="GenericGeotabObjectCacher{T}"/> instance.</typeparam>
    internal class GenericGeotabObjectCacher<T> : IGenericGeotabObjectCacher<T> where T : Entity
    {
        // Obtain the type parameter type (for logging purposes).
        readonly Type typeParameterType = typeof(T);

        static string CurrentClassName { get => $"{nameof(GenericGeotabObjectCacher<T>)}<{typeof(T).Name}>"; }

        // According to <see href="https://geotab.github.io/sdk/software/api/reference/#M:Geotab.Checkmate.Database.DataStore.GetFeed1">GetFeed(...)</see>, 5000 is the lowest feed result limit; thus, it is used here as the default, but should be overridden with the correct limit for the subject entity type.
        const int DefaultFeedResultsLimit = 5000;
        const int MinFeedIntervalMilliseconds = 1010;
        const string DuplicateKeyExceptionMessagePrefix = "An item with the same key has already been added. Key:";

        readonly SemaphoreSlim initializationLock = new(1, 1);
        bool isInitialized;
        bool isInternalUpdate;
        bool isUpdating = false;
        readonly SemaphoreSlim updateLock = new(1, 1);

        int feedResultsLimit = DefaultFeedResultsLimit;
        bool useGetFeed = true;

        // The objects added to or updated in the cache by the last cache update (and, unless that update was a refresh, by any updates before it that failed part-way: see lastUpdateFailed), one entry per Id holding the latest version the update cached (a version left out of the cache, such as a ZoneStop Rule while zone stops are not tracked, does not replace an earlier one). An object saved again between two GetFeed calls of one update comes back in both, and the processors stage this collection: two versions of one record in one staged batch would leave the merge to choose between them by RecordLastChangedUtc, which rows mapped within the same microsecond can share.
        readonly OrderedDictionary<Id, T> geotabObjectsChangedInLastUpdate = new();

        // Whether the last update that called MyGeotab failed part-way. Each GetFeed call moves LastFeedVersion past the objects it returned, so the objects such an update cached are kept for the next update that completes to hand on; otherwise no processor would stage them before the next refresh. While it is set, GeotabObjectsChangedInLastUpdate shows nothing: a call that finds no update due must not hand on part of an update with the LastCacheOperationType of an earlier one.
        bool lastUpdateFailed;

        // The Ids of objects that MyGeotab returned but that were deliberately left out of the cache. Not cleared by a refresh, whose feed re-confirms each Id it returns.
        readonly ConcurrentDictionary<Id, byte> idsExcludedFromCache = new();

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IDateTimeHelper dateTimeHelper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        // The adapter's stop signal, which ends the MyGeotab API helper's retries, and the waits between them, of a call that is under way when the adapter stops.
        readonly IAdapterStopTokens adapterStopTokens;

        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <inheritdoc/>
        public DateTime CacheIntervalDailyReferenceStartTimeUTC { get; set; }

        /// <inheritdoc/>
        public int CacheRefreshIntervalMinutes { get; set; }

        /// <inheritdoc/>
        public int CacheUpdateIntervalMinutes { get; set; }

        /// <inheritdoc/>
        public int FeedResultsLimit
        {
            get => feedResultsLimit;
            set => feedResultsLimit = value;
        }

        /// <inheritdoc/>
        public ConcurrentDictionary<Id, T> GeotabObjectCache { get; private set; }

        /// <inheritdoc/>
        public IEnumerable<T> GeotabObjectsChangedInLastUpdate { get => lastUpdateFailed ? [] : geotabObjectsChangedInLastUpdate.Values; }

        /// <inheritdoc/>
        public string Id { get; private set; }

        /// <inheritdoc/>
        public bool IsInitialized
        {
            get
            {
                if (GeotabObjectCache.IsEmpty)
                {
                    isInitialized = false;
                }
                return isInitialized;
            }
        }

        /// <inheritdoc/>
        public bool IsUpdating { get => isUpdating; }

        /// <inheritdoc/>
        public CacheOperationType LastCacheOperationType { get; set; }

        /// <inheritdoc/>
        public long? LastFeedVersion { get; set; }

        /// <inheritdoc/>
        public DateTime LastPropagatedToDatabaseTimeUtc { get; set; }

        /// <inheritdoc/>
        public DateTime LastRefreshedTimeUTC { get; private set; }

        /// <inheritdoc/>
        public DateTime LastUpdatedTimeUTC { get; private set; }

        /// <inheritdoc/>
        public bool UseGetFeed
        {
            get => useGetFeed;
            set => useGetFeed = value;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GenericGeotabObjectCacher{T}"/> class.
        /// </summary>
        public GenericGeotabObjectCacher(IAdapterConfiguration adapterConfiguration, IDateTimeHelper dateTimeHelper, IMyGeotabAPIHelper myGeotabAPIHelper, IAdapterStopTokens adapterStopTokens)
        {
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.dateTimeHelper = dateTimeHelper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            GeotabObjectCache = new ConcurrentDictionary<Id, T>();
            this.LastCacheOperationType = CacheOperationType.None;

            Id = Guid.NewGuid().ToString();
            logger.Debug($"{nameof(GenericGeotabObjectCacher<T>)}<{typeParameterType}> [Id: {Id}] created.");
        }

        /// <inheritdoc/>
        public bool Any()
        {
            return !GeotabObjectCache.IsEmpty;
        }

        /// <inheritdoc/>
        public CacheOperationType GetRequiredCacheOperationType()
        {
            // By default, no cache operation is required, unless the following logic determines an update or refresh is needed.
            var requiredCacheOperationType = CacheOperationType.None;

            if (isInitialized == false)
            {
                // If the subject cache has not yet been retrieved since application startup, it must be refreshed - regardless of update or refresh interval settings.
                logger.Debug($"Initial '{typeParameterType.Name}' cache retrieval not yet executed - refresh required.");
                requiredCacheOperationType = CacheOperationType.Refresh;
            }
            else
            {
                // Initialize the cache interval reference DateTime by using the current date combined with the TimeOfDay from the "CacheIntervalDailyReferenceStartTimeUTC" configured for the current cache entity type.
                var currentDateTimeUTC = DateTime.UtcNow;
                var cacheIntervalReferenceDateTimeUTC = currentDateTimeUTC.Date + CacheIntervalDailyReferenceStartTimeUTC.TimeOfDay;

                // If the calculated cache interval reference time has not yet been reached in the current day, set the cache interval reference DateTime to the same time on the previous day.
                if (currentDateTimeUTC <= cacheIntervalReferenceDateTimeUTC)
                {
                    cacheIntervalReferenceDateTimeUTC = cacheIntervalReferenceDateTimeUTC.AddDays(-1);
                }

                // Calculate the next DateTime that the subject cache should be REFRESHED. Do so by starting with the cache interval reference DateTime and adding the configured refresh interval repeatedly until the calculated DateTime exceeds the DateTime at which the cache was last refreshed.
                var nextRequiredCacheRefreshDateTimeUTC = cacheIntervalReferenceDateTimeUTC;
                while (nextRequiredCacheRefreshDateTimeUTC < LastRefreshedTimeUTC)
                {
                    nextRequiredCacheRefreshDateTimeUTC = nextRequiredCacheRefreshDateTimeUTC.AddMinutes((double)CacheRefreshIntervalMinutes);
                }

                if (currentDateTimeUTC > nextRequiredCacheRefreshDateTimeUTC)
                {
                    // If the current DateTime is greater than the calculated next DateTime that the subject cache should be refreshed, then a cache REFRESH is required.
                    logger.Debug($"Required refresh time of '{nextRequiredCacheRefreshDateTimeUTC:yyyy-MM-dd HH:mm:ss 'GMT'}' has passed for '{typeParameterType.Name}' cache - refresh required.");
                    requiredCacheOperationType = CacheOperationType.Refresh;
                }
                else
                {
                    logger.Debug($"Required refresh time of '{nextRequiredCacheRefreshDateTimeUTC:yyyy-MM-dd HH:mm:ss 'GMT'}' has not yet passed for '{typeParameterType.Name}' cache - refresh not required.");
                    // Given that a cache refresh is not required, determine whether the cache needs to be UPDATED. Calculate the next DateTime that the subject cache should be UPDATED. Do so by starting with the cache interval reference DateTime and adding the configured update interval repeatedly until the calculated DateTime exceeds the DateTime at which the cache was last updated.
                    var nextRequiredCacheUpdateDateTimeUTC = cacheIntervalReferenceDateTimeUTC;
                    while (nextRequiredCacheUpdateDateTimeUTC < LastUpdatedTimeUTC)
                    {
                        nextRequiredCacheUpdateDateTimeUTC = nextRequiredCacheUpdateDateTimeUTC.AddMinutes((double)CacheUpdateIntervalMinutes);
                    }

                    // If the current DateTime is greater than the calculated next DateTime that the subject cache should be updated, then a cache UPDATE is required.
                    if (currentDateTimeUTC > nextRequiredCacheUpdateDateTimeUTC)
                    {
                        logger.Debug($"Required update time of '{nextRequiredCacheUpdateDateTimeUTC:yyyy-MM-dd HH:mm:ss 'GMT'}' has passed for '{typeParameterType.Name}' cache - update required.");
                        requiredCacheOperationType = CacheOperationType.Update;
                    }
                    else
                    {
                        logger.Debug($"Required update time of '{nextRequiredCacheUpdateDateTimeUTC:yyyy-MM-dd HH:mm:ss 'GMT'}' has not yet passed for '{typeParameterType.Name}' cache - update not required.");
                    }
                }
            }
            return requiredCacheOperationType;
        }

        /// <inheritdoc/>
        public async Task InitializeAsync(CancellationTokenSource cancellationTokenSource, DateTime cacheIntervalDailyReferenceStartTimeUTC, int cacheUpdateIntervalMinutes, int cacheRefreshIntervalMinutes, int feedResultsLimit = DefaultFeedResultsLimit, bool useGetFeed = true)
        {
            await initializationLock.WaitAsync();
            try
            {
                if (isInitialized == false)
                {
                    CacheIntervalDailyReferenceStartTimeUTC = cacheIntervalDailyReferenceStartTimeUTC;
                    CacheUpdateIntervalMinutes = cacheUpdateIntervalMinutes;
                    CacheRefreshIntervalMinutes = cacheRefreshIntervalMinutes;
                    FeedResultsLimit = feedResultsLimit;
                    UseGetFeed = useGetFeed;
                    isInternalUpdate = true;
                    await UpdateGeotabObjectCacheAsync(cancellationTokenSource);
                    isInternalUpdate = false;
                    isInitialized = true;
                }
                else
                {
                    logger.Debug($"The current {CurrentClassName} has already been initialized.");
                }
            }
            finally
            {
                initializationLock.Release();
            }
        }

        /// <inheritdoc/>
        public bool IsExcludedFromCache(Id id)
        {
            return id != null && idsExcludedFromCache.ContainsKey(id);
        }

        /// <inheritdoc/>
        public async Task UpdateGeotabObjectCacheAsync(CancellationTokenSource cancellationTokenSource, bool forceUpdate = false)
        {
            MethodBase methodBase = MethodBase.GetCurrentMethod();
            await updateLock.WaitAsync();
            try
            {
                CancellationToken cancellationToken = cancellationTokenSource.Token;

                ValidateInitialized();
                isUpdating = true;

                // Clear the list of Geotab objects that have changed in the last update, unless that update failed part-way: its objects are carried into this one.
                if (lastUpdateFailed == false)
                {
                    geotabObjectsChangedInLastUpdate.Clear();
                }

                // Process cache based on required cache operation type:
                CacheOperationType requiredCacheOperationType = GetRequiredCacheOperationType();
                if (requiredCacheOperationType == CacheOperationType.None && forceUpdate)
                {
                    logger.Debug($"{typeParameterType.Name} cache force-update requested. Overriding interval gate.");
                    requiredCacheOperationType = CacheOperationType.Update;
                }

                if (requiredCacheOperationType == CacheOperationType.None)
                {
                    logger.Debug($"{typeParameterType.Name} cache not updated; {CacheUpdateIntervalMinutes} minutes have not passed since last update.");
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // If a cache refresh is required, clear the existing cache so that an entirely new set of records can be captured.
                    if (requiredCacheOperationType == CacheOperationType.Refresh)
                    {
                        logger.Debug($"{typeParameterType.Name} cache refresh required.");
                        GeotabObjectCache.Clear();
                        LastFeedVersion = 0;
                        logger.Info($"{typeParameterType.Name} cache cleared.");

                        // A refresh reads every object again, and the processors mark the rows missing from its changed objects deleted, so it carries nothing over from a failed update.
                        geotabObjectsChangedInLastUpdate.Clear();
                    }

                    // Set until this update completes.
                    lastUpdateFailed = true;

                    // Populate the cache, adding new items and updating existing items with their changed counterparts from the database.  Repeat execution of the GetFeedAsync method until no more results are returned to ensure that the cache is complete and up-to-date.
                    FeedResult<T> feedResult = null;
                    bool keepGoing = true;
                    int cacheRecordsAdded = 0;
                    long? previousFeedVersion = LastFeedVersion;

                    DateTime lastApiCallTimeUtc = DateTime.MinValue;
                    while (keepGoing == true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (dateTimeHelper.TimeIntervalHasElapsed(lastApiCallTimeUtc, DateTimeIntervalType.Milliseconds, MinFeedIntervalMilliseconds))
                        {
                            if (UseGetFeed == true)
                            {
                                // Use the GetFeed method for data retrieval.
                                logger.Debug($"Calling GetFeedAsync<{typeParameterType.Name}>.");
                                previousFeedVersion = LastFeedVersion;
                                feedResult = await myGeotabAPIHelper.GetFeedAsync<T>(LastFeedVersion, FeedResultsLimit, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, adapterStopTokens.Stopping);
                                LastFeedVersion = feedResult.ToVersion;
                                logger.Debug($"GetFeedAsync<{typeParameterType.Name}> returned with {feedResult.Data.Count} records.");
                            }
                            else
                            {
                                // Use the Get method for data retrieval.
                                logger.Debug($"Calling GetAsync<{typeParameterType.Name}>.");
                                feedResult = new FeedResult<T>
                                {
                                    Data = await myGeotabAPIHelper.GetAsync<T>(null, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, adapterStopTokens.Stopping)
                                };
                                logger.Debug($"GetAsync<{typeParameterType.Name}> returned with {feedResult.Data.Count} records.");
                            }
                            lastApiCallTimeUtc = DateTime.UtcNow;
                            if (feedResult == null)
                            {
                                logger.Warn($"{methodBase.ReflectedType.Name}.{methodBase.Name} of type '{ typeParameterType.Name}' produced zero results indicating a serious problem with the subject type. Investigation required.");
                                break;
                            }

                            // Process the retrieved Geotab objects.
                            foreach (T feedResultItem in feedResult.Data)
                            {
                                // If the cache is being updated and it already contains the current object, remove the object from the cache; it will be replaced with the new version later.
                                if (requiredCacheOperationType == CacheOperationType.Update && GeotabObjectCache.ContainsKey(feedResultItem.Id))
                                {
                                    if (!GeotabObjectCache.TryRemove(feedResultItem.Id, out T retrievedValue))
                                    {
                                        throw new Exception($"Unable to remove {typeParameterType.Name} with id \"{feedResultItem.Id}\" from GeotabObjectCache.");
                                    }
                                }

                                // ZoneStop Rules should not be added to the cache if ZoneStops are not being tracked. Their Ids are recorded, so that their ExceptionEvents can be recognized.
                                bool excludeItemFromCache = false;
                                if (typeParameterType == typeof(Rule) && adapterConfiguration.TrackZoneStops == false)
                                {
                                    var rule = feedResultItem as Rule;
                                    if (rule.BaseType == ExceptionRuleBaseType.ZoneStop)
                                    {
                                        excludeItemFromCache = true;
                                        idsExcludedFromCache.TryAdd(rule.Id, 0);
                                    }
                                    else
                                    {
                                        // The Rule may have been a ZoneStop Rule when it was last returned.
                                        idsExcludedFromCache.TryRemove(rule.Id, out _);
                                    }
                                }

                                // Add or update the object in the GeotabObjectCache.
                                if (excludeItemFromCache == false)
                                {
                                    bool isNewEntry = !GeotabObjectCache.ContainsKey(feedResultItem.Id);

                                    GeotabObjectCache.AddOrUpdate(
                                        feedResultItem.Id,
                                        feedResultItem,
                                        (key, existingValue) => feedResultItem
                                    );

                                    if (isNewEntry == false)
                                    {
                                        logger.Warn($"{typeParameterType.Name} with id \"{feedResultItem.Id}\" was already in the GeotabObjectCache and was updated.");
                                    }
                                    else
                                    {
                                        cacheRecordsAdded += 1;
                                    }

                                    // Add the object to the Geotab objects that have changed in the last update, replacing any earlier version of it that this update cached.
                                    geotabObjectsChangedInLastUpdate[feedResultItem.Id] = feedResultItem;
                                }
                            }
                            if (UseGetFeed == false)
                            {
                                // GetAsync returns the entire set of objects in a single call and has no version cursor to
                                // advance, so a second call would only repeat the same request.
                                keepGoing = false;
                            }
                            else if (feedResult.Data.Count == 0)
                            {
                                // The feed has been fully consumed. Note that a batch containing fewer records than
                                // FeedResultsLimit does NOT mean the feed is exhausted: MyGeotab may apply the results limit
                                // before filtering the records it returns, producing a short batch while further records
                                // remain available. Only an empty batch reliably marks the end of the feed.
                                keepGoing = false;
                            }
                            else if (LastFeedVersion == previousFeedVersion)
                            {
                                // Records were returned, but the feed version did not advance. Continuing would request the
                                // same batch indefinitely, so stop and surface the condition for investigation.
                                logger.Warn($"{CurrentClassName}> the {typeParameterType.Name} feed returned {feedResult.Data.Count} record(s) without advancing its version ('{LastFeedVersion}'). Ending cache population to avoid repeating the same request indefinitely.");
                                keepGoing = false;
                            }
                            else if (cacheRecordsAdded % 10000 == 0)
                            {
                                // Provide a status update. For large caches to provide some indication that the application is still running.
                                logger.Info($"{CurrentClassName}> processing with {cacheRecordsAdded} records added to the {typeParameterType.Name} cache so far...");
                            }
                        }
                    }
                    DateTime currentDateTime = DateTime.UtcNow;
                    
                    // The LastUpdatedTimeUtc is always updated because a refresh encompasses everyting that is done during an update.
                    LastUpdatedTimeUTC = currentDateTime;
                    logger.Info($"{typeParameterType.Name} cache updated with {cacheRecordsAdded} records added.");
                    if (requiredCacheOperationType == CacheOperationType.Refresh)
                    {
                        LastRefreshedTimeUTC = currentDateTime;
                        logger.Info($"{typeParameterType.Name} cache refresh completed.");
                    }

                    // Set LastCacheOperationType so that consumers can know what operation was last performed on the cache.
                    LastCacheOperationType = requiredCacheOperationType;
                    lastUpdateFailed = false;
                }
            }
            finally
            {
                // Cleared even if the update fails, so that the cache doesn't go on reporting an update in progress.
                isUpdating = false;
                updateLock.Release();
            }
        }

        /// <summary>
        /// Checks whether the <see cref="InitializeAsync(CancellationTokenSource, DateTime, int, int, int, bool)"/> method has been invoked since the current class instance was created and throws an <see cref="InvalidOperationException"/> if initialization has not been performed.
        /// </summary>
        void ValidateInitialized()
        {
            if (isInitialized == false && isInternalUpdate == false)
            {
                throw new InvalidOperationException($"The current {CurrentClassName} has not been initialized. The {nameof(InitializeAsync)} method must be called before other methods can be invoked.");
            }
        }

        /// <inheritdoc/>
        public async Task WaitIfUpdatingAsync()
        {
            while (isUpdating)
            {
                await Task.Delay(25);
            }
        }
    }
}
