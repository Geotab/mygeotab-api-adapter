using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Fuel;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DataEnhancement;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The API Adapter's services at a stop while a call to MyGeotab waits between its retries, as it does throughout a
    /// MyGeotab outage: the adapter's stop signal must end the wait, and the service, at once. The MyGeotab API helper waits
    /// up to 10 minutes between attempts; before, those waits ignored the stop, so a stop could take that long. The calls go
    /// through the real feeder and the real MyGeotab API helper to a <see cref="FakeMyGeotabServer"/>. Run with the service
    /// stop tests, which change NLog's global configuration too.
    /// </summary>
    [Collection(nameof(ApiServiceStopTestCollection))]
    public class MyGeotabRetryWaitStopTests
    {
        // A timeout reported by the MyGeotab server: the helper retries it on the staggered schedule, 1 second before the first
        // retry and 10 seconds before the second.
        static readonly string ServerTimeout = FakeMyGeotabServer.Error("TimeoutException", "Operation timed out on the server.");

        // How long to wait for the second attempt, which comes 1 second after the first.
        static readonly TimeSpan SecondAttemptTimeout = TimeSpan.FromSeconds(20);

        // How long to let the second attempt settle, so that the stop lands in the 10-second wait before the third.
        static readonly TimeSpan BeforeStopDelay = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// <see cref="FuelAndEnergyUsedProcessor2"/>'s feed call, retrying while MyGeotab times out: the adapter's stop signal,
        /// sent during the 10-second wait before the third attempt, must end the wait and the service at once, cancelled rather
        /// than faulted, with nothing logged at error or fatal after the stop, nothing handed to the state machine and no
        /// further attempt. Before, the wait ran to its end and the retries went on. Each of the feeder's three calls: from the last
        /// feed version, and from a start time for a feed configured to start at the current time or at a specific time.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData(FeedStartOption.FeedVersion)]
        [InlineData(FeedStartOption.CurrentTime)]
        [InlineData(FeedStartOption.SpecificTime)]
        public async Task FuelAndEnergyUsedProcessor2_WhenTheAdapterStopsWhileItsFeedCallWaitsToRetry_EndsCanceledAtOnce(FeedStartOption feedStartOption)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            using var stopping = new CancellationTokenSource();
            var server = new FakeMyGeotabServer().Reply("GetFeed", ServerTimeout);
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForMyGeotabTasks).Returns(MyGeotabAPIHelper.MinTimeoutSeconds);
            configuration.Setup(adapterConfiguration => adapterConfiguration.FeedStartOption).Returns(feedStartOption);
            configuration.Setup(adapterConfiguration => adapterConfiguration.FeedStartSpecificTimeUTC).Returns(DateTime.UtcNow.AddDays(-1));
            var myGeotabAPIHelper = server.CreateHelper();
            var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            // A saved feed version makes the feeder start from it, whatever the configured start option; none, for the other two.
            var lastProcessedFeedVersion = feedStartOption == FeedStartOption.FeedVersion ? 1 : (long?)null;
            tracker.Setup(serviceTracker => serviceTracker.GetFuelAndEnergyUsedService2InfoAsync()).ReturnsAsync(new DbOServiceTracking2 { LastProcessedFeedVersion = lastProcessedFeedVersion });
            var feeder = CreateFeeder<FuelAndEnergyUsed>(configuration.Object, myGeotabAPIHelper, adapterStopTokens);
            var stateMachine = new RecordingStateMachine();
            var processor = new FuelAndEnergyUsedProcessor2(configuration.Object, Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new NoWaitAwaiter<FuelAndEnergyUsedProcessor2>(),
                new ExceptionHelper(), Mock.Of<IGenericEntityPersister<DbStgFuelAndEnergyUsed2>>(), feeder, new FixedDeviceFilterer(true),
                Mock.Of<IGeotabIdConverter>(), Mock.Of<IGeotabFuelAndEnergyUsedDbStgFuelAndEnergyUsed2ObjectMapper>(), myGeotabAPIHelper, tracker.Object, stateMachine,
                ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object,
                Mock.Of<IGcapWriterStatusReporter>(), adapterStopTokens);
            using var logCapture = new DIGStopLogCapture("*");

            var run = ApiServiceStopTests.StartExecuteAsync(processor, stopping.Token);
            try
            {
                await WaitForRequestCountAsync(server, "GetFeed", 2, SecondAttemptTimeout, cancellationToken);
                var firstRequest = server.RequestBodiesFor("GetFeed")[0];
                Assert.True(feedStartOption == FeedStartOption.FeedVersion ? firstRequest.Contains("fromVersion") : firstRequest.Contains("fromDate"), $"The feed's first request was not the one for {feedStartOption}: {firstRequest}");
                await Task.Delay(BeforeStopDelay, cancellationToken);
                Assert.False(run.IsCompleted, $"The service ended before the stop, instead of retrying: {run.Exception?.GetBaseException().Message}");
                var eventsBeforeTheStop = logCapture.Events.Count;
                var requestsAtTheStop = server.RequestCountFor("GetFeed");

                adapterStopTokens.SignalStop();

                await ApiServiceStopTests.AssertEndsCanceledAsync(run);
                ApiServiceStopTests.AssertNoErrorLogged(logCapture.Events.Skip(eventsBeforeTheStop));
                Assert.Empty(stateMachine.HandledExceptions);
                Assert.Equal(requestsAtTheStop, server.RequestCountFor("GetFeed"));
            }
            finally
            {
                // Ends the service, should the stop not have ended it.
                server.Reply("GetFeed", FakeMyGeotabServer.Result("{\"data\":[],\"toVersion\":1}"));
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken));
            }
        }

        /// <summary>
        /// A <see cref="GenericGeotabObjectCacher{T}"/>'s update, by GetFeed or by Get, retrying while MyGeotab times out: the
        /// adapter's stop signal, sent during the 10-second wait before the third attempt, must end the update at once with an
        /// <see cref="OperationCanceledException"/>, with no further attempt. The caches are shared by several services, so it
        /// is the adapter's stop signal, not one service's, that ends them.
        /// </summary>
        [Theory(Timeout = 60000)]
        [InlineData(true)]
        [InlineData(false)]
        public async Task GenericGeotabObjectCacher_WhenTheAdapterStopsWhileItsCallWaitsToRetry_EndsAtOnce(bool useGetFeed)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var method = useGetFeed ? "GetFeed" : "Get";
            var server = new FakeMyGeotabServer().Reply(method, ServerTimeout);
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.TimeoutSecondsForMyGeotabTasks).Returns(MyGeotabAPIHelper.MinTimeoutSeconds);
            using var services = new ServiceCollection()
                .AddSingleton(configuration.Object)
                .AddSingleton<IDateTimeHelper>(new DateTimeHelper())
                .AddSingleton<IMyGeotabAPIHelper>(server.CreateHelper())
                .AddSingleton<IAdapterStopTokens>(adapterStopTokens)
                .BuildServiceProvider();
            var cacher = ActivatorUtilities.CreateInstance<GenericGeotabObjectCacher<Zone>>(services);
            using var cancellationTokenSource = new CancellationTokenSource();

            var initialization = cacher.InitializeAsync(cancellationTokenSource, DateTime.UtcNow.Date, 60, 1440, 5000, useGetFeed);
            await WaitForRequestCountAsync(server, method, 2, SecondAttemptTimeout, cancellationToken);
            await Task.Delay(BeforeStopDelay, cancellationToken);
            Assert.False(initialization.IsCompleted, $"The cache's update ended before the stop, instead of retrying: {initialization.Exception?.GetBaseException().Message}");

            adapterStopTokens.SignalStop();

            var exception = await Record.ExceptionAsync(() => initialization.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.False(exception is TimeoutException, "The cache's update was still running 2 seconds after the adapter's stop signal: its wait before the retry went on.");
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(2, server.RequestCountFor(method));
        }

        /// <summary>
        /// <see cref="DVIRLogProcessor2"/>'s fetch of the defect lists gives the MyGeotab API helper the service's stop token, so
        /// that a stop ends the fetch's retries and the waits between them.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task DVIRLogProcessor2_DefectListFetch_GivesTheMyGeotabCallTheStopToken()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var myGeotabAPIHelper = new Mock<IMyGeotabAPIHelper>();
            myGeotabAPIHelper
                .Setup(helper => helper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<Defect>());
            var processor = new DVIRLogProcessor2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new NoWaitAwaiter<DVIRLogProcessor2>(),
                Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbStgDVIRLog2>>(), Mock.Of<IGenericEntityPersister<DbStgDVIRDefect2>>(),
                Mock.Of<IGenericEntityPersister<DbStgDVIRDefectRemark2>>(), new FixedBatchFeeder<DVIRLog>(), new FixedDeviceFilterer(true), Mock.Of<IGeotabIdConverter>(),
                Mock.Of<IGeotabDVIRLogDbStgDVIRLog2ObjectMapper>(), Mock.Of<IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper>(), Mock.Of<IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper>(),
                myGeotabAPIHelper.Object, Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), ApiServiceStopTests.CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object,
                new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(), adapterStopTokens);
            using var stop = new CancellationTokenSource();
            using var commandTokenSource = new CancellationTokenSource();

            var fetch = (Task)typeof(DVIRLogProcessor2).GetMethod("UpdateDefectListPartDefect2sDictionaryAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(processor, new object[] { commandTokenSource, stop.Token });
            await fetch.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            myGeotabAPIHelper.Verify(helper => helper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.Is<CancellationToken>(token => token == stop.Token)), Times.Once);
        }

        /// <summary>
        /// Builds the adapter's <see cref="GenericGeotabObjectFeeder{T}"/> as its dependency registration does, from the given
        /// configuration, MyGeotab API helper and stop signals and a real <see cref="DateTimeHelper"/>.
        /// </summary>
        internal static GenericGeotabObjectFeeder<T> CreateFeeder<T>(IAdapterConfiguration configuration, IMyGeotabAPIHelper myGeotabAPIHelper, IAdapterStopTokens adapterStopTokens) where T : Entity
        {
            using var services = new ServiceCollection()
                .AddSingleton(configuration)
                .AddSingleton<IDateTimeHelper>(new DateTimeHelper())
                .AddSingleton(myGeotabAPIHelper)
                .AddSingleton(adapterStopTokens)
                .BuildServiceProvider();
            return ActivatorUtilities.CreateInstance<GenericGeotabObjectFeeder<T>>(services);
        }

        /// <summary>
        /// Waits until the <paramref name="server"/> has had at least <paramref name="count"/> requests for <paramref name="method"/>.
        /// </summary>
        internal static async Task WaitForRequestCountAsync(FakeMyGeotabServer server, string method, int count, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (server.RequestCountFor(method) < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"The fake MyGeotab server had {server.RequestCountFor(method)} '{method}' request(s) after {timeout.TotalSeconds:0} seconds, not {count}.");
                await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
            }
        }
    }
}
