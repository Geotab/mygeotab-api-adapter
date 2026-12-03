using Dapper;
using Dapper.Contrib.Extensions;
using MyGeotabAPIAdapter;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Models;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using Polly;
using Polly.Wrap;
using System.Data;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace GeotabDIGAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that provisions devices by processing records from the <see cref="nameof(DbGdaQProvisionDevice)"/> table and interacting with the MyAdmin API.
    /// </summary>
    class DeviceProvisioningService : BackgroundService
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IDIGAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IDIGAdapterDatabaseObjectNames digAdapterDatabaseObjectNames;
        readonly IAdapterEnvironment<DbGdaOServiceTracking> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<DeviceProvisioningService> awaiter;
        readonly IExceptionHelper exceptionHelper;
        readonly IMyAdminAPIHelper myAdminAPIHelper;
        readonly IServiceTracker<DbGdaOServiceTracking> serviceTracker;
        readonly IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine;
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;

        // Entity Persisters
        readonly IGenericEntityPersister<DbGdaQProvisionDevice> dbGdaQProvisionDeviceEntityPersister;
        readonly IGenericEntityPersister<DbGdaQProvisionDeviceFail> dbGdaQProvisionDeviceFailEntityPersister;
        readonly IGenericEntityPersister<DbGdaProvisionedDevice> dbGdaProvisionedDeviceEntityPersister;

        // Mappers
        readonly IDbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper dbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper;
        readonly IDbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper dbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper;

        readonly Logger logger = LogManager.GetCurrentClassLogger();

        // Whether the iteration is skipping its work because the MyAdmin API's last login gave up, so that the skip is logged
        // once each time that state begins rather than on every iteration.
        bool isSkippingForLoginFailure;

        const int DeviceProvisioningBatchSize = 5000;

        // The age after which the claim procedure takes a claimed record back, and moves a record marked as sent
        // (ProvisioningRequestSentUtc) to the fail table. It must stay well above the longest one provisioning attempt can
        // last after its record is marked, or a request still on the wire would be failed under the instance waiting for
        // it. Today an attempt is bounded at 300 seconds by the MyAdmin client the provisioning calls share, whatever
        // TimeoutSecondsForDIGTasks says, plus the stop's grace period. A change that lets one attempt last more than about
        // 25 minutes must raise this too. A result that comes back during database maintenance, once the service counts as
        // paused for it, is recorded only when maintenance ends, so the mark can outlive a maintenance pause: a pause longer
        // than this leaves the record's mark stale until then, which only another instance's claim would act on.
        const int StaleThresholdMinutes = 30;
        const int ExecutionThrottleEngagingRecordCount = 1;
        const int DefaultDeviceProvisioningServiceIntervalSeconds = 10;

        /// <summary>
        /// The number of failed devices in a row, not counting MyAdmin's business rejections of a device, that stops a batch, as an outcome-unknown provisioning does at once (see <see cref="ProcessBatchOfDevicesToBeProvisionedAsync"/>).
        /// </summary>
        const int ConsecutiveFailuresThatStopABatch = 10;

        /// <summary>
        /// The number of successfully provisioned devices in a row after which the pause that follows a stopped batch starts again from its shortest step.
        /// </summary>
        const int ConsecutiveSuccessesThatResetThePause = 5;

        /// <summary>
        /// The maximum number of claimed records released back to the queue in a single statement. Bounded because the parameter list is expanded inline on SQL Server, whose limit is 2,100 parameters.
        /// </summary>
        const int ReleaseClaimedRecordsChunkSize = 500;

        /// <summary>
        /// The pause before the next claim after a stopped batch, by the number of batches stopped in a row: 1, 2, 5, then 10 minutes.
        /// </summary>
        static readonly TimeSpan[] StoppedBatchPauses = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)];

        /// <summary>
        /// The least time a pass of the service's loop takes while a pause is under way, so that a wait that ends early never makes the loop spin.
        /// </summary>
        static readonly TimeSpan PauseLoopFloor = TimeSpan.FromSeconds(1);

        // Batches stopped in a row, which sets the length of the next pause, and devices provisioned in a row since the last
        // failure. Nothing is claimed before resumeAtUtc.
        int consecutiveStoppedBatches;
        int consecutiveSuccessfulDevices;
        DateTime? resumeAtUtc;

        /// <summary>
        /// Initializes a new instance of the <see cref="DeviceProvisioningService"/> class.
        /// </summary>
        public DeviceProvisioningService(
            IDIGAdapterConfiguration adapterConfiguration,
            IAdapterStopTokens adapterStopTokens,
            IDIGAdapterDatabaseObjectNames digAdapterDatabaseObjectNames,
            IAdapterEnvironment<DbGdaOServiceTracking> adapterEnvironment,
            IBackgroundServiceAwaiter<DeviceProvisioningService> awaiter,
            IExceptionHelper exceptionHelper,
            IMyAdminAPIHelper myAdminAPIHelper,
            IServiceTracker<DbGdaOServiceTracking> serviceTracker,
            IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine,
            IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext,
            IGenericEntityPersister<DbGdaQProvisionDevice> dbGdaQProvisionDeviceEntityPersister,
            IGenericEntityPersister<DbGdaQProvisionDeviceFail> dbGdaQProvisionDeviceFailEntityPersister,
            IGenericEntityPersister<DbGdaProvisionedDevice> dbGdaProvisionedDeviceEntityPersister,
            IDbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper dbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper,
            IDbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper dbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper)
        {
            this.adapterConfiguration = adapterConfiguration;
            this.adapterStopTokens = adapterStopTokens;
            this.digAdapterDatabaseObjectNames = digAdapterDatabaseObjectNames;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.exceptionHelper = exceptionHelper;
            this.myAdminAPIHelper = myAdminAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;
            this.adapterContext = adapterContext;
            this.dbGdaQProvisionDeviceEntityPersister = dbGdaQProvisionDeviceEntityPersister;
            this.dbGdaQProvisionDeviceFailEntityPersister = dbGdaQProvisionDeviceFailEntityPersister;
            this.dbGdaProvisionedDeviceEntityPersister = dbGdaProvisionedDeviceEntityPersister;
            this.dbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper = dbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper;
            this.dbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper = dbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper;

            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <summary>
        /// Builds the SQL statement for executing the spClaimQProvisionDevicesBatch stored procedure/function based on the database provider type.
        /// </summary>
        /// <returns>The SQL statement formatted for the current database provider.</returns>
        string BuildSqlToExecuteSpClaimQProvisionDevicesBatch()
        {
            var storedProcedureName = digAdapterDatabaseObjectNames.SpClaimQProvisionDevicesBatchName;

            return adapterContext.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.PostgreSQL =>
                    $@"SELECT * FROM {SqlMapperExtensions.FormatTableNameForSql(storedProcedureName, "npgsqlconnection")}(@BatchSize::integer, @StaleThresholdMinutes::integer, @MaxClaimAttempts::integer);",
                ConnectionInfo.DataAccessProviderType.SQLServer =>
                    $"EXEC {SqlMapperExtensions.FormatTableNameForSql(storedProcedureName, "sqlconnection")} @BatchSize = @BatchSize, @StaleThresholdMinutes = @StaleThresholdMinutes, @MaxClaimAttempts = @MaxClaimAttempts;",
                _ => throw new NotSupportedException($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };
        }

        /// <summary>
        /// Iteratively executes the business logic until the service is stopped.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // The adapter's shared stop signal ends this service's waits and retries as soon as the adapter begins to stop,
            // whichever service the host stops first (see IAdapterStopTokens). Everything below uses the linked token.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;
            var delayTimeSpan = TimeSpan.FromSeconds(DefaultDeviceProvisioningServiceIntervalSeconds);

            while (!stopToken.IsCancellationRequested)
            {
                await PrepareForExecutionAsync(stopToken);

                try
                {
                    // After a stopped batch, nothing is claimed until the pause ends. The pause is waited in passes of this
                    // loop, so that each pass first waits for maintenance and prerequisites as usual. A wait that ends early
                    // for anything but maintenance waits out a loss of connectivity, then a short floor, so that a pass never
                    // completes without yielding.
                    if (resumeAtUtc.HasValue)
                    {
                        var remainingPause = resumeAtUtc.Value - DateTime.UtcNow;
                        if (remainingPause > TimeSpan.Zero)
                        {
                            await awaiter.WaitForConfiguredIntervalAsync(remainingPause, DelayIntervalType.Wait, stopToken);
                            if (DateTime.UtcNow < resumeAtUtc.Value && !IsDatabaseMaintenanceInProgress())
                            {
                                await awaiter.WaitForConnectivityRestorationIfNeededAsync(stopToken);
                                await Task.Delay(PauseLoopFloor, stopToken);
                            }
                            continue;
                        }
                        resumeAtUtc = null;
                    }

                    var result = await ExecuteIterationBusinessLogicAsync(stopToken);

                    if (result is ProvisioningBatchProcessingResult { Pause: TimeSpan pause })
                    {
                        // A stopped batch: the pause replaces the usual wait.
                        resumeAtUtc = DateTime.UtcNow + pause;
                    }
                    else if (result.ShouldThrottle(ExecutionThrottleEngagingRecordCount))
                    {
                        await awaiter.WaitForConfiguredIntervalAsync(
                            delayTimeSpan, DelayIntervalType.Wait, stopToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    logger.Warn($"{CurrentClassName} process cancelled.");
                    throw;
                }
                catch (AdapterDatabaseConnectionException databaseConnectionException)
                {
                    HandleAdapterDatabaseConnectionException(databaseConnectionException);
                }
                catch (MyAdminConnectionException myAdminConnectionException)
                {
                    HandleMyAdminConnectionException(myAdminConnectionException);
                }
                catch (Exception ex)
                {
                    HandleGenericException(ex);
                }
            }
        }

        /// <summary>
        /// Executes the business logic for a single iteration of <see cref="ExecuteAsync(CancellationToken)"/>.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        async Task<BatchProcessingResult> ExecuteIterationBusinessLogicAsync(CancellationToken stoppingToken)
        {
            MethodBase? methodBase = MethodBase.GetCurrentMethod();
            logger.Trace($"Started iteration of {methodBase?.ReflectedType?.Name}.{methodBase?.Name}");

            // While the MyAdmin API's last login has given up, nothing is claimed and no MyAdmin API call is made: each would
            // fail at once, and a claim would only use up one of each record's claim attempts. The service tracking record is
            // still updated, so that the services that check this one's heartbeat don't stop too, and the loop then waits its
            // configured interval as it does when there is nothing to do. The Orchestrator logs in again at the pace of the
            // login back-off, and clears the state when a login succeeds.
            if (stateMachine.IsStateReasonActive(StateReason.MyAdminLoginFailed))
            {
                if (!isSkippingForLoginFailure)
                {
                    isSkippingForLoginFailure = true;
                    logger.Warn($"{CurrentClassName} is skipping its work: the MyAdmin API login failed. See the Orchestrator's Error for what to fix. Queued devices stay queued and are provisioned once a login succeeds.");
                }
                await UpdateServiceTrackingRecordAsync(stoppingToken);
                return new BatchProcessingResult { TotalCount = 0, SuccessCount = 0, FailureCount = 0 };
            }
            isSkippingForLoginFailure = false;

            // Retrieve a batch of DbGdaQProvisionDevice entities from the database (FIFO order by RecordCreationTimeUtc).
            var dbGdaQProvisionDevices = await GetBatchOfDevicesToBeProvisionedAsync(stoppingToken);

            if (!dbGdaQProvisionDevices.Any())
            {
                logger.Debug($"No records retrieved from {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} table.");

                // No records were returned, but the OServiceTracking record for this service still
                // needs to be updated to show that the service is operating. This is required for
                // dependent services that check ServiceIsRunningAsync/ServiceHasBeenRunAsync.
                await UpdateServiceTrackingRecordAsync(stoppingToken);

                return new BatchProcessingResult
                {
                    TotalCount = 0,
                    SuccessCount = 0,
                    FailureCount = 0
                };
            }

            logger.Info($"Retrieved {dbGdaQProvisionDevices.Count()} records from {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} table. Processing...");

            // Process the batch of DbGdaQProvisionDevice entities.
            var result = await ProcessBatchOfDevicesToBeProvisionedAsync(dbGdaQProvisionDevices, stoppingToken);

            // Update DbGdaOServiceTracking.
            await UpdateServiceTrackingRecordAsync(stoppingToken);

            if (result.FailureCount > 0)
            {
                logger.Warn($"Of the {result.TotalCount} records from the {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} table, {result.SuccessCount} were successfully processed and {result.FailureCount} failed. Copies of any failed records have been inserted into the {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName} table for reference.");
            }
            else
            {
                logger.Info($"Of the {result.TotalCount} records from the {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} table, {result.SuccessCount} were successfully processed and {result.FailureCount} failed.");
            }

            logger.Trace($"Completed iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

            return result;
        }

        /// <summary>
        /// Atomically claims and retrieves a batch of <see cref="DbGdaQProvisionDevice"/> records from the adapter database. Uses a stored procedure/function that implements atomic claim semantics with row locking to prevent duplicate processing in multi-instance scenarios and to ensure crash recovery.
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        async Task<IEnumerable<DbGdaQProvisionDevice>> GetBatchOfDevicesToBeProvisionedAsync(CancellationToken cancellationToken)
        {
            return await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var repo = new BaseRepository<DbGdaQProvisionDevice>(adapterContext);

                var sql = BuildSqlToExecuteSpClaimQProvisionDevicesBatch();
                var parameters = new
                {
                    BatchSize = DeviceProvisioningBatchSize,
                    StaleThresholdMinutes,
                    MaxClaimAttempts = adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts
                };

                return await repo.QueryAsync(sql, parameters, cancellationTokenSource, true, adapterContext);
            }, new Context(), cancellationToken);
        }

        void HandleAdapterDatabaseConnectionException(AdapterDatabaseConnectionException ex)
        {
            exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
            stateMachine.HandleException(ex, NLogLogLevelName.Error);
        }

        void HandleMyAdminConnectionException(MyAdminConnectionException ex)
        {
            exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
            stateMachine.HandleException(ex, NLogLogLevelName.Error);
        }

        void HandleGenericException(Exception ex)
        {
            exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
            stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
        }

        /// <summary>
        /// Persists the results of device provisioning operations to the database in batches. Successful provisions are moved to ProvisionedDevices, failures to Q_ProvisionDevicesFail, and processed records are deleted from Q_ProvisionDevices.
        /// </summary>
        /// <param name="successfulProvisions">List of successfully provisioned devices with their serial numbers.</param>
        /// <param name="failedProvisions">List of failed provisions with their failure reasons.</param>
        /// <param name="cancellationToken">Ends the write and its retries. After a provisioning call that returned, the caller passes the grace token (see <see cref="IAdapterStopTokens.Grace"/>), so that a stop doesn't cut the write short.</param>
        /// <returns></returns>
        async Task PersistDeviceProvisioningResultsAsync(
            List<(DbGdaQProvisionDevice QueueRecord, string GeotabSerialNumber)> successfulProvisions,
            List<(DbGdaQProvisionDevice QueueRecord, string FailureReason)> failedProvisions,
            CancellationToken cancellationToken)
        {
            if (!successfulProvisions.Any() && !failedProvisions.Any())
            {
                return;
            }

            // Prepare entities for successful provisions.
            var provisionedDevices = new List<DbGdaProvisionedDevice>();
            var queueRecordsToDelete = new List<DbGdaQProvisionDevice>();

            foreach (var (queueRecord, serialNumber) in successfulProvisions)
            {
                var provisionedDevice = dbGdaQProvisionDeviceDbGdaProvisionedDeviceEntityMapper.CreateEntity(queueRecord, serialNumber);
                provisionedDevices.Add(provisionedDevice);

                queueRecord.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete;
                queueRecordsToDelete.Add(queueRecord);
            }

            // Prepare entities for failed provisions.
            var failedDevices = new List<DbGdaQProvisionDeviceFail>();

            foreach (var (queueRecord, failureReason) in failedProvisions)
            {
                var failedDevice = dbGdaQProvisionDeviceDbGdaQProvisionDeviceFailEntityMapper.CreateEntity(queueRecord, failureReason);
                failedDevices.Add(failedDevice);

                queueRecord.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete;
                queueRecordsToDelete.Add(queueRecord);
            }

            // Persist to database within a single transaction.
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                try
                {
                    // Insert successful provisions into ProvisionedDevices.
                    if (provisionedDevices.Count != 0)
                    {
                        await dbGdaProvisionedDeviceEntityPersister.PersistEntitiesToDatabaseAsync(
                            adapterContext, provisionedDevices, cancellationTokenSource, MyGeotabAPIAdapter.Logging.LogLevel.Info);
                    }

                    // Insert failed provisions into Q_ProvisionDevicesFail.
                    if (failedDevices.Count != 0)
                    {
                        await dbGdaQProvisionDeviceFailEntityPersister.PersistEntitiesToDatabaseAsync(
                            adapterContext, failedDevices, cancellationTokenSource, MyGeotabAPIAdapter.Logging.LogLevel.Info);
                    }

                    // Delete processed records from Q_ProvisionDevices.
                    if (queueRecordsToDelete.Count != 0)
                    {
                        await dbGdaQProvisionDeviceEntityPersister.PersistEntitiesToDatabaseAsync(
                            adapterContext, queueRecordsToDelete, cancellationTokenSource, MyGeotabAPIAdapter.Logging.LogLevel.Info);
                    }

                    await adapterUOW.CommitAsync();

                    logger.Debug($"Persisted batch: {provisionedDevices.Count} successful, {failedDevices.Count} failed, {queueRecordsToDelete.Count} deleted from queue.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The adapter is stopping: not a failure to log.
                    await adapterUOW.RollBackAsync();
                    throw;
                }
                catch (Exception ex)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), cancellationToken);
        }

        /// <summary>
        /// Handles waiting for prerequisite services and/or database maintenance if required prior to continuing.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        async Task PrepareForExecutionAsync(CancellationToken stoppingToken)
        {
            var prerequisiteServices = new List<DIGAdapterService>
            {
                // Add any prerequisite services here if needed.
            };
            await awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stoppingToken);
            await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(stoppingToken);
        }

        /// <summary>
        /// Processes a batch of <see cref="DbGdaQProvisionDevice"/> entities with per-device persistence. After each device is provisioned via MyAdmin, its result is immediately persisted to the database to prevent orphaned provisions if the adapter crashes mid-batch.
        /// <para>
        /// The batch stops early when MyAdmin may have provisioned a device without confirming it (<see cref="ProvisionDeviceResult.MayHaveBeenProvisioned"/>: no answer, an error that isn't MyAdmin's verdict on the request, or a failed result), when MyAdmin provisioned a device whose recording then failed, or after <see cref="ConsecutiveFailuresThatStopABatch"/> failed devices in a row, not counting MyAdmin's business rejections of a device. Each points at MyAdmin, something in front of or behind it, or the adapter database failing, so sending the rest of the batch would only fail it too, or provision devices nobody hears about. The device's failure is recorded as usual, the batch's unattempted records are released to the queue unchanged, and the returned <see cref="ProvisioningBatchProcessingResult"/> carries the pause before the next claim.
        /// </para>
        /// </summary>
        /// <param name="dbGdaQProvisionDevices">The batch of <see cref="DbGdaQProvisionDevice"/> entities to be processed.</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        async Task<BatchProcessingResult> ProcessBatchOfDevicesToBeProvisionedAsync(IEnumerable<DbGdaQProvisionDevice> dbGdaQProvisionDevices, CancellationToken cancellationToken)
        {
            var devices = dbGdaQProvisionDevices.ToList();
            int totalCount = devices.Count;
            int successCount = 0;
            int failureCount = 0;
            int consecutiveFailures = 0;
            // Devices whose record another claim took back before they were sent, which are left to that claim.
            int claimsLost = 0;
            string? stopReason = null;
            int deviceIndex;

            for (deviceIndex = 0; deviceIndex < devices.Count; deviceIndex++)
            {
                // A batch of quick provisionings can take an hour or more, and the service reaches its loop's maintenance wait
                // only after it, so it waits for maintenance before each device after the first. Nothing is written across
                // that wait, and the batch's claim is kept: a pause longer than the claim's stale threshold lets only another
                // instance take the unattempted records back, and the mark and the release are fenced to this claim. The wait
                // ends at a stop without saying so, so the stop is observed here.
                if (deviceIndex > 0)
                {
                    await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var dbGdaQProvisionDevice = devices[deviceIndex];
                ProvisionDeviceResult? result = null;

                // Whether the latest attempt for this device may have reached MyAdmin: set once the record is marked as sent
                // immediately before an attempt, and cleared when MyAdmin rejects the attempt before processing it, which also
                // clears the mark. The mark's time, as the database recorded it, is kept for the warnings below.
                var requestMayHaveBeenSent = false;
                DateTime? requestSentUtc = null;
                // Both writes run inside the provisioning call, which counts the service as paused for database maintenance
                // while maintenance is in progress, so each goes through the awaiter's write gate: it waits until maintenance
                // ends, and the service doesn't count as paused while the write runs. A stop during the gate's wait before the
                // mark is the stop before the mark is written: nothing is sent. The clear runs at a stop all the same, under
                // the grace token, as it did before the gate: without it, the record would move to the fail table once the
                // mark is stale, for a request MyAdmin never processed.
                var sendHooks = new ProvisioningSendHooks
                {
                    BeforeSendAsync = async stampCancellationToken =>
                    {
                        await awaiter.WriteDuringMyAdminCallAsync(async () =>
                        {
                            requestSentUtc = await StampProvisioningRequestSentAsync(dbGdaQProvisionDevice, stampCancellationToken);
                        }, stampCancellationToken);
                        requestMayHaveBeenSent = true;
                    },
                    AfterRejectedBeforeProcessingAsync = async () =>
                    {
                        requestMayHaveBeenSent = false;
                        await awaiter.WriteDuringMyAdminCallAsync(() => ClearProvisioningRequestSentAsync(dbGdaQProvisionDevice), cancellationToken, writeIfStopped: true);
                    }
                };

                // The result of a call that returned, kept so that a stop during the hold that follows the call can still record
                // it (see below).
                ProvisionDeviceResult? returnedResult = null;

                try
                {
                    // A stop ends the call's waits and any further attempt at once, so the next device is not attempted; a
                    // request already on the wire gets until the grace period ends, because MyAdmin may already be
                    // provisioning the device.
                    // A stop before the record is marked as sent means no request is sent: nothing to warn about then.
                    // The MyAdmin API helper retries the call for as long as MyAdmin keeps answering that it is rate limiting,
                    // or that the session has expired, or the connection can't be made, so the call runs through the awaiter,
                    // which counts the service as paused for database maintenance while maintenance is in progress during the
                    // call. Every write that follows the call (the result, a failure record, or the release of the claim) waits
                    // until maintenance ends if the service has counted as paused: after a failure too.
                    try
                    {
                        result = await awaiter.WaitForMyAdminCallAsync(async () =>
                        {
                            var provisioningResult = await myAdminAPIHelper.ProvisionDeviceToAccountAsync(
                                dbGdaQProvisionDevice,
                                adapterConfiguration.TimeoutSecondsForDIGTasks,
                                cancellationToken,
                                adapterStopTokens.Grace,
                                sendHooks);
                            returnedResult = provisioningResult;
                            if (provisioningResult.IsSuccess && awaiter.ServiceIsPausedForDatabaseMaintenance)
                            {
                                // Named now, so that the log holds the serial number should the adapter end before maintenance does.
                                logger.Info($"MyAdmin provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' (serial number '{provisioningResult.GeotabSerialNumber}') during database maintenance. It is recorded once maintenance ends.");
                            }
                            return provisioningResult;
                        }, cancellationToken, holdAfterFailure: true);
                    }
                    catch (OperationCanceledException) when (returnedResult != null)
                    {
                        // A stop while the service was held for maintenance after the call returned. The result is recorded
                        // within the stop's grace period below, during maintenance, as it was before the hold: otherwise a device
                        // MyAdmin has provisioned would not be recorded.
                        result = returnedResult;
                    }
                    catch (OperationCanceledException) when (adapterStopTokens.Grace.IsCancellationRequested && requestMayHaveBeenSent)
                    {
                        logger.Warn($"Provisioning of the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' was still in progress in MyAdmin when the stop's grace period ended, and was cancelled. MyAdmin may already have provisioned it. {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} Check MyAdmin for a device already provisioned for it.");
                        throw;
                    }

                    var successfulProvisions = new List<(DbGdaQProvisionDevice QueueRecord, string GeotabSerialNumber)>();
                    var failedProvisions = new List<(DbGdaQProvisionDevice QueueRecord, string FailureReason)>();

                    if (result.IsSuccess)
                    {
                        successCount++;
                        successfulProvisions.Add((dbGdaQProvisionDevice, result.GeotabSerialNumber));
                        consecutiveFailures = 0;
                        if (++consecutiveSuccessfulDevices >= ConsecutiveSuccessesThatResetThePause)
                        {
                            consecutiveStoppedBatches = 0;
                        }
                    }
                    else
                    {
                        failureCount++;
                        var failureReason = $"[Source: {result.ErrorSource}] {result.ErrorMessage}";
                        failedProvisions.Add((dbGdaQProvisionDevice, failureReason));
                        consecutiveSuccessfulDevices = 0;
                        if (!IsMyAdminBusinessRejectionOfTheDevice(result))
                        {
                            consecutiveFailures++;
                        }
                    }

                    // Persist this device's result immediately. The provisioning call returned, so a stop lets this write
                    // finish within the grace period: otherwise a device MyAdmin has provisioned would not be recorded.
                    try
                    {
                        await PersistDeviceProvisioningResultsAsync(successfulProvisions, failedProvisions, adapterStopTokens.Grace);
                    }
                    catch (OperationCanceledException) when (adapterStopTokens.Grace.IsCancellationRequested && result.IsSuccess)
                    {
                        logger.Warn($"MyAdmin provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' (serial number '{result.GeotabSerialNumber}'), but the stop's grace period ended before that could be recorded. {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} Record serial number '{result.GeotabSerialNumber}' for it in {digAdapterDatabaseObjectNames.DbGdaProvisionedDevicesTableName}.");
                        throw;
                    }
                    catch (OperationCanceledException) when (adapterStopTokens.Grace.IsCancellationRequested && result.MayHaveBeenProvisioned)
                    {
                        logger.Warn($"MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}', and the stop's grace period ended before that could be recorded. {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} Check MyAdmin for a device already provisioned for it. {result.ErrorMessage}");
                        throw;
                    }

                    stopReason = GetBatchStopReason(dbGdaQProvisionDevice, result.MayHaveBeenProvisioned, consecutiveFailures, $"[Source: {result.ErrorSource}] {result.ErrorMessage}");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The adapter is stopping: neither a failed provisioning nor an error. The device's queue record is kept.
                    throw;
                }
                catch (MyAdminProvisioningRequestNotSentException notSentException) when (notSentException.InnerException is ProvisioningClaimLostException)
                {
                    // The record was no longer held by this batch's claim when it was to be marked as sent: another claim took
                    // it back (another instance, once this claim was stale), and that claim now owns it. Nothing was sent for it
                    // and nothing is recorded or released for it. Each device is fenced on its own, so the batch goes on.
                    claimsLost++;
                }
                catch (MyAdminProvisioningRequestNotSentException notSentException)
                {
                    // The adapter database could not mark the record as sent, so the request was not sent: without the mark, a
                    // request that reached MyAdmin could be sent again by a later claim. An earlier attempt of this call may have
                    // marked the record and then been rejected before processing, so this device and every unattempted one are
                    // released, which clears the mark, as for a MyAdminConnectionException below (best effort). The database's
                    // failure is then re-thrown for the main loop to handle as any database failure: an
                    // AdapterDatabaseConnectionException goes to the state machine, anything else is Fatal. It comes before the
                    // catch for a failure after the transaction policy's retries were exhausted: that failure here says nothing
                    // was sent, not that a device may already be provisioned.
                    var notSentFailure = notSentException.InnerException ?? notSentException;
                    exceptionHelper.LogException(notSentFailure, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix}: the adapter database could not record that the provisioning request for ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' is about to be sent, so it was not sent");
                    await ReleaseClaimedRecordsAsync(devices.GetRange(deviceIndex, devices.Count - deviceIndex), cancellationToken, firstRecordMayBeMarkedAsSent: true);
                    ExceptionDispatchInfo.Throw(notSentFailure);
                }
                catch (MyAdminConnectionException)
                {
                    // The helper throws this only when it has no usable login (a MyAdminLoginFailedException, after a login
                    // gave up), or when MyAdmin answered that the session had expired and the login to renew it failed: either
                    // way, the request was not sent or MyAdmin rejected it before processing it. This device and every
                    // unattempted one are released to the queue, which also clears any mark that the record was sent, then the
                    // exception is re-thrown so the main loop's typed catch handler can set the appropriate state reason.
                    await ReleaseClaimedRecordsAsync(devices.GetRange(deviceIndex, devices.Count - deviceIndex), cancellationToken, firstRecordMayBeMarkedAsSent: true);
                    throw;
                }
                catch (Exception ex) when (DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(ex))
                {
                    // The adapter database couldn't record this device's result: its write kept timing out, or kept losing its connection, until the
                    // transaction policy stopped retrying. The device may already be provisioned in MyAdmin, so recording it as failed here would be wrong.
                    // Re-throw, so that the service stops. Its queue record stays, marked as sent, so it is not provisioned again: the claim procedure
                    // moves it to the fail table once it is stale. Name it, so that it can be checked in MyAdmin, and give the serial number MyAdmin
                    // gave the device, when it gave one: the log is the only place that holds it, and without it the device can only be found in
                    // MyAdmin by elimination.
                    var serialNumberToRecord = result != null && !string.IsNullOrEmpty(result.GeotabSerialNumber) && (result.IsSuccess || result.MayHaveBeenProvisioned)
                        ? result.IsSuccess
                            ? $" MyAdmin provisioned it, with serial number '{result.GeotabSerialNumber}'. Record serial number '{result.GeotabSerialNumber}' for it in {digAdapterDatabaseObjectNames.DbGdaProvisionedDevicesTableName}."
                            : $" MyAdmin created a device with serial number '{result.GeotabSerialNumber}' for it before the failure. Check MyAdmin for the device with serial number '{result.GeotabSerialNumber}'."
                        : "";
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix} while recording the result of provisioning device '{dbGdaQProvisionDevice.ThirdPartyId}'. The device may already be provisioned in MyAdmin.{serialNumberToRecord} {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} The service will stop.");
                    throw;
                }
                catch (Exception ex)
                {
                    failureCount++;
                    consecutiveSuccessfulDevices = 0;
                    // A failure result whose write failed was counted toward the run with the result.
                    if (result == null || result.IsSuccess)
                    {
                        consecutiveFailures++;
                    }
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix} while provisioning device '{dbGdaQProvisionDevice.ThirdPartyId}'");

                    // A failure result keeps its reason, whatever went wrong afterwards: one MyAdmin may already have
                    // provisioned, including MyAdmin's rejection of the promo code, keeps saying so. A device
                    // MyAdmin provisioned, whose recording failed, is one too: MyAdmin has billed it, and the adapter holds no
                    // record of it (or, when the ThirdPartyId already has one, of a second device for it).
                    var provisionedButNotRecorded = result?.IsSuccess == true;
                    var mayHaveBeenProvisioned = result?.MayHaveBeenProvisioned == true || provisionedButNotRecorded;
                    var failureReason = provisionedButNotRecorded
                        ? $"[Source: {ErrorSource.Middleware}] {ProvisionDeviceResult.MayHaveBeenProvisionedPhrase}: MyAdmin provisioned it, with serial number '{result!.GeotabSerialNumber}', and recording that in {digAdapterDatabaseObjectNames.DbGdaProvisionedDevicesTableName} failed: {ex.Message} Check MyAdmin for the device with serial number '{result.GeotabSerialNumber}' before queueing ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' again."
                        : result != null
                            ? $"[Source: {result.ErrorSource}] {result.ErrorMessage} Recording that result then failed: [Source: {ErrorSource.Middleware}] {ex.Message}"
                            : $"[Source: {ErrorSource.Middleware}] {ex.Message}";
                    var failedProvisions = new List<(DbGdaQProvisionDevice QueueRecord, string FailureReason)>
                    {
                        (dbGdaQProvisionDevice, failureReason)
                    };

                    // As for the result's own write: a device MyAdmin provisioned, or may have, is recorded within the stop's
                    // grace period.
                    var writeWithinGrace = result != null && (result.IsSuccess || result.MayHaveBeenProvisioned);
                    try
                    {
                        await PersistDeviceProvisioningResultsAsync(new List<(DbGdaQProvisionDevice, string)>(), failedProvisions, writeWithinGrace ? adapterStopTokens.Grace : cancellationToken);
                    }
                    catch (OperationCanceledException) when (writeWithinGrace && adapterStopTokens.Grace.IsCancellationRequested)
                    {
                        if (result!.IsSuccess)
                        {
                            logger.Warn($"MyAdmin provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' (serial number '{result.GeotabSerialNumber}'), but recording that failed and the stop's grace period ended before the failure could be recorded. {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} Record serial number '{result.GeotabSerialNumber}' for it in {digAdapterDatabaseObjectNames.DbGdaProvisionedDevicesTableName}.");
                        }
                        else
                        {
                            logger.Warn($"MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}', and the stop's grace period ended before that could be recorded. {DescribeRecordKeptAndMarkedAsSent(requestSentUtc)} Check MyAdmin for a device already provisioned for it. {result.ErrorMessage}");
                        }
                        throw;
                    }

                    stopReason = GetBatchStopReason(dbGdaQProvisionDevice, mayHaveBeenProvisioned, consecutiveFailures, failureReason, provisionedButNotRecorded ? result!.GeotabSerialNumber : null);
                }

                if (stopReason != null)
                {
                    break;
                }
            }

            if (claimsLost > 0)
            {
                logger.Warn($"{claimsLost} claimed devices were taken back by another claim before they were sent, and were left to it.");
            }

            if (stopReason == null)
            {
                return new BatchProcessingResult
                {
                    TotalCount = totalCount,
                    SuccessCount = successCount,
                    FailureCount = failureCount
                };
            }

            // The batch stopped: release its unattempted records unchanged, and pause before the next claim.
            consecutiveStoppedBatches++;
            var pause = GetStoppedBatchPause(consecutiveStoppedBatches);
            var unattemptedDevices = devices.GetRange(deviceIndex + 1, devices.Count - deviceIndex - 1);
            var released = await ReleaseClaimedRecordsAsync(unattemptedDevices, cancellationToken);
            var unattemptedDevicesNote = unattemptedDevices.Count == 0
                ? "No other claimed device was waiting."
                : released
                    ? $"The other {unattemptedDevices.Count} claimed devices were released and will be provisioned after the pause."
                    : $"The other {unattemptedDevices.Count} claimed devices could not all be released (see the warning above): any still claimed is claimed again once its claim is {StaleThresholdMinutes} minutes old.";
            logger.Warn($"Provisioning paused for {pause.TotalMinutes:0} min: {stopReason} {unattemptedDevicesNote}");

            return new ProvisioningBatchProcessingResult
            {
                TotalCount = deviceIndex + 1,
                SuccessCount = successCount,
                FailureCount = failureCount,
                Pause = pause
            };
        }

        /// <summary>
        /// Returns why a batch stops after the given device, or <c>null</c> if it carries on: MyAdmin provisioned the device and recording it failed, MyAdmin did not confirm whether it provisioned the device, or <see cref="ConsecutiveFailuresThatStopABatch"/> devices in a row have failed.
        /// </summary>
        /// <param name="unrecordedSerialNumber">The serial number of the device MyAdmin provisioned, when recording it failed; otherwise <c>null</c>.</param>
        string? GetBatchStopReason(DbGdaQProvisionDevice dbGdaQProvisionDevice, bool mayHaveBeenProvisioned, int consecutiveFailures, string? lastError, string? unrecordedSerialNumber = null)
        {
            if (unrecordedSerialNumber != null)
            {
                return $"MyAdmin provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' (serial number '{unrecordedSerialNumber}'), but recording it failed (see {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName}).";
            }
            if (mayHaveBeenProvisioned)
            {
                return $"MyAdmin did not confirm whether it provisioned the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' (see {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName}).";
            }
            if (consecutiveFailures >= ConsecutiveFailuresThatStopABatch)
            {
                return $"{consecutiveFailures} devices in a row failed to provision, the last one, with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}', with: {lastError} (see {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName}).";
            }
            return null;
        }

        /// <summary>
        /// Returns the pause before the next claim after <paramref name="consecutiveStoppedBatches"/> batches stopped in a row: 1, 2, 5, then 10 minutes.
        /// </summary>
        internal static TimeSpan GetStoppedBatchPause(int consecutiveStoppedBatches)
        {
            return StoppedBatchPauses[Math.Clamp(consecutiveStoppedBatches, 1, StoppedBatchPauses.Length) - 1];
        }

        /// <summary>
        /// Indicates whether a failure result is MyAdmin's verdict on the device itself (an invalid account, product or promo code, a duplicate, a missing permission): such a failure is the device's own and doesn't count toward stopping the batch. The helper reports every failure that isn't MyAdmin's verdict either with <see cref="ProvisionDeviceResult.MayHaveBeenProvisioned"/> set or by throwing, so a middleware failure without it is MyAdmin's verdict, which its type and message confirm (see <see cref="MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(string?)"/>). That includes MyAdmin's verdict on the promo code, whose error message says that MyAdmin may already have provisioned the device.
        /// </summary>
        static bool IsMyAdminBusinessRejectionOfTheDevice(ProvisionDeviceResult result)
        {
            return !result.IsSuccess
                && !result.MayHaveBeenProvisioned
                && result.ErrorSource == ErrorSource.Middleware
                && MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(result.ErrorMessage);
        }

        /// <summary>
        /// Indicates whether database maintenance is in progress, which the service waits for in <see cref="PrepareForExecutionAsync"/>.
        /// </summary>
        bool IsDatabaseMaintenanceInProgress()
        {
            return stateMachine.CurrentState == State.Waiting && stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseMaintenance);
        }

        /// <summary>
        /// Builds the SQL statement that releases claimed <see cref="DbGdaQProvisionDevice"/> records back to the queue unchanged, so that the next claim takes them at once, and returns the id of each record released.
        /// <para>
        /// As in the telemetry queues' release, the statement is fenced to the claim that took the records: it matches a row only while that row is still claimed with the <c>ProcessingStartTimeUtc</c> the claim stamped, so a row another instance has reclaimed meanwhile is left alone. The release costs a record no claim attempt. A record the claim took back after it had gone stale has used one more, and one that has thereby reached the ceiling is set just below it, so that the next claim's sweep doesn't move it to the fail table before it is ever attempted.
        /// </para>
        /// <para>
        /// The release also clears <c>ProvisioningRequestSentUtc</c>, the mark that a record's request may have reached MyAdmin (see <see cref="StampProvisioningRequestSentAsync"/>), so that the next claim takes the record as unsent. It must therefore only ever be used for records whose request MyAdmin provably did not process: the unattempted records of a batch, a device whose request was not sent, or one MyAdmin rejected before processing it.
        /// </para>
        /// </summary>
        /// <returns>The SQL statement formatted for the current database provider.</returns>
        string BuildSqlToReleaseClaimedRecords()
        {
            var tableName = digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName;
            return adapterContext.ProviderType switch
            {
                // The identifier list is matched with = ANY on PostgreSQL and IN on SQL Server, as in the telemetry
                // queues' release: Npgsql takes the list as one array parameter, which IN can't use.
                ConnectionInfo.DataAccessProviderType.PostgreSQL =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "npgsqlconnection")}
                       SET ""ProcessingStatus"" = 0,
                           ""ProcessingStartTimeUtc"" = NULL,
                           ""RetryCount"" = CASE WHEN ""RetryCount"" > @MaxClaimAttempts - 1 THEN @MaxClaimAttempts - 1 ELSE ""RetryCount"" END,
                           ""ProvisioningRequestSentUtc"" = NULL
                       WHERE ""id"" = ANY(@Ids)
                         AND ""ProcessingStatus"" = 1
                         AND ""ProcessingStartTimeUtc"" = @ClaimedAtUtc
                       RETURNING ""id"";",
                ConnectionInfo.DataAccessProviderType.SQLServer =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "sqlconnection")}
                       SET [ProcessingStatus] = 0,
                           [ProcessingStartTimeUtc] = NULL,
                           [RetryCount] = CASE WHEN [RetryCount] > @MaxClaimAttempts - 1 THEN @MaxClaimAttempts - 1 ELSE [RetryCount] END,
                           [ProvisioningRequestSentUtc] = NULL
                       OUTPUT inserted.[id]
                       WHERE [id] IN @Ids
                         AND [ProcessingStatus] = 1
                         AND [ProcessingStartTimeUtc] = @ClaimedAtUtc;",
                _ => throw new NotSupportedException($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };
        }

        /// <summary>
        /// Builds the SQL statement that marks a claimed <see cref="DbGdaQProvisionDevice"/> record as sent, with the database's own UTC time, and returns that time. It is fenced to the claim that took the record, as the release is: it matches the row only while it is still claimed with the <c>ProcessingStartTimeUtc</c> the claim stamped, so it matches nothing once another claim has taken the row back.
        /// <para>
        /// The time is the database's, because the claim procedure computes its stale threshold on the database's clock: the application's clock, which may be skewed, can't make a mark look older than it is. On SQL Server it is GETUTCDATE(), the function the claim stamps <c>ProcessingStartTimeUtc</c> with, so that a mark, rounded as the claim's time is, never sorts before its claim.
        /// </para>
        /// </summary>
        /// <returns>The SQL statement formatted for the current database provider.</returns>
        string BuildSqlToStampProvisioningRequestSent()
        {
            var tableName = digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName;
            return adapterContext.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.PostgreSQL =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "npgsqlconnection")}
                       SET ""ProvisioningRequestSentUtc"" = (now() AT TIME ZONE 'UTC')
                       WHERE ""id"" = @Id
                         AND ""ProcessingStatus"" = 1
                         AND ""ProcessingStartTimeUtc"" = @ClaimedAtUtc
                       RETURNING ""ProvisioningRequestSentUtc"";",
                ConnectionInfo.DataAccessProviderType.SQLServer =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "sqlconnection")}
                       SET [ProvisioningRequestSentUtc] = GETUTCDATE()
                       OUTPUT inserted.[ProvisioningRequestSentUtc]
                       WHERE [id] = @Id
                         AND [ProcessingStatus] = 1
                         AND [ProcessingStartTimeUtc] = @ClaimedAtUtc;",
                _ => throw new NotSupportedException($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };
        }

        /// <summary>
        /// Builds the SQL statement that clears the mark that a claimed <see cref="DbGdaQProvisionDevice"/> record was sent, fenced to the claim as <see cref="BuildSqlToStampProvisioningRequestSent"/> is, and returns the id of the record cleared.
        /// </summary>
        /// <returns>The SQL statement formatted for the current database provider.</returns>
        string BuildSqlToClearProvisioningRequestSent()
        {
            var tableName = digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName;
            return adapterContext.ProviderType switch
            {
                ConnectionInfo.DataAccessProviderType.PostgreSQL =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "npgsqlconnection")}
                       SET ""ProvisioningRequestSentUtc"" = NULL
                       WHERE ""id"" = @Id
                         AND ""ProcessingStatus"" = 1
                         AND ""ProcessingStartTimeUtc"" = @ClaimedAtUtc
                       RETURNING ""id"";",
                ConnectionInfo.DataAccessProviderType.SQLServer =>
                    $@"UPDATE {SqlMapperExtensions.FormatTableNameForSql(tableName, "sqlconnection")}
                       SET [ProvisioningRequestSentUtc] = NULL
                       OUTPUT inserted.[id]
                       WHERE [id] = @Id
                         AND [ProcessingStatus] = 1
                         AND [ProcessingStartTimeUtc] = @ClaimedAtUtc;",
                _ => throw new NotSupportedException($"The provider type '{adapterContext.ProviderType}' is not supported.")
            };
        }

        /// <summary>
        /// Returns a claim's <c>ProcessingStartTimeUtc</c> as the release and the mark's statements pass it. Typed explicitly, as in the telemetry queues' release: SqlClient would otherwise send a DateTime as datetime, which can differ from the datetime2 value the claim stored, and Npgsql would send a DateTime whose Kind is Utc as timestamptz.
        /// </summary>
        static DateTime? ClaimedAtParameterValue(DateTime? processingStartTimeUtc)
        {
            return processingStartTimeUtc.HasValue
                ? DateTime.SpecifyKind(processingStartTimeUtc.Value, DateTimeKind.Unspecified)
                : (DateTime?)null;
        }

        /// <summary>
        /// Marks a claimed <see cref="DbGdaQProvisionDevice"/> record as sent (see <see cref="BuildSqlToStampProvisioningRequestSent"/>), in a write of its own that is committed before it returns. The service runs it immediately before each provisioning attempt that may reach MyAdmin (see <see cref="ProvisioningSendHooks.BeforeSendAsync"/>). While a record carries the mark, no claim takes it: once the mark is <see cref="StaleThresholdMinutes"/> minutes old, the claim procedure moves the record to the fail table instead, because MyAdmin may already have provisioned, and billed, the device.
        /// </summary>
        /// <param name="record">The claimed record.</param>
        /// <param name="cancellationToken">The stop token: a stop before the mark is written cancels it, and nothing is sent.</param>
        /// <returns>The mark's time, as the database recorded it (UTC).</returns>
        /// <exception cref="ProvisioningClaimLostException">The record is no longer held by the claim that took it.</exception>
        async Task<DateTime> StampProvisioningRequestSentAsync(DbGdaQProvisionDevice record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sql = BuildSqlToStampProvisioningRequestSent();
            var claimedAtUtc = ClaimedAtParameterValue(record.ProcessingStartTimeUtc);

            var stamps = await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                try
                {
                    var repo = new BaseRepository<ProvisioningRequestSentStamp>(adapterContext);
                    var parameters = new DynamicParameters();
                    parameters.Add("Id", record.id);
                    parameters.Add("ClaimedAtUtc", claimedAtUtc, DbType.DateTime2);
                    var stamped = (await repo.QueryAsync(sql, parameters, cancellationTokenSource)).ToList();
                    await adapterUOW.CommitAsync();
                    return stamped;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The adapter is stopping: not a failure to log.
                    await adapterUOW.RollBackAsync();
                    throw;
                }
                catch (Exception ex)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), cancellationToken);

            if (stamps.Count == 0)
            {
                throw new ProvisioningClaimLostException($"The record for the device with ThirdPartyId '{record.ThirdPartyId}' in {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} is no longer held by the claim that took it at {record.ProcessingStartTimeUtc:yyyy-MM-dd HH:mm:ss.fffffff} UTC.");
            }
            return stamps[0].ProvisioningRequestSentUtc;
        }

        /// <summary>
        /// Clears the mark that a claimed <see cref="DbGdaQProvisionDevice"/> record was sent (see <see cref="BuildSqlToClearProvisioningRequestSent"/>), after MyAdmin rejected the attempt before processing it (see <see cref="ProvisioningSendHooks.AfterRejectedBeforeProcessingAsync"/>), so that a record whose latest attempt sent nothing is taken by the next claim as unsent. It runs under the stop's grace token, so that a stop that arrives in the retry wait that follows doesn't stop it. A failure is logged at Warn and not thrown: the mark stays, and the record moves to the fail table once the mark is stale, a false alarm in the safe direction.
        /// </summary>
        /// <param name="record">The claimed record.</param>
        async Task ClearProvisioningRequestSentAsync(DbGdaQProvisionDevice record)
        {
            var cancellationToken = adapterStopTokens.Grace;
            try
            {
                var sql = BuildSqlToClearProvisioningRequestSent();
                var claimedAtUtc = ClaimedAtParameterValue(record.ProcessingStartTimeUtc);

                await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                {
                    using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                    using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    try
                    {
                        var repo = new BaseRepository<DbGdaQProvisionDevice>(adapterContext);
                        var parameters = new DynamicParameters();
                        parameters.Add("Id", record.id);
                        parameters.Add("ClaimedAtUtc", claimedAtUtc, DbType.DateTime2);
                        await repo.QueryAsync(sql, parameters, cancellationTokenSource);
                        await adapterUOW.CommitAsync();
                    }
                    catch (Exception)
                    {
                        await adapterUOW.RollBackAsync();
                        throw;
                    }
                }, new Context(), cancellationToken);
            }
            catch (Exception ex)
            {
                logger.Warn($"MyAdmin rejected the provisioning request for the device with ThirdPartyId '{record.ThirdPartyId}' before processing it, but the mark that the request was sent could not be cleared: {ex.Message} Unless a later attempt is answered, its queue record moves to {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName} once {StaleThresholdMinutes} minutes have passed since that mark, although MyAdmin did not provision the device for that request.");
            }
        }

        /// <summary>
        /// Describes, for a warning, what becomes of a device's queue record that is kept marked as sent after a request that may have reached MyAdmin.
        /// </summary>
        /// <param name="requestSentUtc">The mark's time, as the database recorded it, if known.</param>
        string DescribeRecordKeptAndMarkedAsSent(DateTime? requestSentUtc)
        {
            var sentAt = requestSentUtc.HasValue ? $" ({requestSentUtc.Value:yyyy-MM-dd HH:mm:ss} UTC)" : string.Empty;
            return $"Its queue record is kept and marked as sent, so it is not provisioned again: the first claim once {StaleThresholdMinutes} minutes have passed since the request was sent{sentAt} moves it to {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName}.";
        }

        /// <summary>
        /// Releases claimed <see cref="DbGdaQProvisionDevice"/> records back to the queue unchanged (see <see cref="BuildSqlToReleaseClaimedRecords"/>). A failure is logged at Warn and not thrown: a record left claimed is claimed again once its claim is <see cref="StaleThresholdMinutes"/> minutes old, as before, unless it is marked as sent, when it moves to the fail table instead. A stop's cancellation is thrown.
        /// </summary>
        /// <param name="claimedRecords">The records to release.</param>
        /// <param name="cancellationToken"></param>
        /// <param name="firstRecordMayBeMarkedAsSent">Whether the first record, the device being provisioned, may be marked as sent; the others never are.</param>
        /// <returns><c>true</c> if every record was released; otherwise, <c>false</c>.</returns>
        async Task<bool> ReleaseClaimedRecordsAsync(List<DbGdaQProvisionDevice> claimedRecords, CancellationToken cancellationToken, bool firstRecordMayBeMarkedAsSent = false)
        {
            if (claimedRecords.Count == 0)
            {
                return true;
            }

            var releasedCount = 0;
            try
            {
                var sql = BuildSqlToReleaseClaimedRecords();

                // One claim stamps one ProcessingStartTimeUtc on every row it takes, so this is one group in practice.
                foreach (var claimGroup in claimedRecords.GroupBy(record => record.ProcessingStartTimeUtc))
                {
                    // Typed explicitly, as in the telemetry queues' release: SqlClient would otherwise send a DateTime as
                    // datetime, which can differ from the datetime2 value the claim stored, and Npgsql would send a DateTime
                    // whose Kind is Utc as timestamptz.
                    var claimedAtUtc = claimGroup.Key.HasValue
                        ? DateTime.SpecifyKind(claimGroup.Key.Value, DateTimeKind.Unspecified)
                        : (DateTime?)null;

                    foreach (var idChunk in claimGroup.Select(record => record.id).Chunk(ReleaseClaimedRecordsChunkSize))
                    {
                        var releasedIds = await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                        {
                            using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                            try
                            {
                                var repo = new BaseRepository<DbGdaQProvisionDevice>(adapterContext);
                                var parameters = new DynamicParameters();
                                parameters.Add("Ids", idChunk);
                                parameters.Add("ClaimedAtUtc", claimedAtUtc, DbType.DateTime2);
                                parameters.Add("MaxClaimAttempts", adapterConfiguration.DeviceProvisioningServiceMaxClaimAttempts, DbType.Int32);
                                var released = (await repo.QueryAsync(sql, parameters, cancellationTokenSource)).ToList();
                                await adapterUOW.CommitAsync();
                                return released;
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                // The adapter is stopping: not a failure to log.
                                await adapterUOW.RollBackAsync();
                                throw;
                            }
                            catch (Exception ex)
                            {
                                exceptionHelper.LogException(ex, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                                await adapterUOW.RollBackAsync();
                                throw;
                            }
                        }, new Context(), cancellationToken);
                        releasedCount += releasedIds.Count;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var markedAsSentNote = firstRecordMayBeMarkedAsSent
                    ? $" If the record for the device with ThirdPartyId '{claimedRecords[0].ThirdPartyId}' is still marked as sent, it moves to {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceFailTableName} instead, once {StaleThresholdMinutes} minutes have passed since that mark, although its request was not processed by MyAdmin."
                    : string.Empty;
                logger.Warn($"{claimedRecords.Count - releasedCount} of the {claimedRecords.Count} claimed records in {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} could not be released back to the queue: {ex.Message} Each one still claimed is claimed again once its claim is {StaleThresholdMinutes} minutes old.{markedAsSentNote}");
                return false;
            }

            if (releasedCount < claimedRecords.Count)
            {
                logger.Warn($"Only {releasedCount} of the {claimedRecords.Count} claimed records in {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName} were released back to the queue: the others were no longer held by this claim (another instance may have reclaimed them).");
                return false;
            }

            logger.Debug($"Released {releasedCount} claimed record(s) back to {digAdapterDatabaseObjectNames.DbGdaQProvisionDeviceTableName}.");
            return true;
        }

        /// <summary>
        /// The result of a batch that stopped early (see <see cref="ProcessBatchOfDevicesToBeProvisionedAsync"/>): the pause before the next claim.
        /// </summary>
        sealed class ProvisioningBatchProcessingResult : BatchProcessingResult
        {
            /// <summary>
            /// The pause before the next claim.
            /// </summary>
            public required TimeSpan Pause { get; init; }
        }

        /// <summary>
        /// The shape of the row returned by the statement that marks a record as sent (see <see cref="BuildSqlToStampProvisioningRequestSent"/>).
        /// </summary>
        sealed class ProvisioningRequestSentStamp
        {
            public DateTime ProvisioningRequestSentUtc { get; set; }
        }

        /// <summary>
        /// Raised when a record is to be marked as sent but is no longer held by the claim that took it: another claim took it back, and owns it now (see <see cref="StampProvisioningRequestSentAsync"/>). Nothing is sent for it.
        /// </summary>
        sealed class ProvisioningClaimLostException : Exception
        {
            public ProvisioningClaimLostException(string message)
                : base(message)
            {
            }
        }

        /// <summary>
        /// Starts the current <see cref="DeviceProvisioningService"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbGdaOServiceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbGdaOServiceTrackings, DIGAdapterService.DeviceProvisioningService, adapterConfiguration.DisableMachineNameValidation);
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, DIGAdapterService.DeviceProvisioningService, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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

            // Register this service with the StateMachine.
            stateMachine.RegisterService(nameof(DeviceProvisioningService), adapterConfiguration.EnableDeviceProvisioningService);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableDeviceProvisioningService)
            {
                logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
                await base.StartAsync(cancellationToken);
            }
            else
            {
                logger.Warn($"******** WARNING - SERVICE DISABLED: The {CurrentClassName} service has not been enabled and will NOT be started. Nothing else reads gda.Q_ProvisionDevices, so any provisioning request written to that queue will stay there unprocessed and no device will be provisioned.");
            }
        }

        /// <summary>
        /// Stops the current <see cref="DeviceProvisioningService"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(DeviceProvisioningService), false);
            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Updates the <see cref="DbGdaOServiceTracking"/> record associated with the <see cref="DeviceProvisioningService"/> service to show that the service is running.
        /// </summary>
        /// <param name="cancellationToken">Ends the write, its retries, and the read of the service tracking record that precedes it.</param>
        /// <returns></returns>
        async Task UpdateServiceTrackingRecordAsync(CancellationToken cancellationToken)
        {
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                try
                {
                    await serviceTracker.UpdateDbOServiceTrackingRecordAsync(
                        adapterContext, DIGAdapterService.DeviceProvisioningService, DateTime.UtcNow, cancellationToken: cancellationToken);
                    await adapterUOW.CommitAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The adapter is stopping: not a failure to log.
                    await adapterUOW.RollBackAsync();
                    throw;
                }
                catch (Exception ex)
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), cancellationToken);
        }
    }
}