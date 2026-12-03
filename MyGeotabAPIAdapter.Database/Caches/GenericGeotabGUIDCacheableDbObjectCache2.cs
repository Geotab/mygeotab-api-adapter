#nullable enable
using Microsoft.VisualStudio.Threading;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.MyGeotabAPI;
using NLog;
using Polly;
using Polly.Wrap;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Database.Caches
{
    /// <summary>
    /// A generic class that maintains an in-memory cache of <see cref="IGeotabGUIDCacheableDbEntity"/>s.
    /// </summary>
    /// <typeparam name="T1">The type of entity being cached.</typeparam>
    /// <typeparam name="T2">The type of <see cref="IDatabaseUnitOfWorkContext"/> to use.</typeparam>
    public class GenericGeotabGUIDCacheableDbObjectCache2<T1, T2> : IGenericGeotabGUIDCacheableDbObjectCache2<T1, T2> where T1 : class, IGeotabGUIDCacheableDbEntity where T2 : IDatabaseUnitOfWorkContext
    {
        static string CurrentClassName { get => $"{nameof(GenericGeotabGUIDCacheableDbObjectCache2<T1, T2>)}<{typeof(T1).Name}, {typeof(T2).Name}>"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        protected readonly ConcurrentDictionary<long, T1> dbObjectFromDbIdCache = new();
        readonly ConcurrentDictionary<Guid, long> dbIdFromGeotabGuidCache = new();
        readonly ConcurrentDictionary<string, long> dbIdFromGeotabGuidStringCache = new();
        readonly ConcurrentDictionary<string, string> geotabGuidStringFromGeotabIdCache = new();

        int cacheUpdateIntervalMinutes = 5;
        Databases database;
        IBaseRepository<T1> dbEntityRepo;
        readonly DateTime defaultDateTime = DateTime.ParseExact("1912/06/23", "yyyy/MM/dd", CultureInfo.InvariantCulture);
        readonly SemaphoreSlim initializationLock = new(1, 1);
        bool isInitialized;
        DateTime lastUpdated;
        readonly SemaphoreSlim updateLock = new(1, 1);
        readonly AsyncReaderWriterLock asyncReaderWriterLock = new(null);

        readonly IAdapterStopTokens? adapterStopTokens;
        readonly IDateTimeHelper dateTimeHelper;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly T2 context;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <inheritdoc/>
        public int CacheUpdateIntervalMinutes
        {
            get => cacheUpdateIntervalMinutes;
            set => cacheUpdateIntervalMinutes = value;
        }

        /// <inheritdoc/>
        public DateTime DefaultDateTime { get => defaultDateTime; }

        /// <inheritdoc/>
        public bool IsInitialized
        {
            get
            {
                // The dbObjectFromDbIdCache may be empty if the source was not yet populated when the cache was initialized (e.g. based on combinations of appsettings.json values). If this is the case, we want to re-initialize to capture the first batch of data that may have subsequently come-in.
                if (dbObjectFromDbIdCache.IsEmpty && IsUpdating == false)
                {
                    isInitialized = false;
                }
                return isInitialized;
            }
        }

        /// <inheritdoc/>
        public bool IsUpdating { get => updateLock.CurrentCount == 0; }

        /// <inheritdoc/>
        public DateTime LastUpdated { get => lastUpdated; }

        /// <inheritdoc/>
        public bool Any()
        {
            return !dbObjectFromDbIdCache.IsEmpty;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GenericGeotabGUIDCacheableDbObjectCache{T}"/> class. The optional <see cref="IAdapterStopTokens"/>, which dependency injection supplies where the adapter registers one, ends the retries of a cache update when the adapter stops (see <see cref="UpdateAsync(bool)"/>); without it, an update retries until it succeeds, as before.
        /// </summary>
        public GenericGeotabGUIDCacheableDbObjectCache2(IDateTimeHelper dateTimeHelper, IGeotabIdConverter geotabIdConverter, T2 context, IAdapterStopTokens? adapterStopTokens = null)
        {
            lastUpdated = defaultDateTime;
            this.dateTimeHelper = dateTimeHelper;
            this.adapterStopTokens = adapterStopTokens;
            this.geotabIdConverter = geotabIdConverter;

            this.context = context;
            logger.Debug($"{nameof(T2)} [Id: {context.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <summary>
        /// *** UNIT TESTING CONSTRUCTOR *** This constructor is designed for unit testing only. It accepts an additional <see cref="IBaseRepository{T}"/> input, which may be a test class. Under normal operation, a <see cref="BaseRepository{T}"/> is created and used within this class when required. Under normal operation, the other constructor should be used in conjunction with Dependency Injection. The optional <see cref="IAdapterStopTokens"/> is as for the other constructor.
        /// </summary>
        public GenericGeotabGUIDCacheableDbObjectCache2(IDateTimeHelper dateTimeHelper, IGeotabIdConverter geotabIdConverter, T2 context, IBaseRepository<T1> testDbEntityRepo, IAdapterStopTokens? adapterStopTokens = null)
        {
            lastUpdated = defaultDateTime;
            this.dateTimeHelper = dateTimeHelper;
            this.adapterStopTokens = adapterStopTokens;
            this.geotabIdConverter = geotabIdConverter;

            this.context = context;
            logger.Debug($"{nameof(T2)} [Id: {context.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            dbEntityRepo = testDbEntityRepo;
        }

        /// <inheritdoc/>
        public async Task<T1?> GetObjectAsync(long id)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                if (dbObjectFromDbIdCache.TryGetValue(id, out T1 obj))
                {
                    return obj;
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public async Task<T1?> GetObjectByGeotabGUIDAsync(string geotabGUIDString)
        {
            if (string.IsNullOrEmpty(geotabGUIDString))
            { 
                return default;
            }

            var objectId = await GetObjectIdByGeotabGUIDStringAsync(geotabGUIDString);
            if (objectId != null)
            {
                var obj = await GetObjectAsync((long)objectId);
                return obj;
            }
            return default;
        }

        /// <inheritdoc/>
        public async Task<string?> GetObjectGeotabGUIDByGeotabIdAsync(string geotabId)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                if (geotabGuidStringFromGeotabIdCache.TryGetValue(geotabId, out string geotabGUID))
                {
                    return geotabGUID;
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public async Task<long?> GetObjectIdByGeotabGUIDAsync(Guid geotabGUID)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                if (dbIdFromGeotabGuidCache.TryGetValue(geotabGUID, out long id))
                {
                    return id;
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public async Task<long?> GetObjectIdByGeotabGUIDStringAsync(string geotabGUIDString)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                if (dbIdFromGeotabGuidStringCache.TryGetValue(geotabGUIDString, out long id))
                {
                    return id;
                }
            }
            return default;
        }

        /// <inheritdoc/>
        public async Task<List<T1>> GetObjectsAsync()
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                var results = new List<T1>();
                var objectEnumerator = dbObjectFromDbIdCache.GetEnumerator();
                objectEnumerator.Reset();
                while (objectEnumerator.MoveNext())
                {
                    var currentKVP = objectEnumerator.Current;
                    var currentObject = currentKVP.Value;
                    results.Add(currentObject);
                }
                return results;
            }
        }

        /// <inheritdoc/>
        public async Task<List<T1>> GetObjectsAsync(DateTime changedSince)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                var results = new List<T1>();
                var objectEnumerator = dbObjectFromDbIdCache.GetEnumerator();
                objectEnumerator.Reset();
                while (objectEnumerator.MoveNext())
                {
                    var currentKVP = objectEnumerator.Current;
                    var currentObject = currentKVP.Value;
                    if (currentObject.LastUpsertedUtc >= changedSince)
                    {
                        results.Add(currentObject);
                    }
                }
                return results;
            }
        }

        /// <inheritdoc/>
        public async Task<List<T1>> GetObjectsAsync(string geotabGUIDString, string geotabId)
        {
            await UpdateAsync();
            using (await asyncReaderWriterLock.ReadLockAsync())
            {
                var results = new List<T1>();
                var objectEnumerator = dbObjectFromDbIdCache.GetEnumerator();
                objectEnumerator.Reset();
                while (objectEnumerator.MoveNext())
                {
                    var currentKVP = objectEnumerator.Current;
                    var currentObject = currentKVP.Value;
                    if (currentObject.GeotabGUIDString == geotabGUIDString && currentObject.GeotabId == geotabId)
                    {
                        results.Add(currentObject);
                    }
                }
                return results;
            }
        }

        /// <inheritdoc/>
        public async Task InitializeAsync(Databases database)
        {
            await initializationLock.WaitAsync();
            try
            {
                if (isInitialized == false)
                {
                    this.database = database;
                    isInitialized = true;
                    await UpdateAsync(true);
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

        /// <summary>
        /// Determines whether the given string is a proper GUID format.
        /// </summary>
        /// <param name="value">The string to check.</param>
        /// <returns>True if the string is a valid GUID; otherwise, false.</returns>
        static bool IsProperGuid(string value)
        {
            return Guid.TryParse(value, out _);
        }

        /// <inheritdoc/>
        public async Task UpdateAsync(bool ForceUpdate = false)
        {
            // Abort if the configured execution interval has not elapsed since the last time this method was executed AND ForceUpdate is false.
            if (!dateTimeHelper.TimeIntervalHasElapsed(lastUpdated, DateTimeIntervalType.Minutes, cacheUpdateIntervalMinutes) && !ForceUpdate)
            {
                return;
            }

            ValidateInitialized();

            // Abort if this UpdateAsync method is already in the process of being executed (e.g. called via one of the Get methods).
            if (!await updateLock.WaitAsync(0))
            {
                return;
            }

            // The lock is released even if the update fails, so that a failure doesn't stop the cache from being updated again.
            try
            {
                // Perform cache update using database entity repository.
                IEnumerable<T1>? dbEntities = null;

                // First query the database for any updated entities.
                using (var cancellationTokenSource = new CancellationTokenSource())
                {
                    if (dbEntityRepo == null)
                    {
                        dbEntityRepo = new BaseRepository<T1>(context);
                    }

                    // The adapter's stop ends the retries: the policy throws an OperationCanceledException out of its wait between attempts, or before the next attempt, which reaches the read that triggered this update. The query's own command is not cancelled. lastUpdated is not advanced, and updateLock is released below.
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                    {
                        using (var uow = context.CreateUnitOfWork(database))
                        {
                            // Load every dbEntity changed since defaultDateTime on every update, not only those changed since lastUpdated. That leaves out only rows stamped with exactly defaultDateTime, such as any sentinel rows (see AdapterDbSentinelIdsForMYGKnownIds) as the schema scripts add them, until a merge marks them deleted with every other row missing from MyGeotab and re-stamps them. A query for only those changed since lastUpdated could miss rows. lastUpdated is taken from this host's clock after the read, while a row is stamped before its transaction commits, mostly by the adapter as it builds the row and for some writes by the database's clock; a row that commits after an update has read the table, or whose stamp comes from a clock behind this host's, can carry a stamp earlier than lastUpdated. It would also return nothing for an unchanged table, which doesn't advance lastUpdated, so every lookup after the update interval would query the database again.
                            dbEntities = await dbEntityRepo.GetAllAsync(cancellationTokenSource, null, defaultDateTime);
                        }
                    }, new Context(), adapterStopTokens?.Stopping ?? CancellationToken.None);
                }

                // If no entities were found (the table is empty, or holds only rows stamped with exactly defaultDateTime), don't continue. lastUpdated is left as it is, so such a table is queried again on the next lookup.
                if (dbEntities == null || dbEntities.Any() == false)
                {
                    return;
                }

                // Update the caches with the entities found in the database.
                using (await asyncReaderWriterLock.WriteLockAsync())
                {
                    foreach (var dbEntity in dbEntities)
                    {
                        // If the dbEntity is already in the dbObjectFromDbIdCache, remove it so that it can be replaced with the new one.
                        if (dbObjectFromDbIdCache.ContainsKey(dbEntity.id))
                        {
                            if (!dbObjectFromDbIdCache.TryRemove(dbEntity.id, out T1 retrievedValue))
                            {
                                throw new Exception($"Unable to remove {typeof(T1).Name} with id \"{dbEntity.id}\" from dbObjectFromDbIdCache.");
                            }
                        }

                        // Add the dbEntity to the dbObjectFromDbIdCache.
                        if (!dbObjectFromDbIdCache.TryAdd(dbEntity.id, dbEntity))
                        {
                            throw new Exception($"Unable to add {typeof(T1).Name} with id \"{dbEntity.id}\" to dbObjectFromDbIdCache.");
                        }

                        // Add or update the dbIdFromGeotabGuidCache if the entity has an Id that can actually be converted to GUID.
                        dbEntity.GeotabGUID = geotabIdConverter.TryToGuid(dbEntity.GeotabId);
                        if (dbEntity.GeotabGUID != null)
                        {
                            _ = dbIdFromGeotabGuidCache.AddOrUpdate((Guid)dbEntity.GeotabGUID, dbEntity.id,
                                (geotabGUID, existingEntityId) =>
                                {
                                    // If this delegate is invoked, then the key already exists. This would be the case when a new KnownId is assigned to a Diagnostic. If this is the case, use the higher of the two Id values since the new one will have been added to the database table later than the original one and we'd logically want to have any new data (e.g. StatusData or FaultData) tied to the newer KnownId going forward.
                                    if (dbEntity.id != existingEntityId)
                                    {
                                        return dbEntity.id;
                                    }
                                    // Nothing to do here, since the Id is the only updatable property.
                                    return existingEntityId;
                                });
                        }

                        // Add or update the dbIdFromGeotabGuidStringCache.
                        _ = dbIdFromGeotabGuidStringCache.AddOrUpdate(dbEntity.GeotabGUIDString, dbEntity.id,
                            (geotabGUIDString, existingEntityId) =>
                            {
                                // If this delegate is invoked, then the key already exists. This would be the case when a new KnownId is assigned to a Diagnostic. If this is the case, use the higher of the two Id values since the new one will have been added to the database table later than the original one and we'd logically want to have any new data (e.g. StatusData or FaultData) tied to the newer KnownId going forward.
                                if (dbEntity.id != existingEntityId)
                                {
                                    return dbEntity.id;
                                }
                                // Nothing to do here, since the Id is the only updatable property.
                                return existingEntityId;
                            });

                        // Add or update to geotabGuidStringFromGeotabIdCache.
                        // Handle the case where the same GeotabId may have multiple GeotabGUIDString values
                        // (e.g., when a diagnostic transitions between GUID and KnownId representations).
                        _ = geotabGuidStringFromGeotabIdCache.AddOrUpdate(dbEntity.GeotabId, dbEntity.GeotabGUIDString,
                            (geotabID, existingGeotabGUIDString) =>
                            {
                                // If this delegate is invoked, then the key already exists with a (potentially) different value.
                                if (dbEntity.GeotabGUIDString != existingGeotabGUIDString)
                                {
                                    // Prefer a proper GUID over a KnownId string, as a proper GUID is the canonical identifier.
                                    bool existingIsProperGuid = IsProperGuid(existingGeotabGUIDString);
                                    bool newIsProperGuid = IsProperGuid(dbEntity.GeotabGUIDString);

                                    if (newIsProperGuid && !existingIsProperGuid)
                                    {
                                        // New value is a proper GUID, existing is a KnownId string - use the new one.
                                        logger.Debug($"Updating GeotabGUIDString for GeotabId \"{geotabID}\" from \"{existingGeotabGUIDString}\" to \"{dbEntity.GeotabGUIDString}\" (preferring proper GUID).");
                                        return dbEntity.GeotabGUIDString;
                                    }
                                    else if (!newIsProperGuid && existingIsProperGuid)
                                    {
                                        // Existing is a proper GUID, new is a KnownId string - keep existing.
                                        logger.Debug($"Keeping GeotabGUIDString \"{existingGeotabGUIDString}\" for GeotabId \"{geotabID}\" (ignoring KnownId \"{dbEntity.GeotabGUIDString}\").");
                                        return existingGeotabGUIDString;
                                    }
                                    else
                                    {
                                        // Both are the same type - prefer the newer one (higher database id).
                                        logger.Debug($"Multiple GeotabGUIDString values for GeotabId \"{geotabID}\": existing=\"{existingGeotabGUIDString}\", new=\"{dbEntity.GeotabGUIDString}\". Using newer value.");
                                        return dbEntity.GeotabGUIDString;
                                    }
                                }
                                // Same GeotabGUIDString - nothing to update.
                                return existingGeotabGUIDString;
                            });
                    }
                }

                lastUpdated = DateTime.UtcNow;
            }
            finally
            {
                updateLock.Release();
            }
        }

        /// <summary>
        /// Checks whether the <see cref="InitializeAsync(Databases)"/> has been invoked since the current class instance was created and throws an <see cref="InvalidOperationException"/> if initialization has not been performed.
        /// </summary>
        void ValidateInitialized()
        {
            if (isInitialized == false)
            {
                throw new InvalidOperationException($"The current {CurrentClassName} has not been initialized. The {nameof(InitializeAsync)} method must be called before other methods can be invoked.");
            }
        }
    }
}
