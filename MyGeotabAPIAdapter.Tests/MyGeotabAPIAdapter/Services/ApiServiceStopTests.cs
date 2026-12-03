using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Fuel;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.DataEnhancement;
using MyGeotabAPIAdapter.GeotabObjectMappers;
using MyGeotabAPIAdapter.Geospatial;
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
    /// Runs the API Adapter's service stop tests one at a time, because they change NLog's global configuration to capture
    /// what the services log.
    /// </summary>
    [CollectionDefinition(nameof(ApiServiceStopTestCollection), DisableParallelization = true)]
    public class ApiServiceStopTestCollection
    {
    }

    /// <summary>
    /// The API Adapter's services at a stop during a database outage: the adapter's stop signal (<see cref="IAdapterStopTokens"/>)
    /// must end a service's database retries at once, before the host reaches that service's own stop, and a stop must end
    /// the service cancelled, with nothing logged as an error. Before, the retries ran on until the host gave up on the stop.
    /// </summary>
    [Collection(nameof(ApiServiceStopTestCollection))]
    public class ApiServiceStopTests
    {
        // A failure that the transaction retry policy retries, as it does every failure to open a connection during a
        // database outage. Its first wait between attempts is at least 2 seconds.
        const string OpenConnectionFailureMessage = "An exception occurred while attempting to get an open database connection.";

        // How long a service, or a helper, may take to end once the adapter stops. The stop ends the retry policy's wait at
        // once; the margin is for a busy machine, and is still shorter than that first wait.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(2);

        // How long to wait for a first failed attempt.
        static readonly TimeSpan FirstAttemptTimeout = TimeSpan.FromSeconds(20);

        // How long to let a first failed attempt settle, so that the stop lands in the retry policy's wait.
        static readonly TimeSpan BeforeStopDelay = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// <see cref="FuelAndEnergyUsedProcessor2"/>'s merge retrying through a database outage: the adapter's stop signal
        /// must end the retry and the service at once, cancelled rather than faulted, with nothing logged at error or fatal
        /// after the stop and nothing handed to the state machine. Before, the merge retried until the host stopped this
        /// service, and the cancellation that then ended it was rethrown as a failure.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task FuelAndEnergyUsedProcessor2_WhenTheAdapterStopsWhileItsMergeRetries_EndsCanceled_WithNoErrorLogged()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            using var stopping = new CancellationTokenSource();
            var outage = true;
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tracker = new Mock<IServiceTracker<DbOServiceTracking2>>();
            tracker.Setup(serviceTracker => serviceTracker.GetFuelAndEnergyUsedService2InfoAsync()).ReturnsAsync(new DbOServiceTracking2());
            tracker
                .Setup(serviceTracker => serviceTracker.UpdateDbOServiceTrackingRecordAsync(It.IsAny<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(),
                    AdapterService.FuelAndEnergyUsedProcessor2, It.IsAny<DateTime?>(), It.IsAny<long?>()))
                .Returns(() =>
                {
                    if (Volatile.Read(ref outage))
                    {
                        firstFailure.TrySetResult();
                        return Task.FromException(new Exception(OpenConnectionFailureMessage));
                    }
                    return stopping.CancelAsync();
                });
            var stateMachine = new RecordingStateMachine();
            var processor = new FuelAndEnergyUsedProcessor2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new NoWaitAwaiter<FuelAndEnergyUsedProcessor2>(),
                new ExceptionHelper(), Mock.Of<IGenericEntityPersister<DbStgFuelAndEnergyUsed2>>(), new FixedBatchFeeder<FuelAndEnergyUsed>(), new FixedDeviceFilterer(true),
                Mock.Of<IGeotabIdConverter>(), Mock.Of<IGeotabFuelAndEnergyUsedDbStgFuelAndEnergyUsed2ObjectMapper>(), Mock.Of<IMyGeotabAPIHelper>(), tracker.Object, stateMachine,
                CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(),
                adapterStopTokens);
            using var logCapture = new DIGStopLogCapture("*");

            var run = StartExecuteAsync(processor, stopping.Token);
            try
            {
                await firstFailure.Task.WaitAsync(FirstAttemptTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(BeforeStopDelay, TestContext.Current.CancellationToken);
                var eventsBeforeTheStop = logCapture.Events.Count;

                adapterStopTokens.SignalStop();

                await AssertEndsCanceledAsync(run);
                AssertNoErrorLogged(logCapture.Events.Skip(eventsBeforeTheStop));
                Assert.Empty(stateMachine.HandledExceptions);
            }
            finally
            {
                // Ends the service, should the stop not have ended it.
                Volatile.Write(ref outage, false);
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// <see cref="StatusDataLocationService2"/>'s progress update, which runs on its own beside each iteration, retrying
        /// through a database outage: when the adapter's stop signal ends its retry, nothing may be logged at error. The
        /// update is awaited by nothing, so its own catch is where the stop ends; without the stop filter there, the stop was
        /// logged as an error. The service itself ends cancelled.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task StatusDataLocationService2_WhenTheAdapterStopsWhileItsProgressUpdateRetries_LogsNoError()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            using var stopping = new CancellationTokenSource();
            var outage = true;
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var configuration = new Mock<IAdapterConfiguration>();
            // Each iteration then waits its interval, the stop cancelling the wait.
            configuration.Setup(adapterConfiguration => adapterConfiguration.StatusDataLocationServiceExecutionIntervalSeconds).Returns(600);
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            // The batch is not due; the progress update is.
            dateTimeHelper.Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), DateTimeIntervalType.Seconds, It.IsAny<int>())).Returns(false);
            dateTimeHelper.Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), DateTimeIntervalType.Minutes, It.IsAny<int>())).Returns(true);
            var stateMachine = new RecordingStateMachine();
            var service = new StatusDataLocationService2(configuration.Object, Mock.Of<IAdapterDatabaseObjectNames>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(),
                new NoWaitAwaiter<StatusDataLocationService2>(), dateTimeHelper.Object, new ExceptionHelper(), Mock.Of<IGenericEntityPersister<DbStatusDataLocation2>>(),
                Mock.Of<IGeospatialHelper>(), Mock.Of<ILocationInterpolator>(), Mock.Of<IMessageLogger>(), Mock.Of<IServiceTracker<DbOServiceTracking2>>(), stateMachine,
                CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object, new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(),
                adapterStopTokens);
            var progressRepository = new Mock<IBaseRepository<DbvwStatForLocationInterpolationProgress>>();
            progressRepository
                .Setup(repository => repository.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (Volatile.Read(ref outage))
                    {
                        firstFailure.TrySetResult();
                        return Task.FromException<IEnumerable<DbvwStatForLocationInterpolationProgress>>(new Exception(OpenConnectionFailureMessage));
                    }
                    return Task.FromResult<IEnumerable<DbvwStatForLocationInterpolationProgress>>(new List<DbvwStatForLocationInterpolationProgress>());
                });
            SetField(service, "dbvwStatForLocationInterpolationProgressRepo", progressRepository.Object);
            using var logCapture = new DIGStopLogCapture("*");

            var run = StartExecuteAsync(service, stopping.Token);
            try
            {
                await firstFailure.Task.WaitAsync(FirstAttemptTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(BeforeStopDelay, TestContext.Current.CancellationToken);
                var eventsBeforeTheStop = logCapture.Events.Count;

                adapterStopTokens.SignalStop();

                await AssertEndsCanceledAsync(run);
                // The progress update ends on its own, just after the stop: give it the time.
                await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
                AssertNoErrorLogged(logCapture.Events.Skip(eventsBeforeTheStop));
                Assert.Empty(stateMachine.HandledExceptions);
            }
            finally
            {
                Volatile.Write(ref outage, false);
                await stopping.CancelAsync();
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// <see cref="DVIRLogProcessor2"/>'s look-up of a trailer's device retrying through a database outage: the stop token
        /// it is given must end the retry at once. Before, it had none, and retried for as long as the outage lasted.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task DVIRLogProcessor2_GetTrailerDeviceIdAsync_WhenStoppedWhileItsQueryRetries_EndsWithOperationCanceledException()
        {
            using var adapterStopTokens = new SwappableAdapterStopTokens();
            var outage = true;
            var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var processor = new DVIRLogProcessor2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), new NoWaitAwaiter<DVIRLogProcessor2>(),
                Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbStgDVIRLog2>>(), Mock.Of<IGenericEntityPersister<DbStgDVIRDefect2>>(),
                Mock.Of<IGenericEntityPersister<DbStgDVIRDefectRemark2>>(), new FixedBatchFeeder<DVIRLog>(), new FixedDeviceFilterer(true), Mock.Of<IGeotabIdConverter>(),
                Mock.Of<IGeotabDVIRLogDbStgDVIRLog2ObjectMapper>(), Mock.Of<IGeotabDVIRDefectDbStgDVIRDefect2ObjectMapper>(), Mock.Of<IGeotabDVIRDefectRemarkDbStgDVIRDefectRemark2ObjectMapper>(),
                Mock.Of<IMyGeotabAPIHelper>(), Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), CreateAdapterContext(DataAccessProviderType.PostgreSQL).Object,
                new Mock<IGcapBatchManifestRecorder>(MockBehavior.Strict).Object, Mock.Of<IGcapWriterStatusReporter>(), adapterStopTokens);
            var deviceRepository = new Mock<IBaseRepository<DbDevice2>>();
            deviceRepository
                .Setup(repository => repository.QueryAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationTokenSource>(), It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                .Returns(() =>
                {
                    if (Volatile.Read(ref outage))
                    {
                        firstFailure.TrySetResult();
                        return Task.FromException<IEnumerable<DbDevice2>>(new Exception(OpenConnectionFailureMessage));
                    }
                    return Task.FromResult<IEnumerable<DbDevice2>>(new List<DbDevice2>());
                });
            SetField(processor, "dbDevice2Repo", deviceRepository.Object);
            using var stop = new CancellationTokenSource();
            using var commandTokenSource = new CancellationTokenSource();
#pragma warning disable CS0618 // Type or member is obsolete: the look-up exists for the obsolete Trailer.
            var trailer = new Trailer { Id = Id.Create(Guid.NewGuid()) };
#pragma warning restore CS0618 // Type or member is obsolete

            var lookUp = (Task)typeof(DVIRLogProcessor2).GetMethod("GetTrailerDeviceIdAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(processor, new object[] { trailer, commandTokenSource, stop.Token });
            try
            {
                await firstFailure.Task.WaitAsync(FirstAttemptTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(BeforeStopDelay, TestContext.Current.CancellationToken);

                await stop.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookUp.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken));
            }
            finally
            {
                Volatile.Write(ref outage, false);
                await Task.WhenAny(lookUp, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        }

        /// <summary>
        /// An adapter database context of <paramref name="providerType"/> whose units of work start no real transaction.
        /// </summary>
        internal static Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>> CreateAdapterContext(DataAccessProviderType providerType)
        {
            var context = new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>();
            context.Setup(unitOfWorkContext => unitOfWorkContext.ProviderType).Returns(providerType);
            context.Setup(unitOfWorkContext => unitOfWorkContext.Database).Returns(Databases.AdapterDatabase);
            context.Setup(unitOfWorkContext => unitOfWorkContext.TimeoutSecondsForDatabaseTasks).Returns(30);
            context.Setup(unitOfWorkContext => unitOfWorkContext.CreateUnitOfWork(It.IsAny<Databases>())).Returns(() => new UnitOfWork(new FakeDbConnection("adapter", []), 30));
            return context;
        }

        /// <summary>
        /// Replaces the value of the service's private field <paramref name="fieldName"/>: a repository the service builds
        /// itself, which a test replaces with a stand-in.
        /// </summary>
        internal static void SetField(object service, string fieldName, object value)
        {
            service.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, value);
        }

        /// <summary>
        /// Starts the service's <see cref="BackgroundService"/> ExecuteAsync with the host's <paramref name="stoppingToken"/>
        /// and returns its task, which is the host's ExecuteTask.
        /// </summary>
        internal static Task StartExecuteAsync(BackgroundService service, CancellationToken stoppingToken)
        {
            var executeAsync = typeof(BackgroundService).GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            return (Task)executeAsync.Invoke(service, new object[] { stoppingToken });
        }

        /// <summary>
        /// Asserts that <paramref name="run"/> ends within <see cref="PromptStopLimit"/>, cancelled, which the host records as
        /// a stop, not faulted, which it records as a failure.
        /// </summary>
        internal static async Task AssertEndsCanceledAsync(Task run)
        {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the service's own task, awaited only to see whether it ends in time.
            await Task.WhenAny(run, Task.Delay(PromptStopLimit, TestContext.Current.CancellationToken));
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            Assert.True(run.IsCompleted, $"The service was still running {PromptStopLimit.TotalSeconds:0} seconds after the adapter's stop signal: its retry went on.");
            Assert.True(run.IsCanceled, $"The service ended {run.Status}, not Canceled: {run.Exception?.GetBaseException().Message}");
        }

        /// <summary>
        /// Asserts that none of the captured <paramref name="events"/> ("level|message") is an error or a fatal error.
        /// </summary>
        internal static void AssertNoErrorLogged(IEnumerable<string> events)
        {
            var errors = events.Where(logEvent => logEvent.StartsWith("Error|", StringComparison.Ordinal) || logEvent.StartsWith("Fatal|", StringComparison.Ordinal)).ToList();
            Assert.True(errors.Count == 0, "The stop was logged as a failure:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }
    }
}
