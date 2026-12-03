using GeotabDIGAdapter;
using GeotabDIGAdapter.Services;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
// The API Adapter has a state machine and state enums with the same names, and the enclosing namespace wins over a using
// directive.
using DIGState = GeotabDIGAdapter.State;
using DIGStateMachine = GeotabDIGAdapter.IStateMachine<MyGeotabAPIAdapter.Database.Models.DbGdaMiddlewareVersionInfo>;
using DIGStateReason = GeotabDIGAdapter.StateReason;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="DIGOrchestratorStopTests"/>, and the other tests that change NLog's global configuration to capture
    /// warnings and errors as they do, one at a time. The DIG and MyAdmin helper re-login tests, which depend on the timing
    /// of concurrent calls, run in it too.
    /// </summary>
    [CollectionDefinition(nameof(DIGOrchestratorStopTestCollection), DisableParallelization = true)]
    public class DIGOrchestratorStopTestCollection
    {
    }

    /// <summary>
    /// Tests covering how the Geotab DIG Adapter's <see cref="Orchestrator"/> stops while a DIG or MyAdmin login is being
    /// retried, both at startup and while it waits for connectivity to be restored. The login retry policies allow an
    /// effectively unlimited number of attempts, so a stop that does not interrupt them waits out the host's whole shutdown
    /// timeout, and the host then fails the stop.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGOrchestratorStopTests
    {
        // Stands in for the host's shutdown timeout (30 seconds by default). Long enough that a stop which has to wait for
        // it is told apart from one that does not.
        static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

        // How long a stop that interrupts the login retry may take. It has nothing to wait for but the cancellation.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(5);

        // How long to wait for the first login attempt. The connectivity restoration loop waits 10 seconds before it tries.
        static readonly TimeSpan FirstAttemptTimeout = TimeSpan.FromSeconds(30);

        // How long to watch for another DIG login attempt after the stop. The retry's first wait is 1 second, so a login
        // that was abandoned rather than cancelled tries again within this window.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        public enum Scenario
        {
            /// <summary>The DIG login at startup, against a host that can't be resolved (the retry waits between attempts).</summary>
            DigLoginAtStartup,
            /// <summary>The DIG login that checks for restored connectivity, against a host that can't be resolved.</summary>
            DigLoginRestoringConnectivity,
            /// <summary>The MyAdmin login at startup, against a host that accepts the connection and never answers.</summary>
            MyAdminLoginAtStartup,
            /// <summary>The MyAdmin login that checks for restored connectivity, against a host that never answers.</summary>
            MyAdminLoginRestoringConnectivity,
        }

        [Theory(Timeout = 90000)]
        [InlineData(Scenario.DigLoginAtStartup)]
        [InlineData(Scenario.DigLoginRestoringConnectivity)]
        [InlineData(Scenario.MyAdminLoginAtStartup)]
        [InlineData(Scenario.MyAdminLoginRestoringConnectivity)]
        public async Task StopAsync_WhileALoginIsRetrying_EndsTheRetryAndStopsPromptly(Scenario scenario)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            bool isMyAdmin = scenario is Scenario.MyAdminLoginAtStartup or Scenario.MyAdminLoginRestoringConnectivity;
            var activeStateReason = scenario switch
            {
                Scenario.DigLoginAtStartup or Scenario.MyAdminLoginAtStartup => DIGStateReason.ApplicationNotInitialized,
                Scenario.DigLoginRestoringConnectivity => DIGStateReason.DIGNotAvailable,
                _ => DIGStateReason.MyAdminNotAvailable,
            };

            using var digHandler = new UnreachableDigHandler();
            using var httpClient = new HttpClient(digHandler);
            using var myAdminHost = new SilentHost();
            var digAPIHelper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: httpClient);
            var myAdminAPIHelper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            var stateMachine = new WaitingStateMachine(activeStateReason);
            var orchestrator = CreateOrchestrator(digAPIHelper, myAdminAPIHelper, isMyAdmin, myAdminHost.Endpoint, stateMachine);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);

            // Stop only once the first login attempt has been made, so that the stop lands inside the retry.
            var firstAttempt = isMyAdmin ? myAdminHost.FirstConnection.Task : digHandler.FirstAttemptFailed.Task;
            await firstAttempt.WaitAsync(FirstAttemptTimeout, cancellationToken);

            using var shutdownTimeoutSource = new CancellationTokenSource(ShutdownTimeout);
            var stopwatch = Stopwatch.StartNew();
            await orchestrator.StopAsync(shutdownTimeoutSource.Token);
            stopwatch.Stop();

            Assert.True(orchestrator.ExecuteTask!.IsCompleted, $"The Orchestrator was still running when StopAsync returned after {stopwatch.Elapsed.TotalSeconds:0.0} seconds: the login retry ignored the stop.");
            Assert.True(stopwatch.Elapsed < PromptStopLimit, $"StopAsync took {stopwatch.Elapsed.TotalSeconds:0.0} seconds; a stop that interrupts the login retry should take less than {PromptStopLimit.TotalSeconds:0} seconds.");
            // Canceled, not RanToCompletion: at startup, a DIG login that returned as if it had succeeded would end the
            // Orchestrator normally. In the restoration cases the loop ends Canceled either way; the cleared-reason check
            // below is what guards those.
            Assert.True(orchestrator.ExecuteTask.IsCanceled, $"The Orchestrator ended as {orchestrator.ExecuteTask.Status}, not Canceled: {orchestrator.ExecuteTask.Exception?.GetBaseException().Message}");
            // The Orchestrator logs nothing at Warn or above but what start-up logs: nothing for the login at startup (a
            // login that failed instead of retrying would log "Initialization failed"), and the one "connectivity lost"
            // warning when the restoration loop starts. A stop is neither a failed login nor a failed connectivity check.
            // (The helpers' resilience policies still log a warning pair at the stop; that is not checked here.)
            if (activeStateReason == DIGStateReason.ApplicationNotInitialized)
            {
                Assert.Empty(logCapture.Events);
            }
            else
            {
                var onlyEvent = Assert.Single(logCapture.Events);
                Assert.StartsWith("Warn|******** CONNECTIVITY LOST.", onlyEvent);
            }
            // No login was treated as successful during the stop.
            Assert.Equal(0, stateMachine.StateReasonsCleared);

            if (!isMyAdmin)
            {
                // The login was cancelled, not abandoned to retry on its own.
                int attemptsAtStop = digHandler.AttemptCount;
                await Task.Delay(NoFurtherAttemptWindow, cancellationToken);
                Assert.Equal(attemptsAtStop, digHandler.AttemptCount);
            }
        }

        static Orchestrator CreateOrchestrator(IDIGAPIHelper digAPIHelper, IMyAdminAPIHelper myAdminAPIHelper, bool requiresMyAdmin, string myAdminEndpoint, DIGStateMachine stateMachine)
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
                new AdapterStopTokens(),
                digAPIHelper,
                Mock.Of<IExceptionHelper>(),
                myAdminAPIHelper,
                Mock.Of<IOrchestratorServiceTracker>(),
                stateMachine,
                Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>());
        }

        /// <summary>
        /// Fails every request as an unresolvable DIG host does, which the DIG retry policy retries.
        /// </summary>
        sealed class UnreachableDigHandler : HttpMessageHandler
        {
            int attemptCount;

            public int AttemptCount => Volatile.Read(ref attemptCount);

            public TaskCompletionSource FirstAttemptFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref attemptCount);
                FirstAttemptFailed.TrySetResult();
                throw new HttpRequestException("No such host is known. (dig.test.local:443)");
            }
        }

        /// <summary>
        /// A loopback host that accepts every connection and never sends a byte, so a request to it waits until its own
        /// timeout or its cancellation.
        /// </summary>
        sealed class SilentHost : IDisposable
        {
            readonly TcpListener listener = new(IPAddress.Loopback, 0);
            readonly List<Socket> connections = new();
            readonly CancellationTokenSource stop = new();

            public SilentHost()
            {
                listener.Start();
                _ = AcceptAsync();
            }

            public string Endpoint => $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v2/MyAdminApi.ashx";

            public TaskCompletionSource FirstConnection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task AcceptAsync()
            {
                try
                {
                    while (true)
                    {
                        var socket = await listener.AcceptSocketAsync(stop.Token);
                        lock (connections)
                        {
                            connections.Add(socket);
                        }
                        FirstConnection.TrySetResult();
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
                lock (connections)
                {
                    foreach (var socket in connections)
                    {
                        socket.Dispose();
                    }
                }
                stop.Dispose();
            }
        }

        /// <summary>
        /// Captures the warnings and errors logged by the <see cref="Orchestrator"/>'s own logger (not the helpers') until
        /// disposed.
        /// </summary>
        sealed class OrchestratorLogCapture : IDisposable
        {
            readonly LoggingConfiguration configuration;
            readonly LoggingRule rule;
            readonly MemoryTarget target;

            public OrchestratorLogCapture()
            {
                target = new MemoryTarget($"{nameof(OrchestratorLogCapture)}{Guid.NewGuid():N}") { Layout = "${level}|${message}" };
                rule = new LoggingRule(typeof(Orchestrator).FullName, NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target);
                configuration = LogManager.Configuration ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                // Insert the rule first, so that no final rule in the existing configuration can stop it from seeing an event.
                configuration.LoggingRules.Insert(0, rule);
                LogManager.Configuration = configuration;
            }

            public IList<string> Events => target.Logs;

            public void Dispose()
            {
                configuration.LoggingRules.Remove(rule);
                configuration.RemoveTarget(target.Name);
                LogManager.Configuration = configuration;
            }
        }

        /// <summary>
        /// A state machine that stays in <see cref="DIGState.Waiting"/> for one <see cref="DIGStateReason"/>: the login at
        /// startup for <see cref="DIGStateReason.ApplicationNotInitialized"/>, and the connectivity check for the others.
        /// </summary>
        sealed class WaitingStateMachine : DIGStateMachine
        {
            readonly DIGStateReason activeStateReason;
            int stateReasonsCleared;

            public WaitingStateMachine(DIGStateReason activeStateReason)
            {
                this.activeStateReason = activeStateReason;
            }

            /// <summary>How many times a state reason was cleared. In these scenarios the Orchestrator clears one only after a successful login.</summary>
            public int StateReasonsCleared => Volatile.Read(ref stateReasonsCleared);

            public DIGState CurrentState => DIGState.Waiting;
            public string Id => "test";
            public IReadOnlyCollection<DIGStateReason> GetActiveStateReasons() => new[] { activeStateReason };
            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;
            public string GetServicesNotYetRegistered() => string.Empty;
            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();
            public void HandleException(Exception exception, NLogLogLevelName logLevel) { }
            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(true);
            public bool IsStateReasonActive(DIGStateReason stateReason) => stateReason == activeStateReason;
            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }
            public void SetStateReason(DIGStateReason stateReason, bool isActive)
            {
                if (!isActive)
                {
                    Interlocked.Increment(ref stateReasonsCleared);
                }
            }
            public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
        }
    }
}
