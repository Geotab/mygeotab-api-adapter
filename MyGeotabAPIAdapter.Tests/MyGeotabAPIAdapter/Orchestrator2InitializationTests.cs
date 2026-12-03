#nullable enable
using Geotab.Checkmate;
using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="Orchestrator2InitializationTests"/> on its own, because its tests change NLog's global configuration
    /// to capture the Orchestrator's warnings and errors.
    /// </summary>
    [CollectionDefinition(nameof(Orchestrator2InitializationTestCollection), DisableParallelization = true)]
    public class Orchestrator2InitializationTestCollection
    {
    }

    /// <summary>
    /// Tests covering the MyGeotab API Adapter's <see cref="Orchestrator2"/> initialization: the MyGeotab login at startup
    /// and its retry. A failure of the initialization must reach the Orchestrator rather than escape as an unhandled
    /// exception that ends the process, and a stop requested while the login is being retried must end the retry rather
    /// than leave it running on its own. The same goes for the rest of the initialization (the MyGeotab version check and
    /// its database step) and for the waits and checks of connectivity restoration.
    /// </summary>
    [Collection(nameof(Orchestrator2InitializationTestCollection))]
    public class Orchestrator2InitializationTests
    {
        // Stands in for the host's shutdown timeout (30 seconds by default). Long enough that a stop which has to wait for
        // it is told apart from one that does not.
        static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

        // How long a stop that interrupts the login may take. It has nothing to wait for but the cancellation.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(5);

        // How long to wait for the first login attempt, or for the first check of connectivity restoration, which comes
        // after a 10-second wait.
        static readonly TimeSpan FirstAttemptTimeout = TimeSpan.FromSeconds(30);

        // How long to watch, after the stop, for another login attempt. The retry's first wait is 1 second, so a login that
        // was abandoned rather than cancelled tries again within this window.
        static readonly TimeSpan AfterStopWindow = TimeSpan.FromSeconds(2);

        // How long to wait, after the stop, for the client to close the connection of a login request that was in flight.
        // A cancelled request does not close it at once: the host never completes the TLS handshake, so the connection is
        // still being established, and .NET's SocketsHttpHandler keeps a cancelled request's pending connection attempt for
        // 5 seconds by default (PendingConnectionTimeoutOnRequestCompletion) before cancelling it too. A request that was
        // abandoned rather than cancelled keeps the connection open until the MyGeotab API's own 30-second timeout.
        static readonly TimeSpan InFlightRequestCloseWindow = TimeSpan.FromSeconds(10);

        // How long to watch for an unhandled exception after a failed login.
        static readonly TimeSpan FailureObservationWindow = TimeSpan.FromSeconds(3);

        // How long to wait for a failed initialization to be tried again. The Orchestrator waits 10 seconds after a failure.
        static readonly TimeSpan InitializationRetryTimeout = TimeSpan.FromSeconds(15);

        // How long to watch, after the stop, for another attempt of a database step. The database retry's first wait is 2 to
        // 5 seconds, so a step that was abandoned rather than cancelled tries again within this window.
        static readonly TimeSpan DatabaseAfterStopWindow = TimeSpan.FromSeconds(6);

        // How long to let a test's first attempt settle before the stop, so that the stop lands in what follows it: a retry's
        // wait, or the attempt itself when it never ends.
        static readonly TimeSpan BeforeStopDelay = TimeSpan.FromMilliseconds(300);

        public enum LoginScenario
        {
            /// <summary>The MyGeotab host closes every connection at once, so each attempt fails and the retry waits before the next.</summary>
            RetryWaitingBetweenAttempts,
            /// <summary>The MyGeotab host accepts the connection and never answers, so the attempt is in flight when the stop comes.</summary>
            AttemptInFlight,
        }

        [Fact(Timeout = 60000)]
        public async Task ExecuteAsync_WhenTheLoginFailsWithAnExceptionThatIsNotRetried_DoesNotThrowItUnhandled()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var myGeotabAPIHelper = FailingMyGeotabAPIHelper.Create();
            var configuration = CreateConfiguration("127.0.0.1:1").Object;
            var stateMachine = CreateStateMachine(configuration, myGeotabAPIHelper);
            var orchestratorServiceTracker = new OrchestratorServiceTracker();
            var orchestrator = new TestableOrchestrator2(configuration, myGeotabAPIHelper, orchestratorServiceTracker, stateMachine);
            var proxy = (FailingMyGeotabAPIHelper)(object)myGeotabAPIHelper;
            using var logCapture = new OrchestratorLogCapture();

            // An exception thrown from an async void method goes to the SynchronizationContext that was current when the
            // method started; with none, it is thrown on the thread pool and ends the process. Run ExecuteAsync under a
            // context that records such exceptions instead, so that the test fails rather than the test host crashing.
            var context = new ExceptionRecordingSynchronizationContext();
            using var stoppingTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                Task executeTask = await context.RunAsync(() => orchestrator.RunExecuteAsync(stoppingTokenSource.Token));

                await proxy.FirstLoginAttempted.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
                await Task.Delay(FailureObservationWindow, cancellationToken);

                Assert.True(context.Exceptions.IsEmpty, $"The login failure was thrown unhandled from the Orchestrator's initialization, which ends the process: {string.Join(" | ", context.Exceptions)}");
                Assert.False(orchestratorServiceTracker.OrchestratorServiceInitialized, "The Orchestrator reported itself initialized although the login failed.");

                // The Orchestrator logs the failure and that it will try again.
                Assert.Collection(logCapture.Events.ToArray(),
                    logged =>
                    {
                        Assert.StartsWith("Error|", logged);
                        Assert.Contains("An exception occurred while attempting to authenticate the MyGeotab API.", logged);
                        // The cause, in the inner exception, is logged too: nothing else logs a failure that is not retried.
                        Assert.Contains("DbUnavailableException: simulated", logged);
                    },
                    logged => Assert.Equal("Warn|Initialization failed. Will retry in 10 seconds.", logged));
                Assert.Equal(1, proxy.LoginAttempts);

                // The initialization is tried again after the wait, and fails the same way.
                Assert.True(await WaitUntilAsync(() => proxy.LoginAttempts >= 2, InitializationRetryTimeout, cancellationToken), $"The Orchestrator did not try the login again within {InitializationRetryTimeout.TotalSeconds:0} seconds of the failed initialization.");
                Assert.True(await WaitUntilAsync(() => logCapture.Events.Count >= 4, PromptStopLimit, cancellationToken), $"The second failed initialization was not logged: {string.Join(" | ", logCapture.Events)}");
                Assert.False(orchestratorServiceTracker.OrchestratorServiceInitialized, "The Orchestrator reported itself initialized although the login failed again.");

                // A stop during the wait that follows the failure ends the Orchestrator promptly.
                var stopwatch = Stopwatch.StartNew();
                await stoppingTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => executeTask.WaitAsync(ShutdownTimeout, cancellationToken));
                stopwatch.Stop();

                Assert.True(executeTask.IsCompleted, $"The Orchestrator was still running {stopwatch.Elapsed.TotalSeconds:0.0} seconds after the stop: the wait after the failed initialization ignored the stop.");
                Assert.True(stopwatch.Elapsed < PromptStopLimit, $"The stop took {stopwatch.Elapsed.TotalSeconds:0.0} seconds; a stop that interrupts the wait should take less than {PromptStopLimit.TotalSeconds:0} seconds.");
                Assert.True(executeTask.IsCanceled, $"The Orchestrator ended as {executeTask.Status}, not Canceled: {executeTask.Exception?.GetBaseException().Message}");
                Assert.True(context.Exceptions.IsEmpty, $"An exception was thrown unhandled from the Orchestrator: {string.Join(" | ", context.Exceptions)}");
                Assert.True(logCapture.Events.Count == 4, $"The Orchestrator logged more than the two failed initializations: {string.Join(" | ", logCapture.Events)}");
            }
            finally
            {
                // Stop the Orchestrator even when an assertion above fails, so that it doesn't carry on failing and logging
                // into the tests that follow.
                await stoppingTokenSource.CancelAsync();
            }
        }

        [Theory(Timeout = 90000)]
        [InlineData(LoginScenario.RetryWaitingBetweenAttempts)]
        [InlineData(LoginScenario.AttemptInFlight)]
        public async Task StopAsync_DuringTheMyGeotabLogin_EndsTheLoginAndStopsPromptly(LoginScenario scenario)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var myGeotabHost = new LoopbackMyGeotabHost(closeAtOnce: scenario == LoginScenario.RetryWaitingBetweenAttempts);
            var myGeotabAPIHelper = new MyGeotabAPIHelper(new ExceptionHelper());
            var configuration = CreateConfiguration(myGeotabHost.Server).Object;
            var stateMachine = CreateStateMachine(configuration, myGeotabAPIHelper);
            var orchestratorServiceTracker = new OrchestratorServiceTracker();
            var orchestrator = new TestableOrchestrator2(configuration, myGeotabAPIHelper, orchestratorServiceTracker, stateMachine);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);

            // Stop only once the first login attempt has reached the host, so that the stop lands inside the login: in the
            // retry's wait after the failed attempt, or during the attempt that the host never answers.
            await myGeotabHost.FirstConnection.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);

            int connectionsAtStop = myGeotabHost.ConnectionCount;
            // Read before the stop: StopAsync itself resets the flag.
            bool initializedAtStop = orchestratorServiceTracker.OrchestratorServiceInitialized;
            using var shutdownTimeoutSource = new CancellationTokenSource(ShutdownTimeout);
            var stopwatch = Stopwatch.StartNew();
            await orchestrator.StopAsync(shutdownTimeoutSource.Token);
            stopwatch.Stop();

            Assert.True(orchestrator.ExecuteTask!.IsCompleted, $"The Orchestrator was still running when StopAsync returned after {stopwatch.Elapsed.TotalSeconds:0.0} seconds: the login ignored the stop.");
            Assert.True(stopwatch.Elapsed < PromptStopLimit, $"StopAsync took {stopwatch.Elapsed.TotalSeconds:0.0} seconds; a stop that interrupts the login should take less than {PromptStopLimit.TotalSeconds:0} seconds.");
            Assert.True(orchestrator.ExecuteTask.IsCanceled, $"The Orchestrator ended as {orchestrator.ExecuteTask.Status}, not Canceled: {orchestrator.ExecuteTask.Exception?.GetBaseException().Message}");
            // Nothing at Warn or above from the Orchestrator, before or during the stop: the login neither failed outright
            // (which would mean the stop did not land inside it) nor was the stop treated as a failed initialization. The
            // capture covers the Orchestrator's own logger only; the MyGeotab retry policy logs its retries as warnings.
            Assert.Empty(logCapture.Events);
            Assert.False(initializedAtStop, "The Orchestrator reported itself initialized although the login never succeeded.");

            // The login was cancelled, not abandoned to carry on by itself after the service stopped.
            if (scenario == LoginScenario.RetryWaitingBetweenAttempts)
            {
                await Task.Delay(AfterStopWindow, cancellationToken);
                Assert.True(myGeotabHost.ConnectionCount == connectionsAtStop, $"The login made {myGeotabHost.ConnectionCount - connectionsAtStop} more attempt(s) after the service stopped: its retry was abandoned, not cancelled.");
            }
            else
            {
                bool closed = await myGeotabHost.AllConnectionsClosedByClientAsync(InFlightRequestCloseWindow, cancellationToken);
                Assert.True(closed, $"The login's request was still open {InFlightRequestCloseWindow.TotalSeconds:0} seconds after the service stopped: it was abandoned, not cancelled.");
            }
        }

        [Theory(Timeout = 60000)]
        [InlineData(RestorationScenario.StopDuringTheWait)]
        [InlineData(RestorationScenario.StopDuringTheCheck)]
        public async Task StopAsync_WhileWaitingForMyGeotabConnectivityToBeRestored_StopsPromptly(RestorationScenario scenario)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var checkStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var myGeotabAPI = new Mock<IApi>();
            myGeotabAPI.Setup(api => api.CallAsync<VersionInformation>("GetVersionInformation", It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .Returns((string _, object _, CancellationToken token) => WaitUntilCancelledAsync(token, checkStarted));
            var myGeotabAPIHelper = new MyGeotabAPIHelper(new ExceptionHelper()) { MyGeotabAPI = myGeotabAPI.Object };
            var configuration = CreateConfiguration("127.0.0.1:1").Object;
            var stateMachine = CreateStateMachine(configuration, myGeotabAPIHelper);
            // Initialized, and MyGeotab has since become unavailable.
            stateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
            stateMachine.SetStateReason(StateReason.MyGeotabNotAvailable, true);
            var orchestrator = new TestableOrchestrator2(configuration, myGeotabAPIHelper, new OrchestratorServiceTracker(), stateMachine);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);

            CancellationToken checkToken = default;
            if (scenario == RestorationScenario.StopDuringTheWait)
            {
                // The restoration loop has begun once it has logged the loss of connectivity. Its first check comes 10 seconds later.
                Assert.True(await WaitUntilAsync(() => logCapture.Events.Count > 0, PromptStopLimit, cancellationToken), "The Orchestrator did not start waiting for connectivity to be restored.");
            }
            else
            {
                // The check is a MyGeotab call that never returns.
                checkToken = await checkStarted.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
            }
            await Task.Delay(BeforeStopDelay, cancellationToken);

            var elapsed = await StopAndMeasureAsync(orchestrator);

            AssertStoppedPromptly(orchestrator, elapsed);
            // A stop is not a failed connectivity check: the one warning is the one the restoration loop logs when it starts.
            var onlyEvent = Assert.Single(logCapture.Events);
            Assert.StartsWith("Warn|******** CONNECTIVITY LOST.", onlyEvent);
            if (scenario == RestorationScenario.StopDuringTheWait)
            {
                Assert.False(checkStarted.Task.IsCompleted, "The connectivity check ran although the stop came during the wait before it.");
            }
            else
            {
                Assert.True(checkToken.IsCancellationRequested, "The connectivity check's MyGeotab call was not cancelled by the stop: it was abandoned to carry on by itself.");
            }
        }

        [Fact(Timeout = 60000)]
        public async Task StopAsync_DuringTheMyGeotabVersionCheckAtStartup_EndsTheCheckAndStopsPromptly()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var myGeotabAPIHelper = StubMyGeotabAPIHelper.Create();
            var stub = (StubMyGeotabAPIHelper)(object)myGeotabAPIHelper;
            var stateMachine = new RecordingStateMachine(StateReason.ApplicationNotInitialized);
            var orchestratorServiceTracker = new OrchestratorServiceTracker();
            var orchestrator = new TestableOrchestrator2(CreateConfiguration("127.0.0.1:1").Object, myGeotabAPIHelper, orchestratorServiceTracker, stateMachine);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);

            // The login succeeds; the version check that follows it never returns.
            var versionCheckToken = await stub.VersionInformationRequested.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
            await Task.Delay(BeforeStopDelay, cancellationToken);
            Assert.False(orchestratorServiceTracker.OrchestratorServiceInitialized, "The Orchestrator reported itself initialized before its version check had returned.");

            var elapsed = await StopAndMeasureAsync(orchestrator);

            AssertStoppedPromptly(orchestrator, elapsed);
            Assert.True(versionCheckToken.IsCancellationRequested, "The version check was not cancelled by the stop: it was abandoned to carry on by itself.");
            Assert.True(stateMachine.HandledExceptions.IsEmpty, $"The stop was handed to the state machine as an exception: {stateMachine.DescribeHandledExceptions()}");
            Assert.Empty(logCapture.Events);
            Assert.True(stateMachine.IsStateReasonActive(StateReason.ApplicationNotInitialized), "The Orchestrator cleared ApplicationNotInitialized although its initialization never finished.");
        }

        [Fact(Timeout = 60000)]
        public async Task StopAsync_WhileTheDatabaseStepOfTheVersionCheckIsRetrying_StopsPromptlyWithoutAFatalError()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var myGeotabAPI = new Mock<IApi>();
            myGeotabAPI.SetupGet(api => api.Database).Returns("database");
            myGeotabAPI.SetupGet(api => api.Server).Returns("127.0.0.1:1");
            var myGeotabAPIHelper = StubMyGeotabAPIHelper.Create();
            var stub = (StubMyGeotabAPIHelper)(object)myGeotabAPIHelper;
            stub.Api = myGeotabAPI.Object;
            // Values throughout: a null Application fails before the database step, and a null branch fails inside it, and
            // either would end the step for a reason other than the stop.
            stub.GetVersionInformation = _ => Task.FromResult(new VersionInformation { Application = new ApplicationVersionInformation("1.0.0.0", "branch", "commit", "1.0") });
            var database = new UnavailableAdapterDatabase();
            var stateMachine = new RecordingStateMachine(StateReason.ApplicationNotInitialized);
            var orchestratorServiceTracker = new OrchestratorServiceTracker();
            var orchestrator = new TestableOrchestrator2(CreateConfiguration("127.0.0.1:1").Object, myGeotabAPIHelper, orchestratorServiceTracker, stateMachine, database.Context);

            await orchestrator.StartAsync(cancellationToken);

            // The database step's first attempt fails as one does when the database can't be reached, which the transaction
            // retry policy retries after a wait of 2 to 5 seconds. The stop lands in that wait.
            await database.FirstAttempt.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
            await Task.Delay(BeforeStopDelay, cancellationToken);
            Assert.False(orchestratorServiceTracker.OrchestratorServiceInitialized, "The Orchestrator reported itself initialized although the adapter database could not be reached.");
            int attemptsAtStop = database.AttemptCount;

            var elapsed = await StopAndMeasureAsync(orchestrator);

            AssertStoppedPromptly(orchestrator, elapsed);
            // The version check treats any exception it doesn't expect as fatal, and the real state machine then ends the
            // process. The stop must not be taken for one.
            Assert.False(stateMachine.HandledExceptions.Any(handled => handled.LogLevel == NLogLogLevelName.Fatal), $"The stop was handed to the state machine as a fatal error, which ends the process: {stateMachine.DescribeHandledExceptions()}");

            // The database step was cancelled, not abandoned to retry by itself.
            await Task.Delay(DatabaseAfterStopWindow, cancellationToken);
            Assert.True(database.AttemptCount == attemptsAtStop, $"The database step made {database.AttemptCount - attemptsAtStop} more attempt(s) after the service stopped: its retry was abandoned, not cancelled.");
        }

        /// <summary>
        /// The adapter's stop signal, raised while the database step of the version check is retrying, must end the step and
        /// the Orchestrator at once, cancelled, without waiting for the host to reach the Orchestrator's own stop: the host
        /// stops its services one at a time, the Orchestrator among the last. The stop must not be handed to the state
        /// machine, whose fatal handling ends the process, nor logged as an error. Given only the Orchestrator's own stopping
        /// token, the step retried until the host stopped the Orchestrator itself.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task TheAdapterStopSignal_WhileTheDatabaseStepOfTheVersionCheckIsRetrying_EndsTheOrchestratorCanceledWithoutAFatalError()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var myGeotabAPI = new Mock<IApi>();
            myGeotabAPI.SetupGet(api => api.Database).Returns("database");
            myGeotabAPI.SetupGet(api => api.Server).Returns("127.0.0.1:1");
            var myGeotabAPIHelper = StubMyGeotabAPIHelper.Create();
            var stub = (StubMyGeotabAPIHelper)(object)myGeotabAPIHelper;
            stub.Api = myGeotabAPI.Object;
            stub.GetVersionInformation = _ => Task.FromResult(new VersionInformation { Application = new ApplicationVersionInformation("1.0.0.0", "branch", "commit", "1.0") });
            var database = new UnavailableAdapterDatabase();
            var stateMachine = new RecordingStateMachine(StateReason.ApplicationNotInitialized);
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var orchestrator = new TestableOrchestrator2(CreateConfiguration("127.0.0.1:1").Object, myGeotabAPIHelper, new OrchestratorServiceTracker(), stateMachine, database.Context, adapterStopTokens);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);
            try
            {
                // The stop lands in the transaction retry policy's wait of 2 to 5 seconds after the step's first attempt.
                await database.FirstAttempt.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
                await Task.Delay(BeforeStopDelay, cancellationToken);

                adapterStopTokens.SignalStop();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the service's own task, awaited only to see whether it ends in time.
                await Task.WhenAny(orchestrator.ExecuteTask!, Task.Delay(PromptStopLimit, cancellationToken));
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks

                Assert.True(orchestrator.ExecuteTask.IsCompleted, $"The Orchestrator was still running {PromptStopLimit.TotalSeconds:0} seconds after the adapter's stop signal: its database step kept retrying.");
                Assert.True(orchestrator.ExecuteTask.IsCanceled, $"The Orchestrator ended as {orchestrator.ExecuteTask.Status}, not Canceled: {orchestrator.ExecuteTask.Exception?.GetBaseException().Message}");
                Assert.True(stateMachine.HandledExceptions.IsEmpty, $"The stop was handed to the state machine as an exception: {stateMachine.DescribeHandledExceptions()}");
                Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|", StringComparison.Ordinal) || logEvent.StartsWith("Fatal|", StringComparison.Ordinal));
            }
            finally
            {
                await StopAndMeasureAsync(orchestrator);
            }
        }

        [Fact(Timeout = 60000)]
        public async Task StopAsync_WhileWaitingForTheAdapterDatabaseToBeRestored_StopsPromptly()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var database = new UnavailableAdapterDatabase();
            var stateMachine = new RecordingStateMachine(StateReason.AdapterDatabaseNotAvailable);
            var orchestrator = new TestableOrchestrator2(CreateConfiguration("127.0.0.1:1").Object, StubMyGeotabAPIHelper.Create(), new OrchestratorServiceTracker(), stateMachine, database.Context);
            using var logCapture = new OrchestratorLogCapture();

            await orchestrator.StartAsync(cancellationToken);

            // The restoration loop's first database check comes after its 10-second wait. It fails as one does when the
            // database can't be reached, which the transaction retry policy retries after a wait of 2 to 5 seconds. The stop
            // lands in that wait.
            await database.FirstAttempt.Task.WaitAsync(FirstAttemptTimeout, cancellationToken);
            await Task.Delay(BeforeStopDelay, cancellationToken);

            var elapsed = await StopAndMeasureAsync(orchestrator);

            AssertStoppedPromptly(orchestrator, elapsed);
            // A stop is not a failed connectivity check: the one warning is the one the restoration loop logs when it starts.
            var onlyEvent = Assert.Single(logCapture.Events);
            Assert.StartsWith("Warn|******** CONNECTIVITY LOST.", onlyEvent);
        }

        public enum RestorationScenario
        {
            /// <summary>The stop comes during the 10-second wait before a connectivity check.</summary>
            StopDuringTheWait,
            /// <summary>The stop comes during the connectivity check, a MyGeotab call that never returns.</summary>
            StopDuringTheCheck,
        }

        /// <summary>Stops the <paramref name="orchestrator"/>, allowing it the stand-in for the host's shutdown timeout, and returns how long the stop took.</summary>
        static async Task<TimeSpan> StopAndMeasureAsync(Orchestrator2 orchestrator)
        {
            using var shutdownTimeoutSource = new CancellationTokenSource(ShutdownTimeout);
            var stopwatch = Stopwatch.StartNew();
            await orchestrator.StopAsync(shutdownTimeoutSource.Token);
            stopwatch.Stop();
            return stopwatch.Elapsed;
        }

        /// <summary>Asserts that the <paramref name="orchestrator"/> ended Canceled, within <see cref="PromptStopLimit"/>, when it was stopped.</summary>
        static void AssertStoppedPromptly(Orchestrator2 orchestrator, TimeSpan elapsed)
        {
            Assert.True(orchestrator.ExecuteTask!.IsCompleted, $"The Orchestrator was still running when StopAsync returned after {elapsed.TotalSeconds:0.0} seconds: it ignored the stop.");
            Assert.True(elapsed < PromptStopLimit, $"StopAsync took {elapsed.TotalSeconds:0.0} seconds; a stop that interrupts a wait or a MyGeotab call should take less than {PromptStopLimit.TotalSeconds:0} seconds.");
            Assert.True(orchestrator.ExecuteTask.IsCanceled, $"The Orchestrator ended as {orchestrator.ExecuteTask.Status}, not Canceled: {orchestrator.ExecuteTask.Exception?.GetBaseException().Message}");
        }

        /// <summary>Waits up to <paramref name="timeout"/> for <paramref name="condition"/> to become true, and returns whether it did.</summary>
        static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!condition())
            {
                if (stopwatch.Elapsed > timeout)
                {
                    return false;
                }
                await Task.Delay(50, cancellationToken);
            }
            return true;
        }

        /// <summary>Stands in for a MyGeotab call that never returns: reports its token through <paramref name="started"/> and waits until that token is cancelled.</summary>
        static async Task<VersionInformation?> WaitUntilCancelledAsync(CancellationToken cancellationToken, TaskCompletionSource<CancellationToken> started)
        {
            started.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new VersionInformation();
        }

        static Mock<IAdapterConfiguration> CreateConfiguration(string myGeotabServer)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.SetupGet(c => c.MyGeotabServer).Returns(myGeotabServer);
            configuration.SetupGet(c => c.MyGeotabDatabase).Returns("database");
            configuration.SetupGet(c => c.MyGeotabUser).Returns("user");
            configuration.SetupGet(c => c.MyGeotabPassword).Returns("password");
            configuration.SetupGet(c => c.TimeoutSecondsForMyGeotabTasks).Returns(30);
            return configuration;
        }

        /// <summary>
        /// Creates the real state machine. It reads the MyGeotab timeout for its connectivity check, so it is given the same
        /// configuration as the Orchestrator: a timeout of 0 would fail that check's validation instead of making the call.
        /// </summary>
        static IStateMachine2<DbMyGeotabVersionInfo2> CreateStateMachine(IAdapterConfiguration configuration, IMyGeotabAPIHelper myGeotabAPIHelper)
        {
            return new StateMachine2<DbMyGeotabVersionInfo2>(configuration, myGeotabAPIHelper, new List<ServiceOptions>());
        }

        /// <summary>
        /// An <see cref="Orchestrator2"/> whose <see cref="Orchestrator2.ExecuteAsync(CancellationToken)"/> a test can call
        /// directly.
        /// </summary>
        class TestableOrchestrator2 : Orchestrator2
        {
            public TestableOrchestrator2(IAdapterConfiguration adapterConfiguration, IMyGeotabAPIHelper myGeotabAPIHelper, IOrchestratorServiceTracker orchestratorServiceTracker, IStateMachine2<DbMyGeotabVersionInfo2> stateMachine, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>? context = null, IAdapterStopTokens? adapterStopTokens = null)
                : base(adapterConfiguration, new ExceptionHelper(), Mock.Of<IGenericEntityPersister<DbMyGeotabVersionInfo2>>(), myGeotabAPIHelper, orchestratorServiceTracker, stateMachine, context ?? Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), adapterStopTokens ?? Mock.Of<IAdapterStopTokens>())
            {
            }

            public Task RunExecuteAsync(CancellationToken stoppingToken) => ExecuteAsync(stoppingToken);
        }

        /// <summary>
        /// An <see cref="IMyGeotabAPIHelper"/> whose MyGeotab login succeeds at once and whose version check does what
        /// <see cref="GetVersionInformation"/> says: by default, wait until its token is cancelled. Reports the version check's
        /// token through <see cref="VersionInformationRequested"/>. Built as a <see cref="DispatchProxy"/>, like
        /// <see cref="FailingMyGeotabAPIHelper"/>.
        /// </summary>
        public class StubMyGeotabAPIHelper : DispatchProxy
        {
            public static IMyGeotabAPIHelper Create() => Create<IMyGeotabAPIHelper, StubMyGeotabAPIHelper>();

            /// <summary>What <see cref="IMyGeotabAPIHelper.MyGeotabAPI"/> returns.</summary>
            public IApi? Api { get; set; }

            /// <summary>What the version check does with its token.</summary>
            public Func<CancellationToken, Task<VersionInformation>>? GetVersionInformation { get; set; }

            public TaskCompletionSource<CancellationToken> VersionInformationRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                switch (targetMethod?.Name)
                {
                    case nameof(IMyGeotabAPIHelper.AuthenticateMyGeotabApiAsync):
                        return Task.CompletedTask;
                    case nameof(IMyGeotabAPIHelper.GetVersionInformationAsync):
                        var cancellationToken = args?.OfType<CancellationToken>().FirstOrDefault() ?? default;
                        if (GetVersionInformation != null)
                        {
                            VersionInformationRequested.TrySetResult(cancellationToken);
                            return GetVersionInformation(cancellationToken);
                        }
                        return WaitUntilCancelledAsync(cancellationToken, VersionInformationRequested);
                    case "get_" + nameof(IMyGeotabAPIHelper.MyGeotabAPI):
                        return Api;
                    case "get_" + nameof(IMyGeotabAPIHelper.MyGeotabAPIIsAuthenticated):
                        return true;
                    default:
                        throw new NotSupportedException($"{nameof(StubMyGeotabAPIHelper)} does not support {targetMethod?.Name}.");
                }
            }
        }

        /// <summary>
        /// An adapter database that can't be reached: every unit of work fails to open its connection, with the message
        /// that the database transaction retry policy retries.
        /// </summary>
        sealed class UnavailableAdapterDatabase
        {
            int attemptCount;

            public UnavailableAdapterDatabase()
            {
                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context.SetupGet(c => c.Database).Returns(Databases.AdapterDatabase);
                context.SetupGet(c => c.TimeoutSecondsForDatabaseTasks).Returns(30);
                context.Setup(c => c.CreateUnitOfWork(It.IsAny<Databases>()))
                    .Callback(() =>
                    {
                        Interlocked.Increment(ref attemptCount);
                        FirstAttempt.TrySetResult();
                    })
                    .Throws(() => new Exception($"An {DatabaseResilienceHelper.ErrorOccurredWhileGettingOpenConnectionString} (simulated)."));
                Context = context.Object;
            }

            public IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> Context { get; }

            /// <summary>How many units of work were asked for.</summary>
            public int AttemptCount => Volatile.Read(ref attemptCount);

            public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// A state machine that keeps its active state reasons as <see cref="StateMachine2{T}"/> does, and records every
        /// exception it is asked to handle instead of ending the process for a fatal one, as <see cref="StateMachine2{T}"/>
        /// does.
        /// </summary>
        sealed class RecordingStateMachine : IStateMachine2<DbMyGeotabVersionInfo2>
        {
            readonly ConcurrentDictionary<StateReason, bool> activeStateReasons = new();

            public RecordingStateMachine(params StateReason[] activeStateReasons)
            {
                foreach (var stateReason in activeStateReasons)
                {
                    this.activeStateReasons[stateReason] = true;
                }
            }

            public ConcurrentQueue<(Exception Exception, NLogLogLevelName LogLevel)> HandledExceptions { get; } = new();

            public string DescribeHandledExceptions() => string.Join(" | ", HandledExceptions.Select(handled => $"{handled.LogLevel}: {handled.Exception.GetType().Name}: {handled.Exception.Message}"));

            public State CurrentState => activeStateReasons.IsEmpty ? State.Normal : State.Waiting;

            public string Id => nameof(RecordingStateMachine);

            public IReadOnlyCollection<StateReason> GetActiveStateReasons() => activeStateReasons.Keys.ToList().AsReadOnly();

            public string GetServicesNotYetPausedForDbMaintenance() => string.Empty;

            public string GetServicesNotYetRegistered() => string.Empty;

            public IReadOnlyDictionary<string, bool> GetServicePauseStatuses() => new Dictionary<string, bool>();

            public void HandleException(Exception exception, NLogLogLevelName logLevel)
            {
                HandledExceptions.Enqueue((exception, logLevel));
                if (exception is AdapterDatabaseConnectionException)
                {
                    SetStateReason(StateReason.AdapterDatabaseNotAvailable, true);
                }
                else if (exception is MyGeotabConnectionException)
                {
                    SetStateReason(StateReason.MyGeotabNotAvailable, true);
                }
            }

            public Task<bool> IsAdapterDatabaseAccessibleAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context) => Task.FromResult(false);

            public Task<bool> IsMyGeotabAccessibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

            public bool IsStateReasonActive(StateReason stateReason) => activeStateReasons.ContainsKey(stateReason);

            public void RegisterService(string serviceName, bool participateInDatabaseMaintenancePauses) { }

            public void SetStateReason(StateReason stateReason, bool isActive)
            {
                if (isActive)
                {
                    activeStateReasons[stateReason] = true;
                }
                else
                {
                    activeStateReasons.TryRemove(stateReason, out _);
                }
            }

            public void UpdateServicePauseStatus(string serviceName, bool isPaused) { }
        }

        /// <summary>
        /// An <see cref="IMyGeotabAPIHelper"/> whose MyGeotab login always fails, after yielding, as one does when the
        /// MyGeotab server reports a <c>DbUnavailableException</c>, which the MyGeotab retry policies do not retry. Built as a
        /// <see cref="DispatchProxy"/> so that it does not depend on the login method's exact parameter list.
        /// </summary>
        public class FailingMyGeotabAPIHelper : DispatchProxy
        {
            int loginAttempts;

            public static IMyGeotabAPIHelper Create() => Create<IMyGeotabAPIHelper, FailingMyGeotabAPIHelper>();

            public int LoginAttempts => Volatile.Read(ref loginAttempts);

            public TaskCompletionSource FirstLoginAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                switch (targetMethod?.Name)
                {
                    case nameof(IMyGeotabAPIHelper.AuthenticateMyGeotabApiAsync):
                        Interlocked.Increment(ref loginAttempts);
                        FirstLoginAttempted.TrySetResult();
                        return FailLoginAsync();
                    case "get_" + nameof(IMyGeotabAPIHelper.MyGeotabAPIIsAuthenticated):
                        return false;
                    default:
                        throw new NotSupportedException($"{nameof(FailingMyGeotabAPIHelper)} does not support {targetMethod?.Name}.");
                }
            }

            static async Task FailLoginAsync()
            {
                await Task.Yield();
                throw new MyGeotabConnectionException("An exception occurred while attempting to authenticate the MyGeotab API.", new Exception("DbUnavailableException: simulated"));
            }
        }

        /// <summary>
        /// A <see cref="SynchronizationContext"/> that runs posted work on the thread pool under itself and records any
        /// exception that the work throws, which is how an exception thrown from an async void method reaches it.
        /// </summary>
        sealed class ExceptionRecordingSynchronizationContext : SynchronizationContext
        {
            public ConcurrentQueue<Exception> Exceptions { get; } = new();

            public override void Post(SendOrPostCallback d, object? state)
            {
                ThreadPool.QueueUserWorkItem(_ => Run(() => d(state)));
            }

            public override void Send(SendOrPostCallback d, object? state) => Run(() => d(state));

            public override SynchronizationContext CreateCopy() => this;

            /// <summary>Starts <paramref name="start"/> on a thread pool thread with this context current, and returns the task it returns.</summary>
            public Task<Task> RunAsync(Func<Task> start)
            {
                var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                ThreadPool.QueueUserWorkItem(_ => Run(() => started.SetResult(start())));
                return started.Task;
            }

            void Run(Action action)
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    Exceptions.Enqueue(exception);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            }
        }

        /// <summary>
        /// A loopback host that the MyGeotab API is pointed at. It either closes every connection at once, so that each login
        /// attempt fails, or accepts every connection and never sends a byte, so that an attempt waits until its own timeout
        /// or its cancellation.
        /// </summary>
        sealed class LoopbackMyGeotabHost : IDisposable
        {
            readonly bool closeAtOnce;
            readonly TcpListener listener = new(IPAddress.Loopback, 0);
            readonly List<Socket> openConnections = new();
            readonly List<Task> clientCloseWatchers = new();
            readonly CancellationTokenSource stop = new();
            int connectionCount;

            public LoopbackMyGeotabHost(bool closeAtOnce)
            {
                this.closeAtOnce = closeAtOnce;
                listener.Start();
                _ = AcceptAsync();
            }

            public string Server => $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

            public int ConnectionCount => Volatile.Read(ref connectionCount);

            public TaskCompletionSource FirstConnection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Waits up to <paramref name="timeout"/> for the client to close every connection it opened.</summary>
            public async Task<bool> AllConnectionsClosedByClientAsync(TimeSpan timeout, CancellationToken cancellationToken)
            {
                Task[] watchers;
                lock (clientCloseWatchers)
                {
                    watchers = clientCloseWatchers.ToArray();
                }
                var all = Task.WhenAll(watchers);
                await Task.WhenAny(all, Task.Delay(timeout, cancellationToken));
                return all.IsCompletedSuccessfully;
            }

            async Task AcceptAsync()
            {
                try
                {
                    while (true)
                    {
                        var socket = await listener.AcceptSocketAsync(stop.Token);
                        Interlocked.Increment(ref connectionCount);
                        if (closeAtOnce)
                        {
                            socket.Dispose();
                        }
                        else
                        {
                            lock (openConnections)
                            {
                                openConnections.Add(socket);
                            }
                            lock (clientCloseWatchers)
                            {
                                clientCloseWatchers.Add(WaitForClientCloseAsync(socket));
                            }
                        }
                        FirstConnection.TrySetResult();
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
            }

            /// <summary>Reads, discarding the client's bytes, until the client closes the connection.</summary>
            async Task WaitForClientCloseAsync(Socket socket)
            {
                var buffer = new byte[4096];
                try
                {
                    while (await socket.ReceiveAsync(buffer, SocketFlags.None, stop.Token) > 0)
                    {
                    }
                }
                catch (SocketException) when (!stop.IsCancellationRequested)
                {
                    // A reset is a close too.
                }
                // Anything else (the host being disposed) faults the task: not a close by the client.
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
                lock (openConnections)
                {
                    foreach (var socket in openConnections)
                    {
                        socket.Dispose();
                    }
                }
                stop.Dispose();
            }
        }

        /// <summary>
        /// Captures the warnings and errors logged by the <see cref="Orchestrator2"/> until disposed.
        /// </summary>
        sealed class OrchestratorLogCapture : IDisposable
        {
            readonly LoggingConfiguration configuration;
            readonly LoggingRule rule;
            readonly MemoryTarget target;

            public OrchestratorLogCapture()
            {
                target = new MemoryTarget($"{nameof(OrchestratorLogCapture)}{Guid.NewGuid():N}") { Layout = "${level}|${message}" };
                rule = new LoggingRule(typeof(Orchestrator2).FullName, NLog.LogLevel.Warn, NLog.LogLevel.Fatal, target);
                configuration = LogManager.Configuration ?? new LoggingConfiguration();
                configuration.AddTarget(target);
                // Insert the rule first, so that no final rule in the existing configuration can stop it from seeing an event.
                configuration.LoggingRules.Insert(0, rule);
                LogManager.Configuration = configuration;
            }

            public IList<string> Events => target.Logs;

            public void Clear() => target.Logs.Clear();

            public void Dispose()
            {
                configuration.LoggingRules.Remove(rule);
                configuration.RemoveTarget(target.Name);
                LogManager.Configuration = configuration;
            }
        }
    }
}
