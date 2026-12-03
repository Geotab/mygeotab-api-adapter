using Geotab.Checkmate.ObjectModel;
using Microsoft.Extensions.Hosting;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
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
    /// The main <see cref="BackgroundService"/>. Handles orchestration tasks related to application initialization and restoration of connectivity. 
    /// </summary>
    class Orchestrator2 : BackgroundService
    {
        string AssemblyName { get => GetType().Assembly.GetName().Name; }
        string AssemblyVersion { get => GetType().Assembly.GetName().Version.ToString(); }
        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        const int ConnectivityRestorationCheckIntervalMilliseconds = 10000;

        // Polly-related items:
        const int MaxRetries = 10;
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IExceptionHelper exceptionHelper;
        readonly IGenericEntityPersister<DbMyGeotabVersionInfo2> dbMyGeotabVersionInfoEntityPersister;
        readonly IMyGeotabAPIHelper myGeotabAPIHelper;
        readonly IOrchestratorServiceTracker orchestratorServiceTracker;
        readonly IStateMachine2<DbMyGeotabVersionInfo2> stateMachine;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;

        /// <summary>
        /// Instantiates a new instance of the <see cref="Orchestrator2"/> class.
        /// </summary>
        public Orchestrator2(IAdapterConfiguration adapterConfiguration, IExceptionHelper exceptionHelper, IGenericEntityPersister<DbMyGeotabVersionInfo2> dbMyGeotabVersionInfoEntityPersister, IMyGeotabAPIHelper myGeotabAPIHelper, IOrchestratorServiceTracker orchestratorServiceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, IAdapterStopTokens adapterStopTokens)
        {
            ArgumentNullException.ThrowIfNull(adapterStopTokens);
            this.adapterStopTokens = adapterStopTokens;
            this.adapterConfiguration = adapterConfiguration;
            this.exceptionHelper = exceptionHelper;
            this.dbMyGeotabVersionInfoEntityPersister = dbMyGeotabVersionInfoEntityPersister;
            this.myGeotabAPIHelper = myGeotabAPIHelper;
            this.orchestratorServiceTracker = orchestratorServiceTracker;
            this.stateMachine = stateMachine;
            this.context = context;

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <summary>
        /// Iteratively executes the business logic until the application is stopped.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // The adapter's shared stop signal ends this service's waits and database retries as soon as the adapter begins to
            // stop, whichever service the host stops first (see IAdapterStopTokens). The MyGeotab calls keep the service's own
            // token, and no database command is given the linked one.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;

            while (!stopToken.IsCancellationRequested)
            {
                if (stateMachine.CurrentState == State.Waiting && stateMachine.IsStateReasonActive(StateReason.ApplicationNotInitialized))
                {
                    await PerformInitializationTasksAsync(stoppingToken, stopToken);
                    continue;
                }

                if (stateMachine.CurrentState == State.Waiting && (stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable)))
                {
                    await WaitForConnectivityRestorationAsync(stoppingToken, stopToken);
                }

                await Task.Delay(10000, stopToken);
            }
        }

        /// <summary>
        /// Performs startup tasks. A failure is logged and the tasks are tried again on the next pass of <see cref="ExecuteAsync(CancellationToken)"/>, because <see cref="StateReason.ApplicationNotInitialized"/> stays active until they succeed.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops. It ends the MyGeotab login's retries, which would otherwise outlast the host's shutdown timeout.</param>
        /// <param name="stopToken">The service's stop token: <paramref name="stoppingToken"/> linked with the adapter's stop signal. It ends the waits and the database retries when the adapter stops.</param>
        /// <returns></returns>
        async Task PerformInitializationTasksAsync(CancellationToken stoppingToken, CancellationToken stopToken)
        {
            try
            {
                // Log application start-up.
                logger.Info($"******** INITIALIZING APPLICATION - {AssemblyName} (v{AssemblyVersion})");

                // Authenticate the MyGeotab API client and validate MyGeotab database.
                await myGeotabAPIHelper.AuthenticateMyGeotabApiAsync(adapterConfiguration.MyGeotabUser, adapterConfiguration.MyGeotabPassword, adapterConfiguration.MyGeotabDatabase, adapterConfiguration.MyGeotabServer, adapterConfiguration.TimeoutSecondsForMyGeotabTasks, stoppingToken);
                await ValidateMyGeotabVersionInformationAsync(stoppingToken, stopToken);

                // All initialization tasks succeeded. Clear the ApplicationNotInitialized state reason so that other worker services may proceed.
                stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);

                // Let other services know that the Orchestrator2 has been initialized.
                orchestratorServiceTracker.OrchestratorServiceInitialized = true;

                logger.Info("Initialization completed.");
            }
            // Given the service's own token rather than the linked one, which it cancels: the MyGeotab login is given the service's own
            // token, and its cancellation can reach this catch before it has reached the linked token.
            catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stoppingToken, adapterStopTokens))
            {
                // The service or the adapter is stopping: not a failure.
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"{DefaultErrorMessagePrefix}\nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]";
                // The cause is usually in an inner exception: the MyGeotab API helper wraps the error it receives. When that
                // error is not one the retry policy retries, nothing else logs it, so include the whole chain here.
                for (var innerException = ex.InnerException; innerException != null; innerException = innerException.InnerException)
                {
                    errorMessage += $"\n---------- INNER EXCEPTION ----------\nTYPE [{innerException.GetType().Name}]; \nMESSAGE [{innerException.Message}]; \nSTACK TRACE [{innerException.StackTrace}]";
                }
                logger.Error(errorMessage);
                logger.Warn($"Initialization failed. Will retry in {ConnectivityRestorationCheckIntervalMilliseconds / 1000} seconds.");
                await Task.Delay(ConnectivityRestorationCheckIntervalMilliseconds, stopToken);
            }
        }

        /// <summary>
        /// Starts the current <see cref="Orchestrator2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            // Register this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false as this service does not need to participate in pauses for database maintenance.
            stateMachine.RegisterService(nameof(Orchestrator2), false);

            // Start this service.
            logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
            await base.StartAsync(cancellationToken);
        }

        /// <summary>
        /// Stops the current <see cref="Orchestrator2"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            orchestratorServiceTracker.OrchestratorServiceInitialized = false;

            // Update the registration of this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false since it is stopping and will no longer be able to participate in pauses for database mainteance.
            stateMachine.RegisterService(nameof(Orchestrator2), false);

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Obtains the <see cref="VersionInformation"/> for the current MyGeotab database, logs this information and performs validation to prevent mixing if data from multiple MyGeotab database in a single MyGeotab API Adapter database.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops. It ends the MyGeotab call's retries.</param>
        /// <param name="stopToken">The service's stop token: <paramref name="stoppingToken"/> linked with the adapter's stop signal. It ends the database retries when the adapter stops.</param>
        /// <returns></returns>
        async Task ValidateMyGeotabVersionInformationAsync(CancellationToken stoppingToken, CancellationToken stopToken)
        {
            var versionInformation = await myGeotabAPIHelper.GetVersionInformationAsync(adapterConfiguration.TimeoutSecondsForMyGeotabTasks, stoppingToken);

            logger.Info($"Version information for MyGeotab database '{myGeotabAPIHelper.MyGeotabAPI.Database}' on server '{myGeotabAPIHelper.MyGeotabAPI.Server}': Server='{versionInformation.Application.Build}-{versionInformation.Application.Branch}-{versionInformation.Application.Commit}', Database='{versionInformation.Database}', GoTalk='{versionInformation.GoTalk}'");

            try
            {
                // Create a new DbMyGeotabVersionInfo entity with info from the VersionInformation of the current MyGeotab database.
                var newDbMyGeotabVersionInfo = new DbMyGeotabVersionInfo2
                {
                    ApplicationBranch = versionInformation.Application.Branch.Length > 50 ? versionInformation.Application.Branch.Substring(0, 50) : versionInformation.Application.Branch,
                    ApplicationBuild = versionInformation.Application.Build,
                    ApplicationCommit = versionInformation.Application.Commit,
                    DatabaseName = myGeotabAPIHelper.MyGeotabAPI.Database,
                    DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
                    DatabaseVersion = versionInformation.Database,
                    GoTalkVersion = versionInformation.GoTalk,
                    RecordCreationTimeUtc = DateTime.UtcNow,
                    Server = myGeotabAPIHelper.MyGeotabAPI.Server
                };

                // Get any existing DbMyGeotabVersionInfo entities.
                using (var cancellationTokenSource = new CancellationTokenSource())
                {
                    var dbMyGeotabVersionInfoRepo = new BaseRepository<DbMyGeotabVersionInfo2>(context);
                    var dbMyGeotabVersionInfosToPersist = new List<DbMyGeotabVersionInfo2>();

                    // The stop token ends the retry policy's wait between attempts when the service or the adapter stops.
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                    {
                        using (var uow = context.CreateUnitOfWork(context.Database))
                        {
                            var dbMyGeotabVersionInfos = await dbMyGeotabVersionInfoRepo.GetAllAsync(cancellationTokenSource);
                            if (!dbMyGeotabVersionInfos.Any())
                            {
                                // No existing DbMyGeotabVersionInfo entities were found; the new DbMyGeotabVersionInfo entity must be inserted into the database.
                                dbMyGeotabVersionInfosToPersist.Add(newDbMyGeotabVersionInfo);
                            }
                            else
                            {
                                // Get the latest DbMyGeotabVersionInfo from the database.
                                var latestDbMyGeotabVersionInfo = dbMyGeotabVersionInfos.Last();

                                // Throw an exception if name of the current MyGeotab database doesn't match that for which data has been written to the database.
                                if (newDbMyGeotabVersionInfo.DatabaseName != latestDbMyGeotabVersionInfo.DatabaseName)
                                {
                                    string errorMessage = $"The MyGeotab database to which this application is currently connected ('{newDbMyGeotabVersionInfo.DatabaseName}') does not match that for which data has been stored in the MyGeotab API Adapter database ('{latestDbMyGeotabVersionInfo.DatabaseName}'). Data from multiple MyGeotab databases cannot be stored in a single MyGeotab API Adapter database.";
                                    logger.Error(errorMessage);
                                    throw new Exception(errorMessage);
                                }

                                // If any of the properties other than DatabaseName have changed, insert the new DbMyGeotabVersionInfo entity into the database.
                                if (newDbMyGeotabVersionInfo.ApplicationBranch != latestDbMyGeotabVersionInfo.ApplicationBranch || newDbMyGeotabVersionInfo.ApplicationBuild != latestDbMyGeotabVersionInfo.ApplicationBuild || newDbMyGeotabVersionInfo.ApplicationCommit != latestDbMyGeotabVersionInfo.ApplicationCommit || newDbMyGeotabVersionInfo.DatabaseVersion != latestDbMyGeotabVersionInfo.DatabaseVersion || newDbMyGeotabVersionInfo.GoTalkVersion != latestDbMyGeotabVersionInfo.GoTalkVersion || newDbMyGeotabVersionInfo.Server != latestDbMyGeotabVersionInfo.Server)
                                {
                                    dbMyGeotabVersionInfosToPersist.Add(newDbMyGeotabVersionInfo);
                                }
                            }
                        }
                    }, new Context(), stopToken);

                    // Persist changes to database.
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                    {
                        using (var adapterUOW = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            try
                            {
                                // DbMyGeotabVersionInfo:
                                await dbMyGeotabVersionInfoEntityPersister.PersistEntitiesToDatabaseAsync(context, dbMyGeotabVersionInfosToPersist, cancellationTokenSource, Logging.LogLevel.Info);

                                // Commit transaction:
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
            }
            catch (AdapterDatabaseConnectionException databaseConnectionException)
            {
                exceptionHelper.LogException(databaseConnectionException, NLogLogLevelName.Error, DefaultErrorMessagePrefix);
                stateMachine.HandleException(databaseConnectionException, NLogLogLevelName.Error);
            }
            catch (OperationCanceledException ex) when (AdapterStopTokens.IsStop(ex, stopToken, adapterStopTokens))
            {
                // The service or the adapter is stopping: not a failure. Without this, the catch below would treat the stop as fatal and end the process.
                throw;
            }
            catch (Exception ex)
            {
                exceptionHelper.LogException(ex, NLogLogLevelName.Fatal, DefaultErrorMessagePrefix);
                stateMachine.HandleException(ex, NLogLogLevelName.Fatal);
            }
        }

        /// <summary>
        /// Repeatedly tests for connectivity until it is restored.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops. It goes to the MyGeotab check.</param>
        /// <param name="stopToken">The service's stop token: <paramref name="stoppingToken"/> linked with the adapter's stop signal. It ends the wait and the database check's retries when the adapter stops.</param>
        /// <returns></returns>
        async Task WaitForConnectivityRestorationAsync(CancellationToken stoppingToken, CancellationToken stopToken)
        {
            logger.Warn($"******** CONNECTIVITY LOST. REASON(S): '{string.Join(", ", stateMachine.GetActiveStateReasons())}'. WAITING FOR RESTORATION OF CONNECTIVITY...");

            while (stateMachine.CurrentState == State.Waiting)
            {
                // Wait for the prescribed interval between connectivity checks.
                await Task.Delay(ConnectivityRestorationCheckIntervalMilliseconds, stopToken);

                if (stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseNotAvailable))
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync(async (pollyContext, _) =>
                    {
                        using (var uow = context.CreateUnitOfWork(Databases.AdapterDatabase))
                        {
                            if (await stateMachine.IsAdapterDatabaseAccessibleAsync(context) == true)
                            {
                                logger.Info($"******** CONNECTIVITY RESTORED.");
                                stateMachine.SetStateReason(StateReason.AdapterDatabaseNotAvailable, false);
                            }
                        }
                    }, new Context(), stopToken);
                }
                else if (stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable))
                {
                    if (await stateMachine.IsMyGeotabAccessibleAsync(stoppingToken) == true)
                    {
                        logger.Info($"******** CONNECTIVITY RESTORED.");
                        stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                    }
                }
            }
        }
    }
}
