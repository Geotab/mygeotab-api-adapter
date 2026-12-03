using MyGeotabAPIAdapter;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using Polly;
using Polly.Wrap;

namespace GeotabDIGAdapter.Services
{
    /// <summary>
    /// The main <see cref="BackgroundService"/>. Handles orchestration tasks related to application initialization and restoration of connectivity. 
    /// </summary>
    class Orchestrator : BackgroundService
    {
        string AssemblyName { get => GetType().Assembly.GetName().Name ?? string.Empty; }
        string AssemblyVersion { get => GetType().Assembly.GetName().Version?.ToString() ?? string.Empty; }
        string CurrentClassName { get => $"{AssemblyName}.{GetType().Name} (v{AssemblyVersion})"; }
        string DefaultErrorMessagePrefix { get => $"{CurrentClassName} process caught an exception"; }

        const int ConnectivityRestorationCheckIntervalMilliseconds = 10000;

        // Polly-related items:
        readonly AsyncPolicyWrap asyncRetryPolicyForDatabaseTransactions;

        readonly IDIGAdapterConfiguration adapterConfiguration;
        readonly IAdapterStopTokens adapterStopTokens;
        readonly IDIGAPIHelper digAPIHelper;
        readonly IExceptionHelper exceptionHelper;
        readonly IMyAdminAPIHelper myAdminAPIHelper;
        readonly IOrchestratorServiceTracker orchestratorServiceTracker;
        readonly IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;

        /// <summary>
        /// Initializes a new instance of the <see cref="Orchestrator"/> class.
        /// </summary>
        public Orchestrator(IDIGAdapterConfiguration adapterConfiguration, IAdapterStopTokens adapterStopTokens, IDIGAPIHelper digAPIHelper, IExceptionHelper exceptionHelper, IMyAdminAPIHelper myAdminAPIHelper, IOrchestratorServiceTracker orchestratorServiceTracker, IStateMachine<DbGdaMiddlewareVersionInfo> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context)
        {
            this.adapterConfiguration = adapterConfiguration;
            this.adapterStopTokens = adapterStopTokens;
            this.digAPIHelper = digAPIHelper;
            this.exceptionHelper = exceptionHelper;
            this.myAdminAPIHelper = myAdminAPIHelper;
            this.orchestratorServiceTracker = orchestratorServiceTracker;
            this.stateMachine = stateMachine;
            this.context = context;

            // Setup a database transaction retry policy.
            asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(logger);
        }

        /// <summary>
        /// Iteratively executes the business logic until the application is stopped.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that can be used to stop the service.</param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // The adapter's shared stop signal ends this service's waits and retries as soon as the adapter begins to stop,
            // whichever service the host stops first (see IAdapterStopTokens). Everything below uses the linked token.
            using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
            var stopToken = stopTokenSource.Token;

            while (!stopToken.IsCancellationRequested)
            {
                // Handle initialization if application is not yet initialized.
                if (stateMachine.CurrentState == State.Waiting && stateMachine.IsStateReasonActive(StateReason.ApplicationNotInitialized))
                {
                    await PerformInitializationTasksAsync(stopToken);
                    continue;
                }

                // Handle connectivity restoration if database or external services are unavailable, or a login has given up.
                if (stateMachine.CurrentState == State.Waiting && (stateMachine.IsStateReasonActive(StateReason.AdapterDatabaseNotAvailable) || stateMachine.IsStateReasonActive(StateReason.DIGNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyAdminNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable) || stateMachine.IsStateReasonActive(StateReason.DIGLoginFailed) || stateMachine.IsStateReasonActive(StateReason.MyAdminLoginFailed)))
                {
                    await WaitForConnectivityRestorationAsync(stopToken);
                }

                await Task.Delay(10000, stopToken);
            }
        }

