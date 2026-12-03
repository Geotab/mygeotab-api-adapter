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
    /// A <see cref="BackgroundService"/> that extracts <see cref="DVIRLog"/> objects from a MyGeotab database and inserts/updates corresponding records in the Adapter database. 
    /// </summary>
    class DVIRLogProcessor2 : BackgroundService
    {
        bool feedVersionRollbackRequired = false;

        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        /// <summary>
        /// The least time, on the real clock, between two refreshes of the defect lists that a DVIR defect whose defect isn't in them forces (<see cref="ResolveDefectsMissingFromDefectListsAsync"/>). Each reads every defect list from MyGeotab. A batch that needs one sooner waits for the rest of the interval.
        /// </summary>
        internal static readonly TimeSpan MinimumIntervalBetweenForcedDefectListRefreshes = TimeSpan.FromMinutes(1);

        DateTime defectListPartDefect2CacheExpiryTime = DateTime.MinValue;
        // The defects that a refresh of the defect lists, started after the batch that named them was fetched, didn't find: they are in no defect list that MyGeotab returns (a defect deleted or removed from its list, say), so another refresh wouldn't find them either and none is forced for them. Cleared at each scheduled refresh.
        readonly HashSet<Id> defectIdsNotInDefectLists = [];
        long? lastForcedDefectListRefreshTimestamp;
        readonly TimeProvider timeProvider;
        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<DVIRLogProcessor2> awaiter;
        readonly IBaseRepository<DbDevice2> dbDevice2Repo;
        readonly IBaseRepository<DbDVIRDefect2> dbDVIRDefect2Repo;
        readonly IBaseRepository<DbStgDVIRDefect2> dbStgDVIRDefect2Repo;
        readonly IBaseRepository<DbStgDVIRDefectRemark2> dbStgDVIRDefectRemark2Repo;
        readonly IBaseRepository<DbStgDVIRLog2> dbStgDVIRLog2Repo;
        // Replaced whole by each successful refresh, never changed in place: see RefreshDefectListPartDefect2sDictionaryAsync.
        IDictionary<Id, DefectListPartDefect2> defectListPartDefect2sDictionary;
        readonly IExceptionHelper exceptionHelper;
        readonly IForeignKeyServiceDependencyMap dvirLogForeignKeyServiceDependencyMap;
        readonly IGenericEntityPersister<DbStgDVIRLog2> dbStgDVIRLog2EntityPersister;
        readonly IGenericEntityPersister<DbStgDVIRDefect2> dbStgDVIRDefect2EntityPersister;
        readonly IGenericEntityPersister<DbStgDVIRDefectRemark2> dbStgDVIRDefectRemark2EntityPersister;
        readonly IGenericGeotabObjectFeeder<DVIRLog> dvirLogGeotabObjectFeeder;
        readonly IGeotabDeviceFilterer geotabDeviceFilterer;
        readonly IGeotabIdConverter geotabIdConverter;
        readonly IGeotabDVIRLogDbStgDVIRLog2ObjectMapper geotabDVIRLogDbStgDVIRLog2ObjectMapper;
        readonly IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper geotabDVIRDefectDbStgDVIRDefect2ObjectMapper;
        readonly IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;
        readonly IGcapBatchManifestRecorder gcapBatchManifestRecorder;
        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;

        /// <summary>
        /// Initializes a new instance of the <see cref="DVIRLogProcessor2"/> class.
        /// </summary>
        public DVIRLogProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<DVIRLogProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbStgDVIRLog2> dbStgDVIRLog2EntityPersister, IGenericEntityPersister<DbStgDVIRDefect2> dbStgDVIRDefect2EntityPersister, IGenericEntityPersister<DbStgDVIRDefectRemark2> dbStgDVIRDefectRemark2EntityPersister, IGenericGeotabObjectFeeder<DVIRLog> dvirLogGeotabObjectFeeder, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabIdConverter geotabIdConverter, IGeotabDVIRLogDbStgDVIRLog2ObjectMapper geotabDVIRLogDbStgDVIRLog2ObjectMapper, IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper geotabDVIRDefectDbStgDVIRDefect2ObjectMapper, IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens)
            : this(adapterConfiguration, adapterEnvironment, awaiter, exceptionHelper, dbStgDVIRLog2EntityPersister, dbStgDVIRDefect2EntityPersister, dbStgDVIRDefectRemark2EntityPersister, dvirLogGeotabObjectFeeder, geotabDeviceFilterer, geotabIdConverter, geotabDVIRLogDbStgDVIRLog2ObjectMapper, geotabDVIRDefectDbStgDVIRDefect2ObjectMapper, geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper, myGeotabAPIHelper, serviceTracker, stateMachine, adapterContext, gcapBatchManifestRecorder, gcapWriterStatusReporter, adapterStopTokens, TimeProvider.System)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DVIRLogProcessor2"/> class, with the clock that throttles its forced refreshes of the defect lists. Internal, so that dependency injection, which uses public constructors only, keeps using the one above; tests pass a fake clock here.
        /// </summary>
        internal DVIRLogProcessor2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<DVIRLogProcessor2> awaiter, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbStgDVIRLog2> dbStgDVIRLog2EntityPersister, IGenericEntityPersister<DbStgDVIRDefect2> dbStgDVIRDefect2EntityPersister, IGenericEntityPersister<DbStgDVIRDefectRemark2> dbStgDVIRDefectRemark2EntityPersister, IGenericGeotabObjectFeeder<DVIRLog> dvirLogGeotabObjectFeeder, IGeotabDeviceFilterer geotabDeviceFilterer, IGeotabIdConverter geotabIdConverter, IGeotabDVIRLogDbStgDVIRLog2ObjectMapper geotabDVIRLogDbStgDVIRLog2ObjectMapper, IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper geotabDVIRDefectDbStgDVIRDefect2ObjectMapper, IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IGcapBatchManifestRecorder gcapBatchManifestRecorder, IGcapWriterStatusReporter gcapWriterStatusReporter, IAdapterStopTokens adapterStopTokens, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            ArgumentNullException.ThrowIfNull(timeProvider);
            this.adapterStopTokens = adapterStopTokens;
            this.timeProvider = timeProvider;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.dbStgDVIRLog2EntityPersister = dbStgDVIRLog2EntityPersister;
            this.dbStgDVIRDefect2EntityPersister = dbStgDVIRDefect2EntityPersister;
            this.dbStgDVIRDefectRemark2EntityPersister = dbStgDVIRDefectRemark2EntityPersister;
            this.dvirLogGeotabObjectFeeder = dvirLogGeotabObjectFeeder;
            this.geotabDeviceFilterer = geotabDeviceFilterer;
            this.geotabIdConverter = geotabIdConverter;
            this.geotabDVIRLogDbStgDVIRLog2ObjectMapper = geotabDVIRLogDbStgDVIRLog2ObjectMapper;
            this.geotabDVIRDefectDbStgDVIRDefect2ObjectMapper = geotabDVIRDefectDbStgDVIRDefect2ObjectMapper;
            this.geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper = geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;

            dbDevice2Repo = new BaseRepository<DbDevice2>(adapterContext);
            dbDVIRDefect2Repo = new BaseRepository<DbDVIRDefect2>(adapterContext);
            dbStgDVIRLog2Repo = new BaseRepository<DbStgDVIRLog2>(adapterContext);
            dbStgDVIRDefect2Repo = new BaseRepository<DbStgDVIRDefect2>(adapterContext);
            dbStgDVIRDefectRemark2Repo = new BaseRepository<DbStgDVIRDefectRemark2>(adapterContext);
            defectListPartDefect2sDictionary = new Dictionary<Id, DefectListPartDefect2>();

            this.adapterContext = adapterContext;
            this.gcapBatchManifestRecorder = gcapBatchManifestRecorder;
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);

            // Setup the foreign key service dependency map.
            dvirLogForeignKeyServiceDependencyMap = new ForeignKeyServiceDependencyMap(
                [
                    new ForeignKeyServiceDependency("FK_DVIRLogs2_Devices2", AdapterService.DeviceProcessor2)
                ]
            );
        }

        /// <summary>
        /// Creates a <see cref="DefectListPartDefect"/> using the input parameter values and adds it to the <paramref name="defectListPartDefect2sDictionary"/>.
        /// </summary>
        /// <param name="defectListAssetType">The value for <see cref="DefectListPartDefect.DefectListAssetType"/>.</param>
        /// <param name="defectListID">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="defectListName">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="partID">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="partName">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="defectID">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="defectName">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="defectSeverity">The value for <see cref="DefectListPartDefect"/>.</param>
        /// <param name="defectListPartDefect2sDictionary">The <see cref="IDictionary{TKey, TValue}"/> to which the new <see cref="DefectListPartDefect2"/> is to be added.</param>
        /// <returns></returns>
        void AddDefectListPartDefect2ToList(string defectListAssetType, string defectListID, string defectListName, string partID, string partName, string defectID, string defectName, short? defectSeverity, IDictionary<Id, DefectListPartDefect2> defectListPartDefect2sDictionary)
        {
            var defectListPartDefect2 = new DefectListPartDefect2
            {
                DefectListAssetType = defectListAssetType,
                DefectListID = defectListID,
                DefectListName = defectListName,
                PartID = partID,
                PartName = partName,
                DefectID = defectID,
                DefectName = defectName,
                DefectSeverity = defectSeverity
            };

            // Note: Use the defectListPartDefect2.DefectID as the Id for this dictionary since it is the DefectId that is used for searching for DefectListPartDefect2s from this dictionary.
            defectListPartDefect2sDictionary.Add(Id.Create(defectListPartDefect2.DefectID), defectListPartDefect2);

            logger.Debug($"DefectListId {defectListPartDefect2.DefectListID}|DefectListName {defectListPartDefect2.DefectListName}|DefectListAssetType {defectListPartDefect2.DefectListAssetType}|PartId {defectListPartDefect2.PartID}|PartName {defectListPartDefect2.PartName}|DefectId {defectListPartDefect2.DefectID}|DefectName {defectListPartDefect2.DefectName}|DefectSeverity {defectListPartDefect2.DefectSeverity}");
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

            // DVIRLogs2:
            const string MergeFunctionSQL_Postgres_DVIRLogs2 = @"SELECT public.""spMerge_stg_DVIRLogs2""();";
            const string MergeProcedureSQL_SQLServer_DVIRLogs2 = @"EXEC [dbo].[spMerge_stg_DVIRLogs2];";
            const string TruncateStagingTableSQL_Postgres_DVIRLogs2 = @"TRUNCATE TABLE public.""stg_DVIRLogs2"";";
            const string TruncateStagingTableSQL_SQLServer_DVIRLogs2 = @"TRUNCATE TABLE [dbo].[stg_DVIRLogs2];";
            // DVIRDefects2:
            const string MergeFunctionSQL_Postgres_DVIRDefects2 = @"SELECT public.""spMerge_stg_DVIRDefects2""();";
            const string MergeProcedureSQL_SQLServer_DVIRDefects2 = @"EXEC [dbo].[spMerge_stg_DVIRDefects2];";
            const string TruncateStagingTableSQL_Postgres_DVIRDefects2 = @"TRUNCATE TABLE public.""stg_DVIRDefects2"";";
            const string TruncateStagingTableSQL_SQLServer_DVIRDefects2 = @"TRUNCATE TABLE [dbo].[stg_DVIRDefects2];";
            //DVIRDefectRemarks2:
            const string MergeFunctionSQL_Postgres_DVIRDefectRemarks2 = @"SELECT public.""spMerge_stg_DVIRDefectRemarks2""();";
            const string MergeProcedureSQL_SQLServer_DVIRDefectRemarks2 = @"EXEC [dbo].[spMerge_stg_DVIRDefectRemarks2];";
            const string TruncateStagingTableSQL_Postgres_DVIRDefectRemarks2 = @"TRUNCATE TABLE public.""stg_DVIRDefectRemarks2"";";
            const string TruncateStagingTableSQL_SQLServer_DVIRDefectRemarks2 = @"TRUNCATE TABLE [dbo].[stg_DVIRDefectRemarks2];";

            MethodBase methodBase = MethodBase.GetCurrentMethod();
            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.DVIRLogFeedIntervalSeconds);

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
                        var dbOServiceTracking = await serviceTracker.GetDVIRLogService2InfoAsync();

                        // Initialize the Geotab object feeder.
                        if (dvirLogGeotabObjectFeeder.IsInitialized == false)
                        {
                            await dvirLogGeotabObjectFeeder.InitializeAsync(cancellationTokenSource, adapterConfiguration.DVIRLogFeedIntervalSeconds, myGeotabAPIHelper.GetFeedResultLimitDefault, (long?)dbOServiceTracking.LastProcessedFeedVersion);
                        }

                        // If the previous iteration's batch was not committed (or connectivity was lost), roll-back the LastFeedVersion of the GeotabObjectFeeder to the last processed feed version that was committed to the database and set the LastFeedRetrievalTimeUtc to DateTime.MinValue to start processing without further delay.
                        if (feedVersionRollbackRequired == true)
                        {
                            dvirLogGeotabObjectFeeder.Rollback(dbOServiceTracking.LastProcessedFeedVersion);
                            feedVersionRollbackRequired = false;
                        }

                        // Update the DefectListPartDefect cache.
                        await UpdateDefectListPartDefect2sDictionaryAsync(cancellationTokenSource, stopToken);

                        // Until the write of the batch fetched below returns, the batch is not committed: if anything ends this iteration first, the next one rolls back and fetches it again.
                        feedVersionRollbackRequired = true;

                        // Get a batch of DVIRLog objects from Geotab.
                        // Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends.
                        await awaiter.WaitForMyGeotabCallAsync(() => dvirLogGeotabObjectFeeder.GetFeedDataBatchAsync(cancellationTokenSource), stopToken);
                        stopToken.ThrowIfCancellationRequested();

                        // Process any returned DVIRLogs.
                        var dvirLogs = dvirLogGeotabObjectFeeder.GetFeedResultDataValuesList();
                        var dbStgDVIRLog2sToPersist = new List<DbStgDVIRLog2>();
                        var dbStgDVIRDefect2sToPersist = new List<DbStgDVIRDefect2>();
                        var dbStgDVIRDefectRemark2sToPersist = new List<DbStgDVIRDefectRemark2>();
                        var mappedDVIRLogs = new List<(DVIRLog DVIRLog, DbStgDVIRLog2 DbStgDVIRLog2)>();
                        if (dvirLogs.Count != 0)
                        {
                            // Apply tracked device filter and/or tracked diagnostic filter (if configured in appsettings.json).
                            // Through the awaiter too: the filter can wait on the shared device cache's call to MyGeotab.
                            var filteredDVIRLogs = await awaiter.WaitForMyGeotabCallAsync(() => geotabDeviceFilterer.ApplyDeviceFilterAsync(cancellationTokenSource, dvirLogs), stopToken);

                            // Map the DVIRLog entities to DbStgDVIRLog2 entities. Also, process any associated DVIRDefect and DVIRDefectRemark entities.
                            foreach (var filteredDVIRLog in filteredDVIRLogs)
                            {
                                // Create a DbStgDVIRLog2 entity from the DVIRLog entity. First, convert the string GeotabId values to long values, where applicable, and then map the properties.
                                long? dvirLogCertifiedByUserId = null;
                                if (filteredDVIRLog.CertifiedBy != null)
                                {
                                    if (filteredDVIRLog.CertifiedBy.GetType() == typeof(NoDriver))
                                    {
                                        dvirLogCertifiedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                    }
                                    else if (filteredDVIRLog.CertifiedBy.GetType() == typeof(UnknownDriver))
                                    {
                                        dvirLogCertifiedByUserId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                    }
                                    else if (filteredDVIRLog.CertifiedBy.GetType() == typeof(NoUser))
                                    {
                                        dvirLogCertifiedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                    }
                                    else if (filteredDVIRLog.CertifiedBy.Id != null)
                                    {
                                        dvirLogCertifiedByUserId = geotabIdConverter.ToLong(filteredDVIRLog.CertifiedBy.Id);
                                    }
                                }

                                long? dvirLogDeviceId = null;
                                if (filteredDVIRLog.Device != null)
                                {
                                    if (filteredDVIRLog.Device.GetType() == typeof(NoDevice))
                                    {
                                        dvirLogDeviceId = AdapterDbSentinelIdsForMYGKnownIds.NoDeviceId;
                                    }
                                    else if (filteredDVIRLog.Device.Id != null)
                                    {
                                        dvirLogDeviceId = geotabIdConverter.ToLong(filteredDVIRLog.Device.Id);
                                    }
                                }
                                // Temporary logic to get DeviceId associated with a Trailer (which will be deprecated in the future).
                                if (dvirLogDeviceId == null && filteredDVIRLog.Trailer != null && filteredDVIRLog.Trailer.GetType() != typeof(NoTrailer) && filteredDVIRLog.Trailer.Id != null)
                                {
                                    dvirLogDeviceId = await GetTrailerDeviceIdAsync(filteredDVIRLog.Trailer, cancellationTokenSource, stopToken);
                                }
                                if (dvirLogDeviceId == null)
                                {
                                    logger.Warn($"Could not process {nameof(DVIRLog)} with GeotabId '{filteredDVIRLog.Id}' because its {nameof(DVIRLog.Device)} is null.");
                                    continue;
                                }

                                long? dvirLogDriverId = null;
                                if (filteredDVIRLog.Driver != null)
                                { 
                                    if (filteredDVIRLog.Driver.GetType() == typeof(NoDriver))
                                    {
                                        dvirLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                    }
                                    else if (filteredDVIRLog.Driver.GetType() == typeof(UnknownDriver))
                                    {
                                        dvirLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                    }
                                    else if (filteredDVIRLog.Driver.GetType() == typeof(NoUser))
                                    {
                                        dvirLogDriverId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                    }
                                    else if (filteredDVIRLog.Driver.Id != null)
                                    {
                                        dvirLogDriverId = geotabIdConverter.ToLong(filteredDVIRLog.Driver.Id);
                                    }
                                }

                                long? dvirLogRepairedByUserId = null;
                                if (filteredDVIRLog.RepairedBy != null)
                                {
                                    if (filteredDVIRLog.RepairedBy.GetType() == typeof(NoDriver))
                                    {
                                        dvirLogRepairedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoDriverId;
                                    }
                                    else if (filteredDVIRLog.RepairedBy.GetType() == typeof(UnknownDriver))
                                    {
                                        dvirLogRepairedByUserId = AdapterDbSentinelIdsForMYGKnownIds.UnknownDriverId;
                                    }
                                    else if (filteredDVIRLog.RepairedBy.GetType() == typeof(NoUser))
                                    {
                                        dvirLogRepairedByUserId = AdapterDbSentinelIdsForMYGKnownIds.NoUserId;
                                    }
                                    else if (filteredDVIRLog.RepairedBy.Id != null)
                                    {
                                        dvirLogRepairedByUserId = geotabIdConverter.ToLong(filteredDVIRLog.RepairedBy.Id);
                                    }
                                }

                                var dbStgDVIRLog2 = geotabDVIRLogDbStgDVIRLog2ObjectMapper.CreateEntity(filteredDVIRLog, dvirLogCertifiedByUserId, (long)dvirLogDeviceId, dvirLogDriverId, dvirLogRepairedByUserId);
                                dbStgDVIRLog2sToPersist.Add(dbStgDVIRLog2);
                                mappedDVIRLogs.Add((filteredDVIRLog, dbStgDVIRLog2));
                            }

                            // A DVIR defect whose defect isn't in the defect lists read before this batch was fetched forces a refresh of the defect lists now, so that a defect added since is found.
                            await ResolveDefectsMissingFromDefectListsAsync(mappedDVIRLogs.Select(mappedDVIRLog => mappedDVIRLog.DVIRLog), cancellationTokenSource, stopToken);

                            // A DVIR defect whose defect is in no defect list keeps the defect list, part and severity it was stored with, if it was written before.
                            var storedDVIRDefect2s = await GetStoredDVIRDefect2sOfDefectsNotInDefectListsAsync(mappedDVIRLogs.Select(mappedDVIRLog => mappedDVIRLog.DVIRLog), cancellationTokenSource, stopToken);

                            // Map the DVIRDefects associated with each DVIRLog, and their DefectRemarks.
                            foreach (var (dvirLog, dbStgDVIRLog2) in mappedDVIRLogs)
                            {
                                MapDVIRDefects(dvirLog, dbStgDVIRLog2, storedDVIRDefect2s, dbStgDVIRDefect2sToPersist, dbStgDVIRDefectRemark2sToPersist);
                            }
                        }

                        stopToken.ThrowIfCancellationRequested();

                        // Persist changes to database. Step 1: Persist the DbStgDVIRLog2, DbStgDVIRDefect2 and DbStgDVIRDefectRemark2 entities.
                        if (dbStgDVIRLog2sToPersist.Count != 0)
                        {
                            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                            {
                                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                                {
                                    try
                                    {
                                        // Truncate staging tables in case they contain any data:
                                        (string truncateDVIRLogs2Sql, string truncateDVIRDefects2Sql, string truncateDVIRDefectRemarks2Sql) = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => (TruncateStagingTableSQL_Postgres_DVIRLogs2, TruncateStagingTableSQL_Postgres_DVIRDefects2, TruncateStagingTableSQL_Postgres_DVIRDefectRemarks2),
                                            ConnectionInfo.DataAccessProviderType.SQLServer => (TruncateStagingTableSQL_SQLServer_DVIRLogs2, TruncateStagingTableSQL_SQLServer_DVIRDefects2, TruncateStagingTableSQL_SQLServer_DVIRDefectRemarks2),
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };
                                        await dbStgDVIRLog2Repo.ExecuteAsync(truncateDVIRLogs2Sql, null, cancellationTokenSource, true, adapterContext);
                                        await dbStgDVIRDefect2Repo.ExecuteAsync(truncateDVIRDefects2Sql, null, cancellationTokenSource, true, adapterContext);
                                        await dbStgDVIRDefectRemark2Repo.ExecuteAsync(truncateDVIRDefectRemarks2Sql, null, cancellationTokenSource, true, adapterContext);

                                        // Bulk-insert into the staging tables:
                                        await dbStgDVIRLog2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgDVIRLog2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);
                                        await dbStgDVIRDefect2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgDVIRDefect2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);
                                        await dbStgDVIRDefectRemark2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, dbStgDVIRDefectRemark2sToPersist, cancellationTokenSource, Logging.LogLevel.Info);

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

                        // Persist changes to database. Step 2: Merge entities from the staging tables into the production tables and update the DbOServiceTracking table.
                        await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                            {
                                try
                                {
                                    if (dbStgDVIRLog2sToPersist.Count != 0)
                                    {
                                        // Build the SQL statements to execute the merge procedures.
                                        (string mergeStgDVIRLogs2Sql, string mergeStgDVIRDefects2Sql, string mergeStgDVIRDefectRemarks2Sql) = adapterContext.ProviderType switch
                                        {
                                            ConnectionInfo.DataAccessProviderType.PostgreSQL => (MergeFunctionSQL_Postgres_DVIRLogs2, MergeFunctionSQL_Postgres_DVIRDefects2, MergeFunctionSQL_Postgres_DVIRDefectRemarks2),
                                            ConnectionInfo.DataAccessProviderType.SQLServer => (MergeProcedureSQL_SQLServer_DVIRLogs2, MergeProcedureSQL_SQLServer_DVIRDefects2, MergeProcedureSQL_SQLServer_DVIRDefectRemarks2),
                                            _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
                                        };

                                        // Execute the merge procedures.
                                        await dbStgDVIRLog2Repo.ExecuteAsync(mergeStgDVIRLogs2Sql, null, cancellationTokenSource);
                                        await dbStgDVIRDefect2Repo.ExecuteAsync(mergeStgDVIRDefects2Sql, null, cancellationTokenSource);
                                        await dbStgDVIRDefectRemark2Repo.ExecuteAsync(mergeStgDVIRDefectRemarks2Sql, null, cancellationTokenSource);

                                        // Cloud Analytics Publisher batch manifest: with the switch on, the three merges are recorded in this unit of work, on the connection that runs them, a row each
                                        // whenever they run. A merged log whose DateTime moved writes its defects and their remarks again under the new DateTime, and a moved defect writes its remarks
                                        // again, each with the staged parent's RecordLastChangedUtc: so a defect's ranges also cover the staged logs', and a remark's the staged logs' and defects'.
                                        if (adapterConfiguration.EnableBatchManifest == true)
                                        {
                                            var logStamps = GcapTimeRange.Of(dbStgDVIRLog2sToPersist, entity => entity.RecordLastChangedUtc).Value;
                                            var logKeys = GcapTimeRange.Of(dbStgDVIRLog2sToPersist, entity => entity.DateTime).Value;
                                            var defectStamps = GcapTimeRange.Union(GcapTimeRange.Of(dbStgDVIRDefect2sToPersist, entity => entity.RecordLastChangedUtc), logStamps).Value;
                                            var defectKeys = GcapTimeRange.Union(GcapTimeRange.Of(dbStgDVIRDefect2sToPersist, entity => entity.DVIRLogDateTime), logKeys).Value;
                                            var remarkStamps = GcapTimeRange.Union(GcapTimeRange.Of(dbStgDVIRDefectRemark2sToPersist, entity => entity.RecordLastChangedUtc), defectStamps).Value;
                                            var remarkKeys = GcapTimeRange.Union(GcapTimeRange.Of(dbStgDVIRDefectRemark2sToPersist, entity => entity.DVIRLogDateTime), defectKeys).Value;
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("DVIRLogs2"), dvirLogGeotabObjectFeeder.LastFeedVersion, dbStgDVIRLog2sToPersist.Count, logStamps.Min, logStamps.Max, logKeys.Min, logKeys.Max));
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("DVIRDefects2"), dvirLogGeotabObjectFeeder.LastFeedVersion, dbStgDVIRDefect2sToPersist.Count, defectStamps.Min, defectStamps.Max, defectKeys.Min, defectKeys.Max));
                                            await gcapBatchManifestRecorder.RecordMergeAsync(adapterContext, GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("DVIRDefectRemarks2"), dvirLogGeotabObjectFeeder.LastFeedVersion, dbStgDVIRDefectRemark2sToPersist.Count, remarkStamps.Min, remarkStamps.Max, remarkKeys.Min, remarkKeys.Max));
                                        }
                                    }

                                    // DbOServiceTracking:
                                    if (dbStgDVIRLog2sToPersist.Count != 0)
                                    {
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DVIRLogProcessor2, dvirLogGeotabObjectFeeder.LastFeedRetrievalTimeUtc, dvirLogGeotabObjectFeeder.LastFeedVersion);
                                    }
                                    else
                                    {
                                        // No DVIRLogs were returned, but the OServiceTracking record for this service still needs to be updated to show that the service is operating.
                                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DVIRLogProcessor2, DateTime.UtcNow, dvirLogGeotabObjectFeeder.LastFeedVersion);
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
                        dvirLogGeotabObjectFeeder.FeedResultData.Clear();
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
                        if (!string.IsNullOrEmpty(violatedConstraint) && dvirLogForeignKeyServiceDependencyMap.TryGetDependency(violatedConstraint, out AdapterService prerequisiteService))
                        {
                            await awaiter.WaitForPrerequisiteServiceToProcessEntitiesAsync(prerequisiteService, stopToken);
                            // After waiting, this iteration's attempt is considered "handled" by waiting. The next iteration will be the actual retry of the operation.
                            logger.Debug($"Iteration handling for FK violation on '{violatedConstraint}' complete (waited for {prerequisiteService}). Ready for next iteration.");
                        }
                        else
                        {
                            // FK violation occurred, but constraint name not found OR not included in the dependency map.
                            string reason = string.IsNullOrEmpty(violatedConstraint) ? "constraint name not extractable" : $"constraint '{violatedConstraint}' not included in dvirLogForeignKeyServiceDependencyMap";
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
                if (dvirLogGeotabObjectFeeder.FeedCurrent == true)
                {
                    await awaiter.WaitForConfiguredIntervalAsync(delayTimeSpan, DelayIntervalType.Feed, stopToken);
                }
            }
        }

        /// <summary>
        /// TEMPORARY METHOD: Retrieves the DeviceId associated with a <see cref="Trailer"/>. This is a temporary method that will be removed once <see cref="DVIRLog.Trailer"/> is deprecated and <see cref="DVIRLog.Device"/> is always populated (for Devices and Trailers). 
        /// </summary>
        /// <param name="trailer">The Trailer for which to retrieve the asscoiated Device Id.</param>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the lookup's retries when the adapter stops. The query keeps <paramref name="cancellationTokenSource"/>.</param>
        /// <returns></returns>
        async Task<long?> GetTrailerDeviceIdAsync(Trailer trailer, CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            // Build the SQL statement to use based on database provider type.
            var sql = adapterContext.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.SQLServer => @"SELECT * FROM [dbo].[Devices2] WHERE [TmpTrailerId] = @TmpTrailerId;",
                ConnectionInfo.DataAccessProviderType.PostgreSQL => @"SELECT * FROM public.""Devices2"" WHERE ""TmpTrailerId"" = @TmpTrailerId;",
                _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };

            // Set the parameters for the SQL query.
            var dvirLogTrailerId = geotabIdConverter.ToGuid(trailer.Id);
            var parameters = new
            {
                TmpTrailerId = dvirLogTrailerId
            };

            // Execute the SQL query to retrieve the Device associated with the Trailer.
            IEnumerable<DbDevice2> dbDevice2s = null;
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        dbDevice2s = await dbDevice2Repo.QueryAsync(sql, parameters, cancellationTokenSource);
                    }
                    catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                    {
                        exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                        throw;
                    }
                }
            }, new Context(), stopToken);

            var dbDevice2 = dbDevice2s.FirstOrDefault();
            if (dbDevice2 != null)
            {
                return dbDevice2.id;
            }
            else
            {
                logger.Warn($"No Device found for Trailer with GeotabId {trailer.Id}.");
                return null;
            }
        }

        /// <summary>
        /// Starts the current <see cref="DVIRLogProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.DVIRLogProcessor2, adapterConfiguration.DisableMachineNameValidation);

            // Cloud Analytics Publisher batch manifest: with the switch on, this service checks for a tracking write that no copy of the adapter announced, and records its writer
            // status, before the tracking refresh below, which announces itself.
            if (adapterConfiguration.EnableBatchManifest == true)
            {
                await gcapWriterStatusReporter.RecordServiceStartAsync(AdapterService.DVIRLogProcessor2, adapterConfiguration.EnableDVIRLogFeed);
            }

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DVIRLogProcessor2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(DVIRLogProcessor2), adapterConfiguration.EnableDVIRLogFeed);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableDVIRLogFeed == true)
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
        /// Stops the current <see cref="DVIRLogProcessor2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(DVIRLogProcessor2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Builds a list of <see cref="DefectListPartDefect2"/> objects by retrieving all defect lists in the database and flattening the trees - capturing the defect list, part and part defect information required when processing <see cref="DVIRDefect"/> information associated with <see cref="DVIRLog"/>s. Does so at the service's first iteration and then once per <see cref="IAdapterConfiguration.DVIRDefectListCacheRefreshIntervalMinutes"/>; a DVIR defect whose defect isn't in the list forces a read sooner (<see cref="ResolveDefectsMissingFromDefectListsAsync"/>).
        /// </summary>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token, which ends any hold for database maintenance after the call to MyGeotab.</param>
        /// <returns></returns>
        async Task UpdateDefectListPartDefect2sDictionaryAsync(CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            // Only update the cache if the defectListPartDefect2CacheExpiryTime has been reached.
            var currentTime = DateTime.Now;
            if (currentTime < defectListPartDefect2CacheExpiryTime)
            {
                return;
            }

            await RefreshDefectListPartDefect2sDictionaryAsync(cancellationTokenSource, stopToken);

            // The read succeeded: set a new cache expiry time, and forget the defects that earlier reads didn't find, so that a DVIR defect naming one forces a read again.
            defectIdsNotInDefectLists.Clear();
            defectListPartDefect2CacheExpiryTime = currentTime.AddMinutes(adapterConfiguration.DVIRDefectListCacheRefreshIntervalMinutes);
        }

        /// <summary>
        /// Makes sure that each defect named by the DVIR defects of <paramref name="dvirLogs"/>, a batch just fetched, has been looked for in defect lists read after the batch was fetched. If a defect is neither in the defect lists (<see cref="defectListPartDefect2sDictionary"/>) nor among those that such a read didn't find (<see cref="defectIdsNotInDefectLists"/>), reads the defect lists again now, at most once per <see cref="MinimumIntervalBetweenForcedDefectListRefreshes"/>, first waiting for what remains of that interval; then remembers each such defect still not found. So a defect added to a defect list after the last read is found, and one that no defect list holds forces no further reads. A failed read ends the iteration before the batch is written, so the next iteration fetches the batch again.
        /// </summary>
        /// <param name="dvirLogs">The DVIR logs of the batch.</param>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token, which ends the wait and any hold for database maintenance.</param>
        /// <returns></returns>
        async Task ResolveDefectsMissingFromDefectListsAsync(IEnumerable<DVIRLog> dvirLogs, CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            var missingDefectIds = dvirLogs
                .Where(dvirLog => dvirLog.DVIRDefects != null)
                .SelectMany(dvirLog => dvirLog.DVIRDefects)
                .Select(dvirDefect => dvirDefect.Defect.Id)
                .Where(defectId => defectListPartDefect2sDictionary.ContainsKey(defectId) == false && defectIdsNotInDefectLists.Contains(defectId) == false)
                .Distinct()
                .ToList();
            if (missingDefectIds.Count == 0)
            {
                return;
            }

            if (lastForcedDefectListRefreshTimestamp != null)
            {
                var remainingInterval = MinimumIntervalBetweenForcedDefectListRefreshes - timeProvider.GetElapsedTime(lastForcedDefectListRefreshTimestamp.Value);
                if (remainingInterval > TimeSpan.Zero)
                {
                    logger.Debug($"Waiting {remainingInterval.TotalSeconds:0} seconds before reading the defect lists again: they were last read for a missing defect less than {MinimumIntervalBetweenForcedDefectListRefreshes.TotalMinutes} minute(s) ago.");
                    await awaiter.WaitForDelayAsync(remainingInterval, "for its interval between forced reads of the defect lists to pass", stopToken);
                }
            }

            logger.Info($"{missingDefectIds.Count} defect(s) named by DVIR defects in this batch are not in the defect lists last read from MyGeotab. Reading the defect lists again.");
            lastForcedDefectListRefreshTimestamp = timeProvider.GetTimestamp();
            await RefreshDefectListPartDefect2sDictionaryAsync(cancellationTokenSource, stopToken);

            foreach (var defectId in missingDefectIds)
            {
                if (defectListPartDefect2sDictionary.ContainsKey(defectId) == false)
                {
                    defectIdsNotInDefectLists.Add(defectId);
                }
            }
        }

        /// <summary>
        /// The most DVIR defect ids that <see cref="GetStoredDVIRDefect2sOfDefectsNotInDefectListsAsync"/> puts in one query: SQL Server takes at most 2,100 parameters in a command.
        /// </summary>
        const int MaximumIdsPerStoredDVIRDefect2Query = 1000;

        /// <summary>
        /// Reads, from the adapter database, the stored rows of those DVIR defects of <paramref name="dvirLogs"/> whose defect is not in the defect lists (<see cref="defectListPartDefect2sDictionary"/>), by DVIR defect id, so that <see cref="MapDVIRDefects"/> writes such a DVIR defect again with the defect list, part and severity it was stored with, rather than writing nulls over them. Reads nothing, and returns an empty dictionary, if every defect is in the defect lists. A DVIR defect not stored yet has no entry.
        /// </summary>
        /// <param name="dvirLogs">The DVIR logs of the batch.</param>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token: it ends the query's retries when the adapter stops. The query keeps <paramref name="cancellationTokenSource"/>.</param>
        /// <returns>The stored rows, by DVIR defect id.</returns>
        async Task<IReadOnlyDictionary<Guid, DbDVIRDefect2>> GetStoredDVIRDefect2sOfDefectsNotInDefectListsAsync(IEnumerable<DVIRLog> dvirLogs, CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            var storedDVIRDefect2s = new Dictionary<Guid, DbDVIRDefect2>();
            var dvirDefectIds = dvirLogs
                .Where(dvirLog => dvirLog.DVIRDefects != null)
                .SelectMany(dvirLog => dvirLog.DVIRDefects)
                .Where(dvirDefect => defectListPartDefect2sDictionary.ContainsKey(dvirDefect.Defect.Id) == false)
                .Select(dvirDefect => geotabIdConverter.ToGuid(dvirDefect.Id))
                .Distinct()
                .ToList();
            if (dvirDefectIds.Count == 0)
            {
                return storedDVIRDefect2s;
            }

            // On PostgreSQL, DVIRDefects2 is partitioned by DVIRLogDateTime and has no index on id alone: its keys table gives each row's partition key. On SQL Server, UI_DVIRDefects2_Id is an index on id.
            var sql = adapterContext.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.PostgreSQL => @"SELECT d.* FROM public.""keys_DVIRDefects2"" k INNER JOIN public.""DVIRDefects2"" d ON d.""DVIRLogDateTime"" = k.""DVIRLogDateTime"" AND d.""id"" = k.""id"" WHERE k.""id"" = ANY(@Ids);",
                ConnectionInfo.DataAccessProviderType.SQLServer => @"SELECT * FROM [dbo].[DVIRDefects2] WHERE [id] IN @Ids;",
                _ => throw new Exception($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };

            foreach (var dvirDefectIdChunk in dvirDefectIds.Chunk(MaximumIdsPerStoredDVIRDefect2Query))
            {
                IEnumerable<DbDVIRDefect2> dbDVIRDefect2s = null;
                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                {
                    using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    {
                        try
                        {
                            dbDVIRDefect2s = await dbDVIRDefect2Repo.QueryAsync(sql, new { Ids = dvirDefectIdChunk }, cancellationTokenSource);
                        }
                        catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                        {
                            exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                            throw;
                        }
                    }
                }, new Context(), stopToken);

                foreach (var dbDVIRDefect2 in dbDVIRDefect2s)
                {
                    storedDVIRDefect2s[dbDVIRDefect2.id] = dbDVIRDefect2;
                }
            }
            return storedDVIRDefect2s;
        }

        /// <summary>
        /// Maps the <see cref="DVIRDefect"/>s of <paramref name="dvirLog"/>, and their <see cref="DefectRemark"/>s, and adds them to the entities to persist. Each DVIRDefect takes its defect list and part from <see cref="defectListPartDefect2sDictionary"/>. Called after <see cref="ResolveDefectsMissingFromDefectListsAsync"/>: a DVIRDefect whose defect still isn't there is in no defect list MyGeotab returns. It is written, with a warning, with the defect list, part, defect name and severity of its row in <paramref name="storedDVIRDefect2s"/> if it has one for the same defect with a defect list, since the merge would otherwise write nulls over them; otherwise without a defect list, part or severity.
        /// </summary>
        /// <param name="dvirLog">The DVIR log.</param>
        /// <param name="dbStgDVIRLog2">The entity mapped from <paramref name="dvirLog"/>.</param>
        /// <param name="storedDVIRDefect2s">The stored rows of the DVIR defects whose defect is in no defect list, by DVIR defect id (<see cref="GetStoredDVIRDefect2sOfDefectsNotInDefectListsAsync"/>).</param>
        /// <param name="dbStgDVIRDefect2sToPersist">The DVIR defect entities to persist, to which those mapped are added.</param>
        /// <param name="dbStgDVIRDefectRemark2sToPersist">The DVIR defect remark entities to persist, to which those mapped are added.</param>
        void MapDVIRDefects(DVIRLog dvirLog, DbStgDVIRLog2 dbStgDVIRLog2, IReadOnlyDictionary<Guid, DbDVIRDefect2> storedDVIRDefect2s, List<DbStgDVIRDefect2> dbStgDVIRDefect2sToPersist, List<DbStgDVIRDefectRemark2> dbStgDVIRDefectRemark2sToPersist)
        {
            if (dvirLog.DVIRDefects == null)
            {
                return;
            }

            foreach (var dvirDefect in dvirLog.DVIRDefects)
            {
                Defect defect = dvirDefect.Defect;

                // Get the DefectListPartDefect2 associated with the subject Defect.
                if (defectListPartDefect2sDictionary.TryGetValue(defect.Id, out var defectListPartDefect2) == false)
                {
                    // The stored values are kept only if they belong to this defect and the row has a defect list: a row written earlier without one has nothing to keep.
                    if (storedDVIRDefect2s.TryGetValue(geotabIdConverter.ToGuid(dvirDefect.Id), out var storedDVIRDefect2) && storedDVIRDefect2.DefectId == defect.Id.ToString() && storedDVIRDefect2.DefectListId != null)
                    {
                        logger.Warn($"The Defect '{defect.Id}' of the DVIRDefect '{dvirDefect.Id}' of DVIRLog '{dvirLog.Id}' is in no defect list that MyGeotab returns, even after the defect lists were read again (it may have been deleted or removed from its list). The DVIRDefect is written with the defect list, part and severity it was stored with.");
                        defectListPartDefect2 = new DefectListPartDefect2
                        {
                            DefectListAssetType = storedDVIRDefect2.DefectListAssetType,
                            DefectListID = storedDVIRDefect2.DefectListId,
                            DefectListName = storedDVIRDefect2.DefectListName,
                            PartID = storedDVIRDefect2.PartId,
                            PartName = storedDVIRDefect2.PartName,
                            DefectID = defect.Id.ToString(),
                            DefectName = storedDVIRDefect2.DefectName ?? defect.Name,
                            DefectSeverity = storedDVIRDefect2.DefectSeverityId
                        };
                    }
                    else
                    {
                        logger.Warn($"The Defect '{defect.Id}' of the DVIRDefect '{dvirDefect.Id}' of DVIRLog '{dvirLog.Id}' is in no defect list that MyGeotab returns, even after the defect lists were read again (it may have been deleted or removed from its list). The DVIRDefect is written without its defect list, part and severity.");
                        defectListPartDefect2 = new DefectListPartDefect2 { DefectID = defect.Id.ToString(), DefectName = defect.Name ?? (storedDVIRDefect2?.DefectId == defect.Id.ToString() ? storedDVIRDefect2.DefectName : null) };
                    }
                }

                var dbStgDVIRDefect2 = geotabDVIRDefectDbStgDVIRDefect2ObjectMapper.CreateEntity(dbStgDVIRLog2, dvirDefect, defect, defectListPartDefect2);
                dbStgDVIRDefect2sToPersist.Add(dbStgDVIRDefect2);

                // Process any DefectRemarks associated with the subject DVIRDefect.
                if (dvirDefect.DefectRemarks != null)
                {
                    foreach (var dvirDefectRemark in dvirDefect.DefectRemarks)
                    {
                        var dbStgDVIRDefectRemark2 = geotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper.CreateEntity(dbStgDVIRDefect2, dvirDefectRemark);
                        dbStgDVIRDefectRemark2sToPersist.Add(dbStgDVIRDefectRemark2);
                    }
                }
            }
        }

        /// <summary>
        /// Reads every defect list from MyGeotab and replaces <see cref="defectListPartDefect2sDictionary"/> with what it finds.
        /// </summary>
        /// <param name="cancellationTokenSource">The <see cref="CancellationTokenSource"/>.</param>
        /// <param name="stopToken">The service's stop token, which ends any hold for database maintenance after the call to MyGeotab.</param>
        /// <returns></returns>
        async Task RefreshDefectListPartDefect2sDictionaryAsync(CancellationTokenSource cancellationTokenSource, CancellationToken stopToken)
        {
            CancellationToken cancellationToken = cancellationTokenSource.Token;

            // The new list is built aside and replaces the cache only once it is complete. If the call to MyGeotab fails as a loss of connectivity, the cache keeps the list it had,
            // and the failure ends the iteration before its batch is written: the next iteration tries again. (Any other failure, here or while the list is built, is fatal, as before.)
            var refreshedDefectListPartDefect2sDictionary = new Dictionary<Id, DefectListPartDefect2>();

            // Get all defect lists. Through the awaiter: while a long call goes on (the MyGeotab API helper's retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends. The stop token ends the helper's retries and its waits between them.
            DefectSearch defectSearch = new()
            {
                IncludeAllTrees = true
            };
            var defectLists = await awaiter.WaitForMyGeotabCallAsync(() => myGeotabAPIHelper.GetAsync<Defect>(defectSearch, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, stopToken), stopToken);

            cancellationToken.ThrowIfCancellationRequested();

            // Enumerate the defect lists, getting the parts associated with each defect list.
            foreach (var defectList in defectLists)
            {
                var defectListParts = defectList.Children;
                // Enumerate the parts associated with the current defect list, getting the defects associated with each part.
                foreach (var part in defectListParts)
                {
                    // First, add a virtual DefectListPartDefect2 to account for situations where the user chooses "other" when loggng a DVIRDefect (vs. selecting a part or defined defect from the lists provided). This will simplify DVIRLog processing logic later.
                    Defect virtualDefect = (Defect)part;
                    AddDefectListPartDefect2ToList(defectList.AssetType.ToString(), defectList.Id.ToString(), defectList.Name, part.Id.ToString(), part.Name, virtualDefect.Id.ToString(), virtualDefect.Name, (short?)virtualDefect.Severity, refreshedDefectListPartDefect2sDictionary);

                    // Now, process the defects associated with the subject part.
                    var partDefects = part.Children;
                    foreach (var partDefect in partDefects)
                    {
                        if (partDefect is Defect defect)
                        {
                            AddDefectListPartDefect2ToList(defectList.AssetType.ToString(), defectList.Id.ToString(), defectList.Name, part.Id.ToString(), part.Name, defect.Id.ToString(), defect.Name, (short?)defect.Severity, refreshedDefectListPartDefect2sDictionary);
                        }
                        else
                        {
                            logger.Debug($"partDefect '{partDefect.Id} ({partDefect.Name})' is not a Defect.");
                        }
                    }
                }
            }

            // The list is complete: replace the cache.
            defectListPartDefect2sDictionary = refreshedDefectListPartDefect2sDictionary;
        }
    }
}
