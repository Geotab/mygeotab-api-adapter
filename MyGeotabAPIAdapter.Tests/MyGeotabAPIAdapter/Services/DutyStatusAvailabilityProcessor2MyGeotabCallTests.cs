using Geotab.Checkmate;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// <see cref="DutyStatusAvailabilityProcessor2"/>'s MultiCall runs through its awaiter, so that the service counts as
    /// paused for database maintenance while the call goes on. A failure of the call is passed on as the MyGeotab API client
    /// threw it, stack trace included, so the service still tells a loss of connectivity to MyGeotab, which it recognises
    /// by the client's frames in the stack trace, and hands the state machine a <see cref="MyGeotabConnectionException"/>.
    /// A stop during the hold after the call ends the service as a stop. The call goes through the real MyGeotab API client
    /// to a <see cref="FakeMyGeotabServer"/>, whose reply the test holds back until the service counts as paused, and the
    /// service has the real <see cref="BackgroundServiceAwaiter{T}"/> and the real <see cref="StateMachine2{T}"/>. No other
    /// test class uses this service with a real awaiter.
    /// </summary>
    public class DutyStatusAvailabilityProcessor2MyGeotabCallTests
    {
        const string ServiceName = nameof(DutyStatusAvailabilityProcessor2);
        const string MultiCallMethod = "ExecuteMultiCall";
        static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Maintenance starts during the MultiCall, and the service counts as paused; the call then fails with an error from
        /// MyGeotab whose message names no known loss of connectivity. The exception, passed on through the awaiter at once,
        /// keeps the client's frames, so the service hands the state machine a <see cref="MyGeotabConnectionException"/>, at
        /// Error level, as without the awaiter.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AFailedMultiCallDuringMaintenance_IsStillRecognisedAsALossOfConnectivity()
        {
            var testToken = TestContext.Current.CancellationToken;
            using var rig = new Rig(FakeMyGeotabServer.Error("ArgumentException", "Simulated MyGeotab failure"));

            var run = rig.RunAsync(testToken);
            try
            {
                await rig.Handler.RequestArrived.Task.WaitAsync(CompletionTimeout, testToken);
                rig.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(rig.IsMarkedPaused, CompletionTimeout, testToken), "The service did not count as paused during its MultiCall.");

                // The reply is let through only now, so the call cannot end before the service counts as paused.
                rig.Handler.Release.SetResult();
                Assert.True(await BecomesTrueWithinAsync(() => rig.ServiceStateMachine.HandledExceptions.Count != 0, CompletionTimeout, testToken), "The service handed the state machine no exception.");

                var (exception, logLevel) = rig.ServiceStateMachine.HandledExceptions[0];
                var connectionException = Assert.IsType<MyGeotabConnectionException>(exception);
                Assert.Equal(NLogLogLevelName.Error, logLevel);
                Assert.Contains("WebServerInvoker", connectionException.InnerException.StackTrace, StringComparison.Ordinal);
                Assert.Equal(1, rig.Server.RequestCountFor(MultiCallMethod));
            }
            finally
            {
                await rig.StopAsync(run, testToken);
            }
        }

        /// <summary>
        /// Maintenance starts during the MultiCall, and the service counts as paused; the call then succeeds, and the service
        /// stays paused after it until maintenance ends. A stop during that hold ends the service cancelled, as a stop ends
        /// every other service, not as an iteration that completed normally. The test checks that the stop landed in the
        /// hold, by the cancellation the service ended with.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task AStopDuringTheHoldAfterAMultiCall_EndsTheServiceCancelled()
        {
            var testToken = TestContext.Current.CancellationToken;
            // The result of the MultiCall's one Get<DutyStatusAvailability>: no DutyStatusAvailability.
            using var rig = new Rig(FakeMyGeotabServer.Result("[[]]"));

            var run = rig.RunAsync(testToken);
            try
            {
                await rig.Handler.RequestArrived.Task.WaitAsync(CompletionTimeout, testToken);
                rig.StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, true);
                Assert.True(await BecomesTrueWithinAsync(rig.IsMarkedPaused, CompletionTimeout, testToken), "The service did not count as paused during its MultiCall.");

                rig.Handler.Release.SetResult();
                await rig.Handler.ReplySent.Task.WaitAsync(CompletionTimeout, testToken);
                // The hold starts as soon as the client has read the reply, and waits for the end of maintenance in delays of 5
                // seconds, one after another; two seconds in, the service is in one of them. A stop any later lands in one too.
                await Task.Delay(TimeSpan.FromSeconds(2), testToken);
                Assert.True(rig.IsMarkedPaused() && !run.IsCompleted, "The service was not held after its MultiCall during maintenance.");

                await rig.Stopping.CancelAsync();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is the test's own, started by it.
                try
                {
                    await run.WaitAsync(CompletionTimeout, testToken);
                }
                catch (OperationCanceledException)
                {
                }

                Assert.True(run.IsCanceled, $"The service did not end cancelled at a stop during the hold after its MultiCall; it ended {run.Status}.");
                // Awaited, the loop's task rethrows the cancellation that ended it. A TaskCanceledException from the awaiter's
                // wait core is the hold's delay, the one place there that throws one: so the stop landed in the hold. A stop
                // that came before the hold started would be seen by the awaiter's check of the stop token instead, which throws
                // a plain OperationCanceledException, which ends the service cancelled whatever its catch of a
                // TaskCanceledException does, and so proves nothing.
                var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
#pragma warning restore VSTHRD003
                Assert.True(cancellation is TaskCanceledException, $"The stop did not land in the hold's delay: the service ended with {cancellation.GetType().Name}.");
                Assert.Contains("WaitAsPausedDuringDatabaseMaintenanceCoreAsync", cancellation.StackTrace, StringComparison.Ordinal);
                Assert.Empty(rig.ServiceStateMachine.HandledExceptions);
            }
            finally
            {
                await rig.StopAsync(run, testToken);
            }
        }

        static async Task<bool> BecomesTrueWithinAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return true;
                }
                await Task.Delay(50, cancellationToken);
            }
            return condition();
        }

        /// <summary>
        /// The service under test, with one driver to ask about, a MyGeotab API client whose MultiCall gets
        /// <c>multiCallReply</c> once the test releases it, and the real awaiter and state machine.
        /// </summary>
        sealed class Rig : IDisposable
        {
            readonly BackgroundService service;

            public Rig(string multiCallReply)
            {
                Server = new FakeMyGeotabServer().Reply(MultiCallMethod, multiCallReply);
                Handler = new HeldHandler(Server);
                var helper = new MyGeotabAPIHelper(new ExceptionHelper())
                {
                    MyGeotabAPI = new API("user@example.com", null, "session-id", "database", "localhost", 30000, Handler, null)
                };

                var options = new List<ServiceOptions> { new() { ServiceName = ServiceName, PauseForDatabaseMaintenance = true } };
                StateMachine = new StateMachine2<DbMyGeotabVersionInfo2>(Mock.Of<IAdapterConfiguration>(), Mock.Of<IMyGeotabAPIHelper>(), options);
                StateMachine.SetStateReason(StateReason.ApplicationNotInitialized, false);
                StateMachine.RegisterService(ServiceName, true);
                ServiceStateMachine = new ExceptionRecordingStateMachine(StateMachine);
                var awaiter = new BackgroundServiceAwaiter<DutyStatusAvailabilityProcessor2>(Mock.Of<IPrerequisiteServiceChecker<DbOServiceTracking2>>(), StateMachine)
                {
                    PausableWaitMaintenanceCheckInterval = TimeSpan.FromMilliseconds(100)
                };

                var configuration = new Mock<IAdapterConfiguration>();
                configuration.SetupGet(adapterConfiguration => adapterConfiguration.DutyStatusAvailabilityFeedLastAccessDateCutoffDays).Returns(30);
                var dbUserCache = new Mock<IGenericGenericDbObjectCache<DbUser2, AdapterGenericDbObjectCache<DbUser2>>>();
                dbUserCache.SetupGet(cache => cache.IsInitialized).Returns(true);
                dbUserCache.Setup(cache => cache.GetObjectsAsync()).ReturnsAsync(new List<DbUser2>
                {
                    new() { id = 1, GeotabId = "b1", IsDriver = true, ActiveTo = DateTime.MaxValue, LastAccessDate = DateTime.UtcNow, HosRuleSet = "America7Day" }
                });
                var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
                context
                    .Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(Databases.AdapterDatabase))
                    .Returns(() => new UnitOfWork(new FakeDbConnection("base", []), 30));
                service = new DutyStatusAvailabilityProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), awaiter,
                    new DateTimeHelper(), new ExceptionHelper(), dbUserCache.Object, Mock.Of<IGenericEntityPersister<DbStgDutyStatusAvailability2>>(), Mock.Of<IGeotabIdConverter>(),
                    Mock.Of<IGeotabDutyStatusAvailabilityDbStgDutyStatusAvailability2ObjectMapper>(), helper, Mock.Of<IServiceTracker<DbOServiceTracking2>>(), ServiceStateMachine,
                    context.Object, new SwappableAdapterStopTokens());
            }

            public FakeMyGeotabServer Server { get; }

            public HeldHandler Handler { get; }

            public StateMachine2<DbMyGeotabVersionInfo2> StateMachine { get; }

            public ExceptionRecordingStateMachine ServiceStateMachine { get; }

            /// <summary>
            /// The service's stopping token's source, linked to the test's token by <see cref="RunAsync"/>.
            /// </summary>
            public CancellationTokenSource Stopping { get; private set; }

            public bool IsMarkedPaused() => StateMachine.GetServicePauseStatuses().TryGetValue(ServiceName, out var paused) && paused;

            /// <summary>
            /// Starts the service's loop (its ExecuteAsync) and returns its task.
            /// </summary>
            public Task RunAsync(CancellationToken testToken)
            {
                Stopping = CancellationTokenSource.CreateLinkedTokenSource(testToken);
                var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                return (Task)executeAsync.Invoke(service, new object[] { Stopping.Token });
            }

            /// <summary>
            /// Ends maintenance, lets any held reply through, stops the service and waits for its loop to end, whatever its
            /// outcome.
            /// </summary>
            public async Task StopAsync(Task run, CancellationToken testToken)
            {
                StateMachine.SetStateReason(StateReason.AdapterDatabaseMaintenance, false);
                Handler.Release.TrySetResult();
                await Stopping.CancelAsync();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the loop is the test's own, started by it.
                try
                {
                    await run.WaitAsync(CompletionTimeout, testToken);
                }
                catch (Exception)
                {
                }
#pragma warning restore VSTHRD003
            }

            public void Dispose()
            {
                Handler.Dispose();
                Stopping?.Dispose();
            }
        }

        /// <summary>
        /// Passes each request on to the fake server once <see cref="Release"/> is set; signals when the first request
        /// arrives, and when the first reply has been sent.
        /// </summary>
        sealed class HeldHandler(FakeMyGeotabServer server) : DelegatingHandler(server)
        {
            public TaskCompletionSource RequestArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource ReplySent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestArrived.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
                var response = await base.SendAsync(request, cancellationToken);
                ReplySent.TrySetResult();
                return response;
            }
        }
    }
}
