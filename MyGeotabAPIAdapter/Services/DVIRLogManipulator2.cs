using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityMappers;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Models;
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
    /// A <see cref="BackgroundService"/> that propagates <see cref="DVIRLog"/> changes from tables in the adapter database to the associated MyGeotab database. 
    /// </summary>
    class DVIRLogManipulator2 : BackgroundService
    {
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment;
        readonly IBackgroundServiceAwaiter<DVIRLogManipulator2> awaiter;
        readonly IDbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper dbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper;
        readonly IBaseRepository<DbUpdDVIRDefectUpdate2> dbUpdDVIRDefectUpdate2Repo;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericEntityPersister<DbFailDVIRDefectUpdateFailure2> dbFailDVIRDefectUpdateFailure2EntityPersister;
        readonly IGenericEntityPersister<DbUpdDVIRDefectUpdate2> dbUpdDVIRDefectUpdate2EntityPersister;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IServiceTracker<DbOServiceTracking2> serviceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext;

        const int DVIRDefectUpdateBatchSize = 5000;
        const int ExecutionThrottleEngagingRecordCount = 1;
        const int TimeoutSecondsForMyGeotabSetCalls = 30;

        // The service's wait before its next batch after a write to MyGeotab fails because MyGeotab can't be reached: the first wait, and the longest (see GetMyGeotabWriteBackOff).
        const int MyGeotabWriteBackOffInitialSeconds = 30;
        const int MyGeotabWriteBackOffMaximumSeconds = 600;

        // The number of writes to MyGeotab in a row that failed because MyGeotab could not be reached. A successful write resets it.
        int consecutiveMyGeotabWriteConnectivityFailures;

        // What happens on the next run to an update applied in MyGeotab whose record is kept, as the messages that name such an update say.
        const string NextRunConsequence = "On the next run, an update that only adds a remark adds it again; an update that sets a repair status, with or without a remark, changes nothing in MyGeotab and is recorded in fail_DVIRDefectUpdateFailures2 because the repair status is already set.";

        /// <summary>
        /// Initializes a new instance of the <see cref="DVIRLogManipulator2"/> class.
        /// </summary>
        public DVIRLogManipulator2(IAdapterConfiguration adapterConfiguration, IAdapterEnvironment<DbOServiceTracking2> adapterEnvironment, IBackgroundServiceAwaiter<DVIRLogManipulator2> awaiter, IDbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper dbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbFailDVIRDefectUpdateFailure2> dbFailDVIRDefectUpdateFailure2EntityPersister, IGenericEntityPersister<DbUpdDVIRDefectUpdate2> dbUpdDVIRDefectUpdate2EntityPersister, IMyGeotabAPIHelper myGeotabAPIHelper, IServiceTracker<DbOServiceTracking2> serviceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> adapterContext, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.adapterEnvironment = adapterEnvironment;
            this.awaiter = awaiter;
            this.dbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper = dbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper;
            this.exceptionHelper = exceptionHelper;
            this.dbFailDVIRDefectUpdateFailure2EntityPersister = dbFailDVIRDefectUpdateFailure2EntityPersister;
            this.dbUpdDVIRDefectUpdate2EntityPersister = dbUpdDVIRDefectUpdate2EntityPersister;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.serviceTracker = serviceTracker;
            this.stateMachine = stateMachine;

            this.adapterContext = adapterContext;
            logger.Debug($"{nameof(AdapterDatabaseUnitOfWorkContext)} [Id: {adapterContext.Id}] associated with {CurrentClassName}.");

            dbUpdDVIRDefectUpdate2Repo = new BaseRepository<DbUpdDVIRDefectUpdate2>(adapterContext);

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <summary>
        /// Adds a <see cref="DefectRemark"/> to the <paramref name="dvirDefect"/> using properties of the <paramref name="dbUpdDVIRDefectUpdate2"/>.
        /// </summary>
        /// <param name="dvirDefect">The <see cref="DVIRDefect"/> to which a <see cref="DefectRemark"/> is to be added.</param>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> from which to obtain the property values for the <see cref="DefectRemark"/> that is to be added to the <paramref name="dvirDefect"/>.</param>
        /// <returns></returns>
        bool AddDefectRemark(DVIRDefect dvirDefect, DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2)
        {
            // Check whether the DbUpdDVIRDefectUpdate2 includes a remark to be added.
            if (dbUpdDVIRDefectUpdate2.Remark == null && dbUpdDVIRDefectUpdate2.RemarkDateTimeUtc == null && dbUpdDVIRDefectUpdate2.RemarkUserId == null)
            {
                // No remark to add.
                return false;
            }

            // Ensure all remark-related properties have values.
            if (dbUpdDVIRDefectUpdate2.Remark == null || dbUpdDVIRDefectUpdate2.RemarkDateTimeUtc == null || dbUpdDVIRDefectUpdate2.RemarkUserId == null)
            {
                throw new ArgumentException($"Cannot add DefectRemark to DVIRDefect because one or more DefectRemark-related properties (Remark, RemarkDateTimeUtc, or RemarkUserId) of the DbUpdDVIRDefectUpdate2 object are null.");
            }

            // Add the remark.
            DefectRemark defectRemark = new()
            {
                User = new User { Id = Id.Create((long)dbUpdDVIRDefectUpdate2.RemarkUserId) },
                DateTime = dbUpdDVIRDefectUpdate2.RemarkDateTimeUtc,
                Remark = dbUpdDVIRDefectUpdate2.Remark
            };
            if (dvirDefect.DefectRemarks == null)
            {
                dvirDefect.DefectRemarks = new List<DefectRemark>();
            }
            dvirDefect.DefectRemarks.Add(defectRemark);
            return true;
        }

        /// <summary>
        /// Applies updates to a <see cref="DVIRDefect"/> using properties of a <see cref="DbUpdDVIRDefectUpdate2"/>.
        /// </summary>
        /// <param name="dvirDefect">The <see cref="DVIRDefect"/> to be updated.</param>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> to use to update the <paramref name="dvirDefect"/>.</param>
        /// <returns></returns>
        bool ApplyUpdatesToDVIRDefect(DVIRDefect dvirDefect, DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2)
        {
            bool defectRemarkAdded = AddDefectRemark(dvirDefect, dbUpdDVIRDefectUpdate2);
            bool repairStatusUpdated = UpdateDVIRDefectRepairStatus(dvirDefect, dbUpdDVIRDefectUpdate2);

            return defectRemarkAdded || repairStatusUpdated;
        }

        /// <summary>
        /// Deletes the record associated with the <paramref name="dbUpdDVIRDefectUpdate2"/> from the adapter database.
        /// <para>
        /// Called only once MyGeotab has accepted the update, so the delete records work already done in MyGeotab: a stop must not leave the record queued, to be applied a second time on the next run. The delete's retries and its command therefore run under the adapter's grace token (<see cref="IAdapterStopTokens.Grace"/>), not the stop token, and get until the grace period after the stop ends to finish. A delete that can't finish by then is rolled back and the record stays queued (see <see cref="ProcessSingleDbUpdDVIRDefectUpdate2Async"/>, which names it in a warning).
        /// </para>
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> to be deleted from the adapter database.</param>
        /// <param name="stopToken">The service's stop token: only so that a cancellation at the stop or at the end of the grace period is not logged as an error.</param>
        /// <returns></returns>
        async Task DeleteProcessedDbUpdDVIRDefectUpdate2Async(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2, CancellationToken stopToken)
        {
            dbUpdDVIRDefectUpdate2.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete;

            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(adapterStopTokens.Grace);

                try
                {
                    await dbUpdDVIRDefectUpdate2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, new List<DbUpdDVIRDefectUpdate2> { dbUpdDVIRDefectUpdate2 }, cancellationTokenSource, Logging.LogLevel.Info);
                    await adapterUOW.CommitAsync();
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStopOrGraceEnd(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), adapterStopTokens.Grace);
        }

        /// <summary>
        /// Describes <paramref name="exception"/> for a log message, as its type and message, without the message's final period, which the log message supplies.
        /// </summary>
        /// <param name="exception">The <see cref="Exception"/> to describe.</param>
        /// <returns></returns>
        static string DescribeReason(Exception exception)
        {
            var message = exception.Message.EndsWith('.') ? exception.Message[..^1] : exception.Message;
            return $"{exception.GetType().Name}: {message}";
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
            // the retry policies only: the database commands keep the service's own token, as before, and a command already
            // running is left to finish. The one write that records an update MyGeotab already accepted gets the grace token.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;

            var delayTimeSpan = TimeSpan.FromSeconds(adapterConfiguration.DVIRLogManipulatorIntervalSeconds);

            while (!stopToken.IsCancellationRequested)
            {
                await PrepareForExecutionAsync(stopToken);

                // The awaiter's waits return at a stop without throwing: start no iteration after one.
                stopToken.ThrowIfCancellationRequested();

                try
                {
                    BatchProcessingResult result;
                    try
                    {
                        result = await ExecuteIterationBusinessLogicAsync(stoppingToken, stopToken);
                    }
                    catch (MyGeotabWriteConnectivityException)
                    {
                        // A write to MyGeotab failed because MyGeotab could not be reached, and its update stays queued (see ProcessDbUpdDVIRDefectUpdate2BatchAsync).
                        // Wait before trying again, this service only. The exception does not go to the state machine: this service makes the adapter's only
                        // writes to MyGeotab, and the adapter finds MyGeotab back with a read, so every service would be paused, only to resume before this
                        // service's next write, which could fail the same way. A stop ends the wait, as it ends the wait below.
                        await awaiter.WaitForConfiguredIntervalAsync(GetMyGeotabWriteBackOff(), DelayIntervalType.Wait, stopToken);
                        continue;
                    }

                    if (result.ShouldThrottle(ExecutionThrottleEngagingRecordCount))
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
                catch (MyGeotabConnectionException myGeotabConnectionException)
                {
                    HandleMyGeotabConnectionException(myGeotabConnectionException);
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
        /// <param name="stoppingToken">The service's own stopping token, which the database commands keep.</param>
        /// <param name="stopToken">The service's stop token: it ends the retries and the batch when the adapter stops.</param>
        /// <returns></returns>
        async Task<BatchProcessingResult> ExecuteIterationBusinessLogicAsync(CancellationToken stoppingToken, CancellationToken stopToken)
        {
            MethodBase methodBase = MethodBase.GetCurrentMethod();
            logger.Trace($"Started iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

            // Retrieve a batch of DbUpdDVIRDefectUpdate2 entities from the database.
            var dbUpdDVIRDefectUpdate2s = await GetDbUpdDVIRDefectUpdate2BatchAsync(stoppingToken, stopToken);

            if (!dbUpdDVIRDefectUpdate2s.Any())
            {
                logger.Debug($"No records retrieved from upd_DVIRDefectUpdates2 table.");
                return new BatchProcessingResult {
                    TotalCount = 0,
                    SuccessCount = 0,
                    FailureCount = 0
                };
            }

            logger.Info($"Retrieved {dbUpdDVIRDefectUpdate2s.Count()} records from upd_DVIRDefectUpdates2 table. Processing...");

            // Process the batch of DbUpdDVIRDefectUpdate2 entities.
            var result = await ProcessDbUpdDVIRDefectUpdate2BatchAsync(dbUpdDVIRDefectUpdate2s, stoppingToken, stopToken);

            // Update DbOServiceTracking2:
            await UpdateServiceTrackingRecordAsync(stopToken);

            if (result.FailureCount > 0)
            {
                // Use WARN log level so that anyone monitoring the log will also see the exceptions.
                logger.Warn($"Of the {result.TotalCount} records from the upd_DVIRDefectUpdates2 table, {result.SuccessCount} were successfully processed and {result.FailureCount} failed. Copies of any failed records have been inserted into the fail_DVIRDefectUpdateFailures2 table for reference.");
            }
            else
            {
                logger.Info($"Of the {result.TotalCount} records from the upd_DVIRDefectUpdates2 table, {result.SuccessCount} were successfully processed and {result.FailureCount} failed. Copies of any failed records have been inserted into the fail_DVIRDefectUpdateFailures2 table for reference.");
            }

            logger.Trace($"Completed iteration of {methodBase.ReflectedType.Name}.{methodBase.Name}");

            return result;
        }

        /// <summary>
        /// Retrieves a batch of <see cref="DbUpdDVIRDefectUpdate2"/> records from the adapter database.
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <param name="stopToken">The service's stop token: it ends the read's retries when the adapter stops. The read keeps <paramref name="cancellationToken"/>.</param>
        /// <returns></returns>
        async Task<IEnumerable<DbUpdDVIRDefectUpdate2>> GetDbUpdDVIRDefectUpdate2BatchAsync(CancellationToken cancellationToken, CancellationToken stopToken)

        {
            return await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                return await dbUpdDVIRDefectUpdate2Repo.GetAllAsync(cancellationTokenSource, DVIRDefectUpdateBatchSize);
            }, new Context(), stopToken);
        }

        /// <summary>
        /// Gets the <see cref="DVIRLog"/> and <see cref="DVIRDefect"/> associated with the <paramref name="dbUpdDVIRDefectUpdate2"/> from the MyGeotab database.
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> that identifies the <see cref="DVIRLog"/> and <see cref="DVIRDefect"/> to retrieve from the MyGeotab database.</param>
        /// <param name="stopToken">The service's stop token: it ends the read, its retries and the waits between them when the adapter stops.</param>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException"></exception>
        async Task<(DVIRLog dvirLog, DVIRDefect dvirDefect)> GetDVIRLogAndDVIRDefectAsync(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2, CancellationToken stopToken)
        {
            // Query the MyGeotab database for the target DVIRLog.
            var dvirLogResults = await myGeotabAPIHelper.GetAsync<DVIRLog>(new DVIRLogSearch { Id = Id.Create((Guid)dbUpdDVIRDefectUpdate2.DVIRLogId) }, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, stopToken);

            if (!dvirLogResults.Any())
            {
                throw new InvalidOperationException(
                    $"No DVIRLog with Id '{dbUpdDVIRDefectUpdate2.DVIRLogId}' exists in the MyGeotab database.");
            }

            // Get the DVIRLog and DVIRDefect from the results retrieved from the MyGeotab database.
            var dvirLog = dvirLogResults.First();
            var dvirDefect = dvirLog.DVIRDefects?
                .FirstOrDefault(dvirDefect => dvirDefect.Id == Id.Create((Guid)dbUpdDVIRDefectUpdate2.DVIRDefectId));

            if (dvirDefect == null)
            {
                throw new InvalidOperationException(
                    $"No DVIRDefect with Id '{dbUpdDVIRDefectUpdate2.DVIRDefectId}' is associated with DVIRLog '{dbUpdDVIRDefectUpdate2.DVIRLogId}' in the MyGeotab database.");
            }

            return (dvirLog, dvirDefect);
        }

        /// <summary>
        /// Gets the service's wait before its next batch after a write to MyGeotab failed because MyGeotab could not be reached: 30 seconds after the first such failure, doubled after each further one in a row, up to 10 minutes, and never shorter than the service's configured interval. A successful write starts it again from 30 seconds.
        /// </summary>
        /// <returns></returns>
        TimeSpan GetMyGeotabWriteBackOff()
        {
            // Doubled at most five times (30 seconds doubled five times is past the maximum), so that a long run of failures can't overflow it.
            var doublings = Math.Min(Math.Max(consecutiveMyGeotabWriteConnectivityFailures - 1, 0), 5);
            var backOffSeconds = Math.Min(MyGeotabWriteBackOffInitialSeconds << doublings, MyGeotabWriteBackOffMaximumSeconds);
            return TimeSpan.FromSeconds(Math.Max(backOffSeconds, adapterConfiguration.DVIRLogManipulatorIntervalSeconds));
        }

        void HandleAdapterDatabaseConnectionException(AdapterDatabaseConnectionException ex)
        {
            exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
            stateMachine.HandleException(ex, NLogLogLevelName.Error);
        }

        /// <summary>
        /// Creates a new <see cref="DbFailDVIRDefectUpdateFailure2"/> using information from the <paramref name="exception"/>. Then inserts the DbFailDVIRDefectUpdateFailure2 record and deletes the record associated with the <paramref name="dbUpdDVIRDefectUpdate2"/> from the adapter database.
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> that failed and is to be deleted (and replaced with a <see cref="DbFailDVIRDefectUpdateFailure2"/>).</param>
        /// <param name="exception">The <see cref="Exception"/> indicating the reason why <paramref name="dbUpdDVIRDefectUpdate2"/> failed to be updated.</param>
        /// <param name="cancellationToken"></param>
        /// <param name="stopToken">The service's stop token: it ends the write's retries when the adapter stops, so that no failure is recorded after the stop. The write keeps <paramref name="cancellationToken"/>.</param>
        /// <returns></returns>
        async Task HandleFailedDbUpdDVIRDefectUpdate2Async(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2, Exception exception, CancellationToken cancellationToken, CancellationToken stopToken)
        {
            // Create a DbFailDVIRDefectUpdateFailure2 (failure record).
            var dbFailDVIRDefectUpdateFailure2 = dbUpdDVIRDefectUpdate2DbFailDVIRDefectUpdateFailure2EntityMapper.CreateEntity(dbUpdDVIRDefectUpdate2, DVIRLogUpdateProcessingResult.CreateFailure(exception).FailureReason);

            // Mark the DbUpdDVIRDefectUpdate2 for deletion.
            dbUpdDVIRDefectUpdate2.DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Delete;

            // Persist changes to database.
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                try
                {
                    // DbFailDVIRDefectUpdateFailure2:
                    await dbFailDVIRDefectUpdateFailure2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, new List<DbFailDVIRDefectUpdateFailure2> { dbFailDVIRDefectUpdateFailure2 }, cancellationTokenSource, Logging.LogLevel.Info);

                    // DbUpdDVIRDefectUpdate2:
                    await dbUpdDVIRDefectUpdate2EntityPersister.PersistEntitiesToDatabaseAsync(adapterContext, new List<DbUpdDVIRDefectUpdate2> { dbUpdDVIRDefectUpdate2 }, cancellationTokenSource, Logging.LogLevel.Info);

                    await adapterUOW.CommitAsync();
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), stopToken);
        }

        void HandleMyGeotabConnectionException(MyGeotabConnectionException ex)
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
        /// Handles waiting for prerequisite services, database maintenance and/or the restoration of connectivity if required prior to continuing.
        /// </summary>
        /// <param name="stopToken">The service's stop token.</param>
        /// <returns></returns>
        async Task PrepareForExecutionAsync(CancellationToken stopToken)
        {
            var prerequisiteServices = new List<AdapterService> 
            {
                AdapterService.DatabaseMaintenanceService2,
                AdapterService.DVIRLogProcessor2 
            };
            await awaiter.WaitForPrerequisiteServicesIfNeededAsync(prerequisiteServices, stopToken);
            await awaiter.WaitForDatabaseMaintenanceCompletionIfNeededAsync(stopToken);
            // After a loss of connectivity to MyGeotab or the adapter database, wait until it is restored, as the other services do,
            // rather than trying again at once.
            await awaiter.WaitForConnectivityRestorationIfNeededAsync(stopToken);
        }

        /// <summary>
        /// Processes a batch of <see cref="DbUpdDVIRDefectUpdate2"/> entities.
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2s">The batch of <see cref="DbUpdDVIRDefectUpdate2"/> entities to be processed.</param>
        /// <param name="cancellationToken"></param>
        /// <param name="stopToken">The service's stop token: no record is started, and no retry continues, after the adapter begins to stop.</param>
        /// <returns></returns>
        async Task<BatchProcessingResult> ProcessDbUpdDVIRDefectUpdate2BatchAsync(IEnumerable<DbUpdDVIRDefectUpdate2> dbUpdDVIRDefectUpdate2s, CancellationToken cancellationToken, CancellationToken stopToken)
        {
            int totalCount = dbUpdDVIRDefectUpdate2s.Count();
            int successCount = 0;
            int failureCount = 0;

            foreach (var dbUpdDVIRDefectUpdate2 in dbUpdDVIRDefectUpdate2s)
            {
                DVIRLogUpdateProcessingResult result;
                try
                {
                    result = await ProcessSingleDbUpdDVIRDefectUpdate2Async(dbUpdDVIRDefectUpdate2, cancellationToken, stopToken);
                }
                catch (MyGeotabWriteConnectivityException myGeotabWriteConnectivityException)
                {
                    // MyGeotab could not be reached while the update was written to it. The update stays queued, as do those after it in this batch, which
                    // ends here, without its summary below: count the failure, which lengthens the service's wait before it tries again, and say so, with
                    // the batch's counts so far.
                    consecutiveMyGeotabWriteConnectivityFailures++;
                    var keptCount = totalCount - successCount - failureCount;
                    var myGeotabConnectionException = myGeotabWriteConnectivityException.InnerException;
                    var reason = myGeotabConnectionException.InnerException ?? myGeotabConnectionException;
                    logger.Warn($"{CurrentClassName} could not reach MyGeotab to write the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}). The update is not recorded as failed: its record stays in upd_DVIRDefectUpdates2, as do the records after it in this batch, and the service tries again in {GetMyGeotabWriteBackOff().TotalSeconds:0} seconds (sooner if the adapter pauses first for database maintenance or a lost connection, once that pause ends), without pausing the other services. Of the {totalCount} records in this batch, {successCount} were successfully processed, {failureCount} failed and {keptCount} stay queued. Reason: {DescribeReason(reason)}.");
                    throw;
                }

                if (result.Success == true)
                {
                    successCount++;
                }
                else
                {
                    failureCount++;
                }
            }

            return new BatchProcessingResult
            {
                TotalCount = totalCount,
                SuccessCount = successCount,
                FailureCount = failureCount
            };
        }

        /// <summary>
        /// Processes a single <see cref="DbUpdDVIRDefectUpdate2"/> entity.
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> entity to be processed.</param>
        /// <param name="cancellationToken"></param>
        /// <param name="stopToken">The service's stop token. Once the adapter begins to stop, no record is started and no update is written to MyGeotab; a record caught by the stop stays queued and is applied on the next run, and no failure is recorded for it.</param>
        /// <returns></returns>
        async Task<DVIRLogUpdateProcessingResult> ProcessSingleDbUpdDVIRDefectUpdate2Async(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2, CancellationToken cancellationToken, CancellationToken stopToken)
        {
            // Set once MyGeotab has accepted the update: a stop after that leaves work done in MyGeotab that only the record's delete tracks.
            var updateAppliedInMyGeotab = false;
            // Set once the write of the update to MyGeotab starts: a loss of connectivity to MyGeotab after that happened in the write, not in the read of the DVIRLog.
            var myGeotabWriteStarted = false;
            // Set once the write to MyGeotab, and any hold for database maintenance after it, has returned: a stop before that, once the update was applied, ended the hold, not the delete that records the update.
            var myGeotabWriteReturned = false;
            try
            {
                stopToken.ThrowIfCancellationRequested();

                // Get the DVIRLog and DVIRDefect entities to be updated, through the awaiter: while a long call goes on (the MyGeotab API helper's
                // retries, say), the service counts as paused for database maintenance, and if it did, it stays paused until maintenance ends, after a
                // failure too, since a failure is recorded in the adapter database. A DVIRLog read before such a hold may have changed in MyGeotab
                // during it, and the update must be applied to, and written from, the DVIRLog as it is now (a repair status set meanwhile, say): so
                // after a hold, it is read again. A stop starts no further read.
                DVIRLog dvirLogToUpdate = null;
                DVIRDefect dvirDefectToUpdate = null;
                var heldForDatabaseMaintenance = true;
                while (heldForDatabaseMaintenance)
                {
                    stopToken.ThrowIfCancellationRequested();
                    heldForDatabaseMaintenance = await awaiter.WaitForMyGeotabCallAsync(async () =>
                    {
                        (dvirLogToUpdate, dvirDefectToUpdate) = await GetDVIRLogAndDVIRDefectAsync(dbUpdDVIRDefectUpdate2, stopToken);
                    }, stopToken, holdAfterFailure: true);
                }

                // Apply updates to the DVIRDefect.
                var dvirDefectWasUpdated = ApplyUpdatesToDVIRDefect(dvirDefectToUpdate, dbUpdDVIRDefectUpdate2);

                if (!dvirDefectWasUpdated)
                {
                    throw new ArgumentException("No action to take - insufficient data provided to either add a DefectRemark or update the RepairStatus of the subject DVIRDefect.");
                }

                // Start no MyGeotab write after the adapter begins to stop.
                stopToken.ThrowIfCancellationRequested();

                // Update the DVIRLog in the MyGeotab database, through the awaiter, as for the read above, holding after a failure too. The update
                // counts as applied as soon as MyGeotab accepts it, inside the call, not after the hold that may follow: a stop during that hold must
                // still find it applied (see the stop's catch below).
                myGeotabWriteStarted = true;
                await awaiter.WaitForMyGeotabCallAsync(async () =>
                {
                    await UpdateDVIRLogInMyGeotabDatabaseAsync(dvirLogToUpdate, stopToken);
                    updateAppliedInMyGeotab = true;
                }, stopToken, holdAfterFailure: true);
                myGeotabWriteReturned = true;

                // A successful write ends any run of writes that failed because MyGeotab could not be reached.
                consecutiveMyGeotabWriteConnectivityFailures = 0;

                // Delete the processed DbUpdDVIRDefectUpdate2 record from the adapter database (under the grace token: see the method).
                await DeleteProcessedDbUpdDVIRDefectUpdate2Async(dbUpdDVIRDefectUpdate2, stopToken);

                return DVIRLogUpdateProcessingResult.CreateSuccess();
            }
            catch (MyGeotabConnectionException myGeotabConnectionException) when (myGeotabWriteStarted)
            {
                // MyGeotab could not be reached while the update was written to it: not a failure of the update. Its record stays queued, with no failure
                // record, and the update is written again later. Tell this from the same failure in the read, so that the batch stops here and the service
                // waits before it tries again, without pausing the other services (see ProcessDbUpdDVIRDefectUpdate2BatchAsync and ExecuteAsync).
                throw new MyGeotabWriteConnectivityException(myGeotabConnectionException);
            }
            catch (MyGeotabConnectionException)
            {
                // MyGeotab could not be reached while the update's DVIRLog was read: not a failure of the update. Its record stays queued, with no failure
                // record, and the service hands the exception to the adapter's connectivity-restoration logic, which pauses the services until MyGeotab is
                // reachable again.
                logger.Info($"{CurrentClassName} could not reach MyGeotab to read the DVIRLog of the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}). Its record stays in upd_DVIRDefectUpdates2, and it is processed once MyGeotab is reachable again.");
                throw;
            }
            catch (Exception ex) when (DatabaseResilienceHelper.IsFailureAfterRetriesExhausted(ex))
            {
                // An adapter database step kept timing out, or kept losing its connection, until the transaction policy stopped retrying. The DVIRLog may
                // already be updated in MyGeotab, so recording the update as failed here would be wrong. Re-throw, so that the service stops. Its record
                // stays, so the update is applied again when the service next runs: name it, so that the DVIRLog can be checked in MyGeotab.
                exceptionHelper.LogException(ex, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix} while processing the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}). The DVIRLog may already have been updated in MyGeotab; the update's record is kept, and the service will stop.");
                throw;
            }
            catch (OperationCanceledException ex) when (AdapterStopTokens.IsStopOrGraceEnd(ex, stopToken, adapterStopTokens))
            {
                // The adapter is stopping: not a failure. No failure record is written, and the update's record stays queued, to be applied on the next run.
                if (updateAppliedInMyGeotab)
                {
                    var recordRemoved = false;
                    if (myGeotabWriteReturned == false)
                    {
                        // The stop ended the hold for database maintenance that followed the update's write, before the delete that records the update
                        // had started. Run that delete now, under the grace token as after any write, so that a stop during the hold leaves what a stop
                        // right after the write leaves. It may run while maintenance is still in progress, but only at a stop; a maintenance command still running then can make it wait until the grace period ends, and it then warns, as below.
                        // Not run while the service counts as paused, before the stop: that would break maintenance's assumption that the service writes
                        // nothing. If the delete fails, however it fails, the record is kept: warn, and end as a stop.
                        try
                        {
                            await DeleteProcessedDbUpdDVIRDefectUpdate2Async(dbUpdDVIRDefectUpdate2, stopToken);
                            recordRemoved = true;
                        }
                        catch (Exception deleteException)
                        {
                            WarnUpdateKeptAtStop(dbUpdDVIRDefectUpdate2, deleteException);
                            throw new OperationCanceledException($"{CurrentClassName} stopped after the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} was applied in MyGeotab, before its record could be removed.", deleteException);
                        }
                    }
                    if (recordRemoved == false)
                    {
                        // The grace period ended before the delete that records the update could commit.
                        WarnUpdateKeptAtStop(dbUpdDVIRDefectUpdate2);
                    }
                }
                else if (myGeotabWriteStarted)
                {
                    // The stop ended the write before MyGeotab confirmed it: in the wait before a retry of an attempt that failed or timed out, or
                    // in the hold for database maintenance after a failed write. MyGeotab may have applied an attempt that timed out, so name the
                    // update, as for one known to be applied.
                    WarnUpdateMayHaveBeenAppliedAtStop(dbUpdDVIRDefectUpdate2);
                }
                throw;
            }
            catch (Exception ex) when (updateAppliedInMyGeotab)
            {
                // MyGeotab accepted the update, but its record could not be removed. If the adapter is stopping, end as a stop, as when the grace period
                // runs out: no failure is recorded, the record stays queued, so the update is applied again on the next run, and a warning names it, so
                // that the DVIRLog can be checked in MyGeotab. Otherwise, record the update as failed, as for any other failure below, but with a failure
                // message that says it was applied in MyGeotab, so that it is not queued again; the failure record's write removes the record too. Only
                // once that write has committed is the update said to be recorded as failed. If the adapter begins to stop during that write, end as a
                // stop, as above; if the write fails, the record is kept: name the update in an error and re-throw, so that the service stops, as in the
                // catch below.
                if (AdapterStopTokens.IsStopping(stopToken, adapterStopTokens))
                {
                    WarnUpdateKeptAtStop(dbUpdDVIRDefectUpdate2, ex);
                    throw new OperationCanceledException($"{CurrentClassName} stopped after the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} was applied in MyGeotab, before its record could be removed.", ex);
                }
                var appliedException = new InvalidOperationException("The update was applied in MyGeotab, but its record could not be removed from upd_DVIRDefectUpdates2. Do not queue it again.", ex);
                try
                {
                    await HandleFailedDbUpdDVIRDefectUpdate2Async(dbUpdDVIRDefectUpdate2, appliedException, cancellationToken, stopToken);
                }
                catch (Exception failureRecordException) when (AdapterStopTokens.IsStopping(stopToken, adapterStopTokens))
                {
                    // The adapter began to stop during the failure record's write, which was rolled back: the record is kept. End as a stop, whatever
                    // ended the write, as in the stop branch above.
                    WarnUpdateKeptAtStop(dbUpdDVIRDefectUpdate2, ex);
                    if (failureRecordException is OperationCanceledException)
                    {
                        throw;
                    }
                    throw new OperationCanceledException($"{CurrentClassName} stopped after the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} was applied in MyGeotab, before its record could be removed or recorded as failed.", failureRecordException);
                }
                catch (Exception failureRecordException)
                {
                    exceptionHelper.LogException(failureRecordException, NLogLogLevelName.Error, $"{DefaultErrorMessagePrefix} while recording the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}) as failed. The update was applied in MyGeotab, but its record could be neither removed nor recorded as failed, so it is kept, and the service will stop. {NextRunConsequence} Check DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId} and DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId} in MyGeotab.");
                    throw;
                }
                logger.Warn($"{CurrentClassName} could not remove the record of the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}). The update was applied in MyGeotab, but its record could not be removed from upd_DVIRDefectUpdates2, so it is recorded in fail_DVIRDefectUpdateFailures2 with a failure message saying so. Do not queue it again. Reason: {DescribeReason(ex)}.");
                return DVIRLogUpdateProcessingResult.CreateFailure(appliedException);
            }
            catch (Exception ex)
            {
                await HandleFailedDbUpdDVIRDefectUpdate2Async(dbUpdDVIRDefectUpdate2, ex, cancellationToken, stopToken);
                return DVIRLogUpdateProcessingResult.CreateFailure(ex);
            }
        }

        /// <summary>
        /// Starts the current <see cref="DVIRLogManipulator2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            var dbOserviceTrackings = await serviceTracker.GetDbOServiceTrackingListAsync();
            adapterEnvironment.ValidateAdapterEnvironment(dbOserviceTrackings, AdapterService.DVIRLogManipulator2, adapterConfiguration.DisableMachineNameValidation);
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async pollyContext =>
            {
                using (var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    try
                    {
                        await serviceTracker.UpdateDbOServiceTrackingRecordAsync(adapterContext, AdapterService.DVIRLogManipulator2, adapterEnvironment.AdapterVersion.ToString(), adapterEnvironment.AdapterMachineName);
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
            stateMachine.RegisterService(nameof(DVIRLogManipulator2), adapterConfiguration.EnableDVIRLogManipulator);

            // Only start this service if it has been configured to be enabled.
            if (adapterConfiguration.EnableDVIRLogManipulator == true)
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
        /// Stops the current <see cref="DVIRLogManipulator2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(DVIRLogManipulator2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Updates the repair status properties of the <paramref name="dvirDefect"/> using properties of the <paramref name="dbUpdDVIRDefectUpdate2"/>.
        /// </summary>
        /// <param name="dvirDefect">The <see cref="DVIRDefect"/> to be updated.</param>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> from which to obtain the property values for the <paramref name="dvirDefect"/> update.</param>
        /// <returns></returns>
        bool UpdateDVIRDefectRepairStatus(DVIRDefect dvirDefect, DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2)
        {
            // Check whether the DbUpdDVIRDefectUpdate2 repair status properties are populated.
            if (dbUpdDVIRDefectUpdate2.RepairDateTimeUtc == null && dbUpdDVIRDefectUpdate2.RepairStatusId == null && dbUpdDVIRDefectUpdate2.RepairUserId == null)
            {
                // No repair status update.
                return false;
            }

            // Proceed only if the DVIRDefect's RepairStatus has not already been set.
            if (dvirDefect.RepairStatus != null && dvirDefect.RepairStatus != RepairStatusType.NotRepaired)
            {
                throw new ArgumentException($"RepairStatus of the DVIRDefect has already been set and cannot be changed.");
            }

            // Ensure all repair status properties have values.
            if (dbUpdDVIRDefectUpdate2.RepairDateTimeUtc == null || dbUpdDVIRDefectUpdate2.RepairStatusId == null || dbUpdDVIRDefectUpdate2.RepairUserId == null)
            {
                throw new ArgumentException($"One or more related properties (RepairDateTimeUtc, RepairStatusId, or RepairUserId) of the DbUpdDVIRDefectUpdate2 object are null.");
            }

            RepairStatusType updateRepairStatusType = dbUpdDVIRDefectUpdate2.RepairStatusId switch
            {
                (short)RepairStatusType.Repaired => RepairStatusType.Repaired,
                (short)RepairStatusType.NotNecessary => RepairStatusType.NotNecessary,
                _ => throw new ArgumentException(
                    $"Invalid RepairStatusId value '{dbUpdDVIRDefectUpdate2.RepairStatusId}'. RepairStatus must be {RepairStatusType.Repaired} ('Repaired') or {RepairStatusType.NotNecessary} ('NotNecessary').")
            };

            // Update the repair status.
            var updateRepairUser = new User { Id = Id.Create((long)dbUpdDVIRDefectUpdate2.RepairUserId) };
            dvirDefect.RepairDateTime = dbUpdDVIRDefectUpdate2.RepairDateTimeUtc;
            dvirDefect.RepairStatus = updateRepairStatusType;
            dvirDefect.RepairUser = updateRepairUser;
            return true;
        }

        /// <summary>
        /// Updates a <see cref="DVIRLog"/> in the MyGeotab database.
        /// </summary>
        /// <param name="dvirLogToUpdate">The <see cref="DVIRLog"/> to be updated in the MyGeotab database.</param>
        /// <param name="stopToken">The service's stop token: it ends the update's retries and the waits between them when the adapter stops. A request already in flight is left to finish or time out.</param>
        /// <returns></returns>
        /// <exception cref="MyGeotabConnectionException">Passed on as itself if MyGeotab could not be reached (for example, if it reported its database unavailable), so that the caller keeps the update queued, to be written again later.</exception>
        /// <exception cref="OperationCanceledException">Passed on as itself if the adapter's stop ended the update's retries, so that the caller ends as a stop, the update's record staying queued with no failure recorded.</exception>
        /// <exception cref="InvalidOperationException">Thrown, wrapping the original exception, for any other exception encountered in the Set<DVIRLog> call.</exception>
        async Task UpdateDVIRLogInMyGeotabDatabaseAsync(DVIRLog dvirLogToUpdate, CancellationToken stopToken)
        {
            try
            {
                await myGeotabAPIHelper.SetAsync<DVIRLog>(dvirLogToUpdate, TimeoutSecondsForMyGeotabSetCalls, stopToken);
            }
            catch (MyGeotabConnectionException)
            {
                // MyGeotab could not be reached: not a failure of the update. Pass it on as itself, so that the update's record stays queued and is written
                // again once MyGeotab is reachable.
                throw;
            }
            catch (OperationCanceledException exception) when (AdapterStopTokens.IsStop(exception, stopToken, adapterStopTokens))
            {
                // The adapter is stopping: the stop ended the wait before a retry of an update that had failed. Not a failure of the update: pass it on as
                // itself, so that the caller ends as a stop, and the update's record stays queued, to be written again on the next run.
                throw;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("MyGeotab Exception encountered on Set<DVIRLog> call.", ex);
            }
        }

        /// <summary>
        /// Updates the <see cref="DbOServiceTracking2"/> record associated with the <see cref="DVIRLogManipulator2"/> service to reflect that entities have last been processed at the current time.
        /// </summary>
        /// <param name="stopToken">The service's stop token: it ends the update's retries when the adapter stops.</param>
        /// <returns></returns>
        async Task UpdateServiceTrackingRecordAsync(CancellationToken stopToken)
        {
            await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
            {
                using var adapterUOW = adapterContext.CreateUnitOfWork(Databases.AdapterDatabase);
                try
                {
                    await serviceTracker.UpdateDbOServiceTrackingRecordAsync(
                        adapterContext, AdapterService.DVIRLogManipulator2, DateTime.UtcNow);
                    await adapterUOW.CommitAsync();
                }
                catch (Exception ex) when (!AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
                {
                    exceptionHelper.LogException(ex, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                    await adapterUOW.RollBackAsync();
                    throw;
                }
            }, new Context(), stopToken);
        }

        /// <summary>
        /// Warns that the adapter stopped while the update was being written to MyGeotab, before MyGeotab confirmed it, so that the update is kept and
        /// written again on the next run although MyGeotab may already have applied it (an attempt that timed out, say), naming the update so that
        /// its DVIRLog can be checked in MyGeotab.
        /// </summary>
        void WarnUpdateMayHaveBeenAppliedAtStop(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2)
        {
            logger.Warn($"{CurrentClassName} stopped while writing the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}) to MyGeotab, before MyGeotab confirmed it. MyGeotab may already have applied it (for example, if an attempt timed out after MyGeotab received it). Its record is kept, so the update is written again on the next run. If MyGeotab did apply it: {NextRunConsequence} Check DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId} and DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId} in MyGeotab.");
        }

        /// <summary>
        /// Warns that the adapter stopped after MyGeotab applied the update of <paramref name="dbUpdDVIRDefectUpdate2"/>, but before its record could be removed, so the record is kept and the update is applied again on the next run. Every such stop logs this one message, so that its wording can't drift.
        /// </summary>
        /// <param name="dbUpdDVIRDefectUpdate2">The <see cref="DbUpdDVIRDefectUpdate2"/> whose record is kept.</param>
        /// <param name="reason">The error that prevented the record's removal, if any; none when the grace period ran out first.</param>
        void WarnUpdateKeptAtStop(DbUpdDVIRDefectUpdate2 dbUpdDVIRDefectUpdate2, Exception reason = null)
        {
            var reasonText = reason == null ? "" : $" Reason: {DescribeReason(reason)}.";
            logger.Warn($"{CurrentClassName} stopped while processing the DVIR defect update with id {dbUpdDVIRDefectUpdate2.id} (DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId}, DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId}). The update was applied in MyGeotab, but its record could not be removed before the adapter stopped, so it is kept.{reasonText} {NextRunConsequence} Check DVIRLog {dbUpdDVIRDefectUpdate2.DVIRLogId} and DVIRDefect {dbUpdDVIRDefectUpdate2.DVIRDefectId} in MyGeotab.");
        }

        /// <summary>
        /// Thrown when the write of an update to MyGeotab fails because MyGeotab could not be reached, to tell that failure from the same failure in the read of the update's <see cref="DVIRLog"/>. The update is not a failed update: its record stays queued, the batch ends, and the service waits before it tries again, without handing the failure to the state machine, which would pause the other services (see <see cref="ExecuteAsync(CancellationToken)"/>).
        /// </summary>
        sealed class MyGeotabWriteConnectivityException : Exception
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MyGeotabWriteConnectivityException"/> class.
            /// </summary>
            /// <param name="innerException">The <see cref="MyGeotabConnectionException"/> that the write threw.</param>
            public MyGeotabWriteConnectivityException(MyGeotabConnectionException innerException)
                : base("MyGeotab could not be reached while a DVIR defect update was written to it.", innerException)
            {
            }
        }
    }
}
