using GeotabDIGAdapter;
using GeotabDIGAdapter.Services;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI.DIGAPIHelperLoginFailedTests;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;
// The API Adapter has a state machine and state enums with the same names, and the enclosing namespace wins over a using
// directive.
using DIGStateMachine = GeotabDIGAdapter.StateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using IDIGStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering what the Geotab DIG Adapter's <see cref="Orchestrator"/> does when a login gives up. At startup, the
    /// API's login-failed state reason is set and initialisation completes, so that the services that don't use the API
    /// run. While a login-failed or not-available reason is active, the Orchestrator logs in again only once the login
    /// back-off has passed, measured from the helper's last failure. A login that gives up sets the login-failed reason,
    /// clears the not-available one, and logs an Error that says what to fix and when the next login is due; a login that
    /// succeeds clears both.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGOrchestratorLoginFailedTests
    {
        // How long initialisation may take. Each login under test is answered at once.
        static readonly TimeSpan InitialisationTimeout = TimeSpan.FromSeconds(15);

        // The restoration loop waits 10 seconds before each pass. Long enough for one pass, short of a second.
        static readonly TimeSpan OnePassWindow = TimeSpan.FromSeconds(14);

        // How long a stop may take. Nothing under test waits for anything but the stop.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(5);

        public enum Api
        {
            DIG,
            MyAdmin,
        }

        static Orchestrator CreateOrchestrator(IDIGAPIHelper digAPIHelper, IMyAdminAPIHelper myAdminAPIHelper, bool requiresMyAdmin, string myAdminEndpoint, IDIGStateMachine stateMachine, IOrchestratorServiceTracker orchestratorServiceTracker, AdapterStopTokens adapterStopTokens)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.SetupGet(c => c.RequiresMyAdmin).Returns(requiresMyAdmin);
            configuration.SetupGet(c => c.MyAdminAPIEndpoint).Returns(myAdminEndpoint);
            configuration.SetupGet(c => c.MyAdminUser).Returns("user");
            configuration.SetupGet(c => c.MyAdminPassword).Returns("password");
            configuration.SetupGet(c => c.DIGAPIEndpoint).Returns("https://dig.test.local");
            configuration.SetupGet(c => c.DIGUser).Returns("user");
            configuration.SetupGet(c => c.DIGPassword).Returns("password");

            return new Orchestrator(
                configuration.Object,
                adapterStopTokens,
                digAPIHelper,
                Mock.Of<IExceptionHelper>(),
                myAdminAPIHelper,
                orchestratorServiceTracker,
                stateMachine,
                Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>());
        }

        /// <summary>
        /// A real state machine, past initialisation unless <paramref name="initialised"/> is false, with the given reasons active.
        /// </summary>
        static DIGStateMachine CreateStateMachine(bool initialised, params DIGStateReason[] activeStateReasons)
        {
            var stateMachine = new DIGStateMachine(Mock.Of<IDIGAdapterConfiguration>(), Array.Empty<ServiceOptions>());
            if (initialised)
            {
                stateMachine.SetStateReason(DIGStateReason.ApplicationNotInitialized, false);
            }
            foreach (var stateReason in activeStateReasons)
            {
                stateMachine.SetStateReason(stateReason, true);
            }
            return stateMachine;
        }

        static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"Timed out after {timeout.TotalSeconds:0} seconds waiting for {what}.");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }

        static async Task StopAsync(Orchestrator orchestrator)
        {
            using var stopTimeoutSource = new CancellationTokenSource(PromptStopLimit);
            await orchestrator.StopAsync(stopTimeoutSource.Token);
            Assert.True(orchestrator.ExecuteTask!.IsCompleted, "The Orchestrator was still running after StopAsync returned.");
        }

        /// <summary>
        /// A mocked DIG helper whose <see cref="IDIGAPIHelper.LoginFailure"/> is <paramref name="loginFailure"/> and whose
        /// login succeeds, recording each call.
        /// </summary>
        static Mock<IDIGAPIHelper> CreateDigHelperMock(LoginFailureInfo loginFailure, TaskCompletionSource loginCalled)
        {
            var digAPIHelper = new Mock<IDIGAPIHelper>();
            digAPIHelper.SetupGet(helper => helper.LoginFailure).Returns(loginFailure);
            digAPIHelper
                .Setup(helper => helper.AuthenticateDIGAPIAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    loginCalled.TrySetResult();
                    return Task.CompletedTask;
                });
            return digAPIHelper;
        }

        [Theory(Timeout = 60000)]
        [InlineData(Api.DIG, LoginFailureCause.CredentialsRejected)]
        [InlineData(Api.DIG, LoginFailureCause.Other)]
        [InlineData(Api.MyAdmin, LoginFailureCause.CredentialsRejected)]
        [InlineData(Api.MyAdmin, LoginFailureCause.Other)]
        public async Task Startup_WhenALoginGivesUp_SetsItsLoginFailedReason_LogsTheError_AndCompletesInitialisation(Api api, LoginFailureCause cause)
        {
            // A rejected MyAdmin password must not stop telemetry, nor a rejected DIG password stop provisioning: the other
            // API's login goes ahead and initialisation completes. The Error names the settings to check for rejected
            // credentials, and the failure otherwise, and gives the time of the next login.
            using var digHandler = new LoginFailedDigHandler
            {
                FirstLogin = api != Api.DIG ? LoginFailedDigHandler.Login.Succeed
                    : cause == LoginFailureCause.CredentialsRejected ? LoginFailedDigHandler.Login.Unauthorized : LoginFailedDigHandler.Login.SucceedWithoutJson,
            };
            using var myAdminStandIn = new MyAdminStandIn
            {
                FirstAuth = api != Api.MyAdmin ? MyAdminStandIn.Behaviour.Succeed
                    : cause == LoginFailureCause.CredentialsRejected ? MyAdminStandIn.Behaviour.RejectLogin : MyAdminStandIn.Behaviour.SessionExpired,
            };
            var digAPIHelper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(digHandler));
            var myAdminAPIHelper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            var stateMachine = CreateStateMachine(initialised: false);
            var orchestratorServiceTracker = new Mock<IOrchestratorServiceTracker>();
            orchestratorServiceTracker.SetupProperty(tracker => tracker.OrchestratorServiceInitialized);
            using var adapterStopTokens = new AdapterStopTokens();
            var orchestrator = CreateOrchestrator(digAPIHelper, myAdminAPIHelper, requiresMyAdmin: true, myAdminStandIn.Endpoint, stateMachine, orchestratorServiceTracker.Object, adapterStopTokens);
            using var logCapture = new DIGStopLogCapture(typeof(Orchestrator).FullName);

            await orchestrator.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await WaitUntilAsync(() => !stateMachine.IsStateReasonActive(DIGStateReason.ApplicationNotInitialized), InitialisationTimeout, "initialisation to complete");

                var failedReason = api == Api.DIG ? DIGStateReason.DIGLoginFailed : DIGStateReason.MyAdminLoginFailed;
                Assert.Equal([failedReason], stateMachine.GetActiveStateReasons());
                Assert.True(orchestratorServiceTracker.Object.OrchestratorServiceInitialized);
                Assert.Equal(api != Api.DIG, digAPIHelper.DIGAPIIsAuthenticated);
                Assert.Equal(api != Api.MyAdmin, myAdminAPIHelper.MyAdminAPIIsAuthenticated);
                Assert.Equal(1, digHandler.LoginCount);
                Assert.Equal(1, myAdminStandIn.AuthCount);

                var loginFailure = api == Api.DIG ? digAPIHelper.LoginFailure : myAdminAPIHelper.LoginFailure;
                var apiName = api == Api.DIG ? "DIG API" : "MyAdmin API";
                var expectedStart = cause == LoginFailureCause.CredentialsRejected
                    ? $"Error|{apiName} login failed (credentials rejected or forbidden): check {(api == Api.DIG ? "DIGUser and DIGPassword" : "MyAdminUser and MyAdminPassword")} in appsettings.json, and that this host may reach the {apiName}."
                    : $"Error|{apiName} login failed: ";
                var expectedEnd = $"Next attempt at {LoginBackoff.NextAttemptUtc(loginFailure):yyyy-MM-dd HH:mm:ss} UTC.";
                var errors = logCapture.Events.Where(logEvent => logEvent.StartsWith("Error|")).ToList();
                var error = Assert.Single(errors);
                Assert.StartsWith(expectedStart, error);
                Assert.EndsWith(expectedEnd, error);
            }
            finally
            {
                await StopAsync(orchestrator);
            }
        }

        [Theory(Timeout = 60000)]
        [InlineData(DIGStateReason.DIGNotAvailable)]
        [InlineData(DIGStateReason.DIGLoginFailed)]
        public async Task Restoration_BeforeTheBackoffHasPassed_DoesNotLogIn_WhicheverReasonIsActive(DIGStateReason activeStateReason)
        {
            // The helper's last login gave up just now, so the next is due in a minute. A not-available reason raised
            // meanwhile (by a plain outage) must not bring the login forward: the back-off applies whichever reason is active.
            var loginCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var digAPIHelper = CreateDigHelperMock(new LoginFailureInfo(LoginFailureCause.CredentialsRejected, 1, DateTime.UtcNow), loginCalled);
            var stateMachine = CreateStateMachine(initialised: true, activeStateReason);
            using var adapterStopTokens = new AdapterStopTokens();
            var orchestrator = CreateOrchestrator(digAPIHelper.Object, Mock.Of<IMyAdminAPIHelper>(), requiresMyAdmin: false, "https://myadmin.test.local", stateMachine, Mock.Of<IOrchestratorServiceTracker>(), adapterStopTokens);

            await orchestrator.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await Task.Delay(OnePassWindow, TestContext.Current.CancellationToken);

                Assert.False(loginCalled.Task.IsCompleted, "The Orchestrator logged in before the back-off had passed.");
                Assert.Equal([activeStateReason], stateMachine.GetActiveStateReasons());
            }
            finally
            {
                await StopAsync(orchestrator);
            }
        }

        [Fact(Timeout = 60000)]
        public async Task Restoration_OnceTheBackoffHasPassed_LogsIn_AndASuccessClearsBothReasons()
        {
            // The helper's last login gave up two minutes ago, and the first wait is one minute, so the next pass logs in.
            var loginCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var digAPIHelper = CreateDigHelperMock(new LoginFailureInfo(LoginFailureCause.CredentialsRejected, 1, DateTime.UtcNow.AddMinutes(-2)), loginCalled);
            var stateMachine = CreateStateMachine(initialised: true, DIGStateReason.DIGLoginFailed, DIGStateReason.DIGNotAvailable);
            using var adapterStopTokens = new AdapterStopTokens();
            var orchestrator = CreateOrchestrator(digAPIHelper.Object, Mock.Of<IMyAdminAPIHelper>(), requiresMyAdmin: false, "https://myadmin.test.local", stateMachine, Mock.Of<IOrchestratorServiceTracker>(), adapterStopTokens);

            await orchestrator.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await loginCalled.Task.WaitAsync(OnePassWindow, TestContext.Current.CancellationToken);
                await WaitUntilAsync(() => stateMachine.GetActiveStateReasons().Count == 0, TimeSpan.FromSeconds(5), "both reasons to be cleared");
            }
            finally
            {
                await StopAsync(orchestrator);
            }
        }

        [Fact(Timeout = 60000)]
        public async Task Restoration_WhoseLoginIsRejected_SwitchesToLoginFailed_LogsTheError_AndWaitsForTheBackoff()
        {
            // DIG was not available, and the login that checks for its return is rejected. The not-available reason gives
            // way to the login-failed one, and the next login waits for the back-off rather than coming 10 seconds later.
            using var digHandler = new LoginFailedDigHandler { FirstLogin = LoginFailedDigHandler.Login.Unauthorized, LaterLogin = LoginFailedDigHandler.Login.Unauthorized };
            var digAPIHelper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(digHandler));
            var stateMachine = CreateStateMachine(initialised: true, DIGStateReason.DIGNotAvailable);
            using var adapterStopTokens = new AdapterStopTokens();
            var orchestrator = CreateOrchestrator(digAPIHelper, Mock.Of<IMyAdminAPIHelper>(), requiresMyAdmin: false, "https://myadmin.test.local", stateMachine, Mock.Of<IOrchestratorServiceTracker>(), adapterStopTokens);
            using var logCapture = new DIGStopLogCapture(typeof(Orchestrator).FullName);

            await orchestrator.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await WaitUntilAsync(() => digHandler.LoginCount == 1 && stateMachine.IsStateReasonActive(DIGStateReason.DIGLoginFailed), OnePassWindow, "the first restoration login to be rejected");
                Assert.Equal([DIGStateReason.DIGLoginFailed], stateMachine.GetActiveStateReasons());
                Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Error|DIG API login failed (credentials rejected or forbidden)"));

                // The next pass comes 10 seconds later; the back-off is a minute.
                await Task.Delay(OnePassWindow, TestContext.Current.CancellationToken);

                Assert.Equal(1, digHandler.LoginCount);
                Assert.Equal([DIGStateReason.DIGLoginFailed], stateMachine.GetActiveStateReasons());
            }
            finally
            {
                await StopAsync(orchestrator);
            }
        }

        [Fact(Timeout = 60000)]
        public async Task Restoration_OfMyAdminLoginFailed_WithoutAMyAdminDependentService_ClearsTheReason_WithoutALogin()
        {
            // As for MyAdminNotAvailable: only the MyAdmin-dependent services can raise it, and leaving it active with none
            // enabled would hold the state machine in Waiting forever.
            var myAdminAPIHelper = new Mock<IMyAdminAPIHelper>();
            var stateMachine = CreateStateMachine(initialised: true, DIGStateReason.MyAdminLoginFailed);
            using var adapterStopTokens = new AdapterStopTokens();
            var orchestrator = CreateOrchestrator(Mock.Of<IDIGAPIHelper>(), myAdminAPIHelper.Object, requiresMyAdmin: false, "https://myadmin.test.local", stateMachine, Mock.Of<IOrchestratorServiceTracker>(), adapterStopTokens);
            using var logCapture = new DIGStopLogCapture(typeof(Orchestrator).FullName);

            await orchestrator.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                await WaitUntilAsync(() => !stateMachine.IsStateReasonActive(DIGStateReason.MyAdminLoginFailed), OnePassWindow, "the reason to be cleared");

                myAdminAPIHelper.Verify(helper => helper.AuthenticateMyAdminAPIAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith($"Warn|{nameof(DIGStateReason.MyAdminLoginFailed)} was set although no MyAdmin-dependent service is enabled."));
            }
            finally
            {
                await StopAsync(orchestrator);
            }
        }
    }
}