        /// <summary>
        /// Performs startup tasks.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops. It ends the logins' retries, which would otherwise outlast the host's shutdown timeout.</param>
        async Task PerformInitializationTasksAsync(CancellationToken stoppingToken)
        {
            try
            {
                // Log application start-up.
                logger.Info($"******** INITIALIZING APPLICATION - {AssemblyName} (v{AssemblyVersion})");

                // Authenticate the MyAdmin API client, but only if a service that uses it is enabled. A
                // deployment driven by device subscriptions rather than by provisioning has no MyAdmin account
                // at all, and authenticating unconditionally would strand it here: the two statements below that
                // release every other service are only reached once this method completes without throwing.
                //
                // A login that gives up (the credentials were rejected, for example) does not hold up initialisation: the
                // API's login-failed state reason is set, and the Orchestrator logs in again at the pace of the login
                // back-off (see WaitForConnectivityRestorationAsync). Holding up initialisation would stop every service,
                // including those that don't use the API, until the adapter was restarted with corrected credentials. A
                // connectivity loss is retried inside the login, as before.
                if (adapterConfiguration.RequiresMyAdmin == true)
                {
                    try
                    {
                        await myAdminAPIHelper.AuthenticateMyAdminAPIAsync(
                            adapterConfiguration.MyAdminAPIEndpoint,
                            adapterConfiguration.MyAdminUser,
                            adapterConfiguration.MyAdminPassword,
                            cancellationToken: stoppingToken);
                    }
                    catch (MyAdminLoginFailedException myAdminLoginFailedException)
                    {
                        HandleMyAdminLoginFailed(myAdminLoginFailedException);
                    }
                }
                else
                {
                    logger.Info($"Skipping MyAdmin API authentication because no MyAdmin-dependent service is enabled.");
                }

                //// Test the session expiry re-authentication policy
                //await myAdminAPIHelper.TestSessionExpiryReauthenticationAsync();

                // Authenticate with the DIG API.
                try
                {
                    await digAPIHelper.AuthenticateDIGAPIAsync(
                        adapterConfiguration.DIGAPIEndpoint,
                        adapterConfiguration.DIGUser,
                        adapterConfiguration.DIGPassword,
                        stoppingToken);
                }
                catch (DIGLoginFailedException digLoginFailedException)
                {
                    HandleDIGLoginFailed(digLoginFailedException);
                }

                // Every login has either succeeded or given up. Clear the ApplicationNotInitialized state reason so that other worker services may proceed.
                stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);

                // Let other services know that the Orchestrator has been initialized.
                orchestratorServiceTracker.OrchestratorServiceInitialized = true;

                logger.Info($"Initialization of {AssemblyName} completed.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The service is stopping: not a failure.
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"{DefaultErrorMessagePrefix}\nMESSAGE [{ex.Message}]; \nSOURCE [{ex.Source}]; \nSTACK TRACE [{ex.StackTrace}]";
                logger.Error(errorMessage);
                logger.Warn($"Initialization failed. Will retry in {ConnectivityRestorationCheckIntervalMilliseconds / 1000} seconds.");
                await Task.Delay(ConnectivityRestorationCheckIntervalMilliseconds, stoppingToken);
            }
        }

        /// <summary>
        /// Starts the current <see cref="Orchestrator"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            // Register this service with the StateMachine. Set mustPauseForDatabaseMaintenance to false as this service does not need to participate in pauses for database maintenance.
            stateMachine.RegisterService(nameof(Orchestrator), false);

            logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
            await base.StartAsync(cancellationToken);
        }

        /// <summary>
        /// Stops the current <see cref="Orchestrator"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            orchestratorServiceTracker.OrchestratorServiceInitialized = false;

            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
            return base.StopAsync(cancellationToken);
        }

        /// <summary>
        /// Repeatedly tests for connectivity until it is restored.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops.</param>
        /// <returns></returns>
        async Task WaitForConnectivityRestorationAsync(CancellationToken stoppingToken)
        {
            logger.Warn($"******** CONNECTIVITY LOST. REASON(S): '{string.Join(", ", stateMachine.GetActiveStateReasons())}'. WAITING FOR RESTORATION OF CONNECTIVITY...");

            while (stateMachine.CurrentState == State.Waiting)
            {
                // Wait for the prescribed interval between connectivity checks.
                await Task.Delay(ConnectivityRestorationCheckIntervalMilliseconds, stoppingToken);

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
                    }, new Context(), stoppingToken);
                }
                else
                {
                    // DIG, then MyAdmin, in the same pass: a login that has given up for one API must not hold up the other's
                    // restoration while it waits out its back-off. (A DIG login that keeps retrying through an outage still
                    // holds up the pass, as before.)
                    bool digReasonActive = stateMachine.IsStateReasonActive(StateReason.DIGNotAvailable) || stateMachine.IsStateReasonActive(StateReason.DIGLoginFailed);
                    bool myAdminReasonActive = stateMachine.IsStateReasonActive(StateReason.MyAdminNotAvailable) || stateMachine.IsStateReasonActive(StateReason.MyAdminLoginFailed);

                    if (digReasonActive)
                    {
                        await RestoreDIGLoginIfDueAsync(stoppingToken);
                    }

                    if (myAdminReasonActive)
                    {
                        await RestoreMyAdminLoginIfDueAsync(stoppingToken);
                    }

                    if (!digReasonActive && !myAdminReasonActive && stateMachine.IsStateReasonActive(StateReason.MyGeotabNotAvailable))
                    {
                        throw new NotSupportedException("MyGeotab API connectivity check is not implemented.");
                        // TODO (Maybe)
                        //if (await stateMachine.IsMyGeotabAccessibleAsync() == true)
                        //{
                        //    logger.Info($"******** CONNECTIVITY RESTORED.");
                        //    stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, false);
                        //}
                    }
                }
            }
        }

        /// <summary>
        /// Logs in to the DIG API to clear <see cref="StateReason.DIGNotAvailable"/> or <see cref="StateReason.DIGLoginFailed"/>,
        /// unless the helper's last login gave up less than the login back-off ago (<see cref="LoginBackoff.NextAttemptUtc"/>).
        /// The back-off is measured from the helper's last failure, whichever caller's login it was, and applies whichever of
        /// the two reasons is active: a login with rejected credentials must not be repeated every few seconds.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops.</param>
        async Task RestoreDIGLoginIfDueAsync(CancellationToken stoppingToken)
        {
            var lastLoginFailure = digAPIHelper.LoginFailure;
            if (lastLoginFailure != null && DateTime.UtcNow < LoginBackoff.NextAttemptUtc(lastLoginFailure))
            {
                return;
            }

            bool loginHadFailed = stateMachine.IsStateReasonActive(StateReason.DIGLoginFailed);
            try
            {
                await digAPIHelper.AuthenticateDIGAPIAsync(
                    adapterConfiguration.DIGAPIEndpoint,
                    adapterConfiguration.DIGUser,
                    adapterConfiguration.DIGPassword,
                    stoppingToken);

                logger.Info(loginHadFailed ? "******** DIG API LOGIN RESTORED." : "******** CONNECTIVITY RESTORED.");
                stateMachine.SetStateReason(StateReason.DIGLoginFailed, false);
                stateMachine.SetStateReason(StateReason.DIGNotAvailable, false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DIGLoginFailedException digLoginFailedException)
            {
                HandleDIGLoginFailed(digLoginFailedException);
            }
            catch (Exception ex)
            {
                logger.Warn($"DIG API connectivity check failed: {ex.Message}. Will retry in {ConnectivityRestorationCheckIntervalMilliseconds / 1000} seconds.");
            }
        }

        /// <summary>
        /// Logs in to the MyAdmin API to clear <see cref="StateReason.MyAdminNotAvailable"/> or
        /// <see cref="StateReason.MyAdminLoginFailed"/>, at the pace of the login back-off, as <see cref="RestoreDIGLoginIfDueAsync"/>
        /// does for DIG.
        /// </summary>
        /// <param name="stoppingToken">The <see cref="CancellationToken"/> that is cancelled when the service stops.</param>
        async Task RestoreMyAdminLoginIfDueAsync(CancellationToken stoppingToken)
        {
            // Only the two MyAdmin-dependent services can raise these reasons, so they should be unreachable when MyAdmin
            // is not in use. Clear them rather than re-authenticating if they ever are raised: leaving them active would hold
            // the state machine in Waiting forever, and this is their only consumer.
            if (adapterConfiguration.RequiresMyAdmin == false)
            {
                foreach (var stateReason in new[] { StateReason.MyAdminNotAvailable, StateReason.MyAdminLoginFailed })
                {
                    if (stateMachine.IsStateReasonActive(stateReason))
                    {
                        logger.Warn($"{stateReason} was set although no MyAdmin-dependent service is enabled. Clearing it, as there is nothing to reconnect to.");
                        stateMachine.SetStateReason(stateReason, false);
                    }
                }
                return;
            }

            var lastLoginFailure = myAdminAPIHelper.LoginFailure;
            if (lastLoginFailure != null && DateTime.UtcNow < LoginBackoff.NextAttemptUtc(lastLoginFailure))
            {
                return;
            }

            bool loginHadFailed = stateMachine.IsStateReasonActive(StateReason.MyAdminLoginFailed);
            try
            {
                await myAdminAPIHelper.AuthenticateMyAdminAPIAsync(
                    adapterConfiguration.MyAdminAPIEndpoint,
                    adapterConfiguration.MyAdminUser,
                    adapterConfiguration.MyAdminPassword,
                    cancellationToken: stoppingToken);

                logger.Info(loginHadFailed ? "******** MYADMIN API LOGIN RESTORED." : "******** CONNECTIVITY RESTORED.");
                stateMachine.SetStateReason(StateReason.MyAdminLoginFailed, false);
                stateMachine.SetStateReason(StateReason.MyAdminNotAvailable, false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (MyAdminLoginFailedException myAdminLoginFailedException)
            {
                HandleMyAdminLoginFailed(myAdminLoginFailedException);
            }
            catch (Exception ex)
            {
                logger.Warn($"MyAdmin API connectivity check failed: {ex.Message}. Will retry in {ConnectivityRestorationCheckIntervalMilliseconds / 1000} seconds.");
            }
        }

        /// <summary>
        /// Puts the DIG API into the login-failed state after a login of the Orchestrator's gave up: sets
        /// <see cref="StateReason.DIGLoginFailed"/>, which makes the services that use DIG skip their work and supersedes
        /// <see cref="StateReason.DIGNotAvailable"/>, and logs an Error that says what to fix and when the next login is due.
        /// </summary>
        /// <param name="exception">The login's exception.</param>
        void HandleDIGLoginFailed(DIGLoginFailedException exception)
        {
            stateMachine.SetStateReason(StateReason.DIGLoginFailed, true);
            stateMachine.SetStateReason(StateReason.DIGNotAvailable, false);
            logger.Error(BuildLoginFailedErrorMessage("DIG API", "DIGUser", "DIGPassword", exception.Cause, exception, digAPIHelper.LoginFailure));
        }

        /// <summary>
        /// Puts the MyAdmin API into the login-failed state after a login of the Orchestrator's gave up, as
        /// <see cref="HandleDIGLoginFailed"/> does for DIG.
        /// </summary>
        /// <param name="exception">The login's exception.</param>
        void HandleMyAdminLoginFailed(MyAdminLoginFailedException exception)
        {
            stateMachine.SetStateReason(StateReason.MyAdminLoginFailed, true);
            stateMachine.SetStateReason(StateReason.MyAdminNotAvailable, false);
            logger.Error(BuildLoginFailedErrorMessage("MyAdmin API", "MyAdminUser", "MyAdminPassword", exception.Cause, exception, myAdminAPIHelper.LoginFailure));
        }

        /// <summary>
        /// Builds the Error logged when a login of the Orchestrator's gives up. For rejected credentials it names the
        /// settings to check; otherwise it names the failure. Either way it gives the time of the next login.
        /// </summary>
        /// <param name="apiName">The API's name, as it appears in the message ("DIG API").</param>
        /// <param name="userSettingName">The name of the appsettings.json setting holding the API's user name.</param>
        /// <param name="passwordSettingName">The name of the appsettings.json setting holding the API's password.</param>
        /// <param name="cause">Why the login gave up.</param>
        /// <param name="exception">The login's exception, whose inner exception is the failure.</param>
        /// <param name="loginFailure">The helper's record of the failure, from which the next login is timed.</param>
        static string BuildLoginFailedErrorMessage(string apiName, string userSettingName, string passwordSettingName, LoginFailureCause cause, Exception exception, LoginFailureInfo? loginFailure)
        {
            var nextAttemptUtc = loginFailure != null
                ? LoginBackoff.NextAttemptUtc(loginFailure)
                : DateTime.UtcNow + LoginBackoff.InitialLoginRetryInterval;
            var nextAttempt = $"Next attempt at {nextAttemptUtc:yyyy-MM-dd HH:mm:ss} UTC.";

            if (cause == LoginFailureCause.CredentialsRejected)
            {
                return $"{apiName} login failed (credentials rejected or forbidden): check {userSettingName} and {passwordSettingName} in appsettings.json, and that this host may reach the {apiName}. {nextAttempt}";
            }
            var failureMessage = (exception.InnerException ?? exception).Message.TrimEnd('.', ' ');
            return $"{apiName} login failed: {failureMessage}. {nextAttempt}";
        }
    }
}
