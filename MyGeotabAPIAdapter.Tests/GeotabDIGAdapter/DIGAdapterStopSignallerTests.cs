using GeotabDIGAdapter;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
// The API Adapter's ServiceTracker has the same name, and the enclosing namespace wins over a using directive.
using DIGServiceTracker = GeotabDIGAdapter.ServiceTracker<MyGeotabAPIAdapter.Database.Models.DbGdaOServiceTracking>;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// How the Geotab DIG Adapter's shared stop signal (<see cref="AdapterStopSignaller"/>, <see cref="AdapterStopTokens"/>)
    /// works with <see cref="ServiceFailureProcessTerminator"/>. Each test runs a real host registered as the adapter's is:
    /// the terminator first, with an action in place of ending the process that only records that it was called, then the
    /// signaller, then two services that wait on the database as the adapter's do during an outage, each on its stopping
    /// token linked with the shared stop signal: one in a read of the service tracker whose cache never answers, one in
    /// the database transaction retry policy's wait between attempts.
    /// <para>
    /// The signal must reach every service as soon as the host begins to stop, and only after the terminator has checked
    /// which services had failed before the stop: a service it ended before that check would be taken for one that
    /// failed, and a requested stop would end the process with an error.
    /// </para>
    /// </summary>
    public class DIGAdapterStopSignallerTests
    {
        static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);

        // A stop that the shared signal ends takes milliseconds. Without it, the services would still end, cancelled by the
        // host one at a time, but the tests check which token ended each one.
        static readonly TimeSpan PromptStopLimit = TimeSpan.FromSeconds(5);

        // A failure that the database transaction retry policy retries, as it does every failure to open a connection
        // during a database outage. Its first wait between attempts is at least 2 seconds.
        const string OpenConnectionFailureMessage = "An exception occurred while attempting to get an open database connection.";

        /// <summary>
        /// What the services did, and the stand-in for ending the process.
        /// </summary>
        sealed class Probe
        {
            public TaskCompletionSource TrackerReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource DatabaseAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public ConcurrentDictionary<string, bool> EndedByTheSharedStopSignal { get; } = new();
            public volatile bool Terminated;

            /// <summary>
            /// Records how the service named <paramref name="serviceName"/> was cancelled: by the shared stop signal, before
            /// the host cancelled its own stopping token, or not. The first record counts. A service calls it from a callback
            /// on its linked token and again when its wait ends: whichever runs inside the call that cancels the linked token
            /// comes first. That is the callback, unless the wait ends inside that call, before the callback has run, and
            /// the service's exit unregisters it.
            /// </summary>
            public void RecordCancellation(string serviceName, CancellationToken stoppingToken, IAdapterStopTokens adapterStopTokens)
            {
                EndedByTheSharedStopSignal.TryAdd(serviceName, adapterStopTokens.Stopping.IsCancellationRequested && !stoppingToken.IsCancellationRequested);
            }
        }

        /// <summary>
        /// A host lifetime that does nothing, in place of the console or Windows service lifetime.
        /// </summary>
        sealed class NoOpHostLifetime : IHostLifetime
        {
            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// Reads its service tracking record, as a service's check of its prerequisite services does, from a tracker whose
        /// cache never answers, as during a database outage.
        /// </summary>
        sealed class TrackerReadingService(IAdapterStopTokens adapterStopTokens, DIGServiceTracker serviceTracker, Probe probe) : BackgroundService
        {
            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
                var stopToken = stopTokenSource.Token;
                using var registration = stopToken.Register(() => probe.RecordCancellation(nameof(TrackerReadingService), stoppingToken, adapterStopTokens));
                try
                {
                    var read = serviceTracker.GetDbOServiceTrackingRecordAsync(DIGAdapterService.TelemetryDataService, stopToken);
                    probe.TrackerReadStarted.TrySetResult();
                    await read;
                }
                catch (OperationCanceledException)
                {
                    probe.RecordCancellation(nameof(TrackerReadingService), stoppingToken, adapterStopTokens);
                    throw;
                }
            }
        }

        /// <summary>
        /// Runs a database transaction through the transaction retry policy, which fails to open its connection every time,
        /// as during a database outage.
        /// </summary>
        sealed class DatabaseRetryingService(IAdapterStopTokens adapterStopTokens, Probe probe) : BackgroundService
        {
            readonly IAsyncPolicy asyncRetryPolicyForDatabaseTransactions = DatabaseResilienceHelper.CreateAsyncRetryPolicyForDatabaseTransactions<Exception>(LogManager.GetCurrentClassLogger());

            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                using var stopTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, adapterStopTokens.Stopping);
                var stopToken = stopTokenSource.Token;
                using var registration = stopToken.Register(() => probe.RecordCancellation(nameof(DatabaseRetryingService), stoppingToken, adapterStopTokens));
                try
                {
                    await asyncRetryPolicyForDatabaseTransactions.ExecuteAsync((pollyContext, _) =>
                    {
                        probe.DatabaseAttempted.TrySetResult();
                        throw new Exception(OpenConnectionFailureMessage);
                    }, new Context(), stopToken);
                }
                catch (OperationCanceledException)
                {
                    probe.RecordCancellation(nameof(DatabaseRetryingService), stoppingToken, adapterStopTokens);
                    throw;
                }
            }
        }

        /// <summary>
        /// Creates a service tracker whose cache holds a record for every service until <paramref name="cacheAnswers"/>
        /// says otherwise, and then never answers.
        /// </summary>
        static DIGServiceTracker CreateTracker(Func<bool> cacheAnswers)
        {
            var cache = new Mock<IGenericGenericDbObjectCache<DbGdaOServiceTracking, AdapterGenericDbObjectCache<DbGdaOServiceTracking>>>();
            var neverAnswers = new TaskCompletionSource<DbGdaOServiceTracking>();
            cache
                .Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>()))
                .Returns((string serviceId) => cacheAnswers()
                    ? Task.FromResult(new DbGdaOServiceTracking { ServiceId = serviceId, RecordLastChangedUtc = DateTime.UtcNow })
                    : neverAnswers.Task);
            return new DIGServiceTracker(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbGdaOServiceTracking>>(),
                cache.Object, Mock.Of<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(), _ => Mock.Of<IBaseRepository<DbGdaOServiceTracking>>());
        }

        /// <summary>
        /// Builds the host, registered in the adapter's order, and returns it with its terminator and stop tokens.
        /// </summary>
        static (IHost host, ServiceFailureProcessTerminator terminator, AdapterStopTokens adapterStopTokens) BuildHost(Probe probe)
        {
            var cacheAnswers = true;
            var serviceTracker = CreateTracker(() => cacheAnswers);
            cacheAnswers = false;

            var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IHostLifetime, NoOpHostLifetime>();
                    services.AddSingleton(probe);
                    services.AddSingleton(serviceTracker);
                    services.AddSingleton<AdapterStopTokens>();
                    services.AddSingleton<IAdapterStopTokens>(serviceProvider => serviceProvider.GetRequiredService<AdapterStopTokens>());
                    services.AddHostedService(serviceProvider => new ServiceFailureProcessTerminator(
                        serviceProvider.GetRequiredService<IHostApplicationLifetime>(), serviceProvider, () => probe.Terminated = true));
                    services.AddHostedService<AdapterStopSignaller>();
                    services.AddHostedService<TrackerReadingService>();
                    services.AddHostedService<DatabaseRetryingService>();
                })
                .Build();
            var terminator = host.Services.GetServices<IHostedService>().OfType<ServiceFailureProcessTerminator>().Single();
            return (host, terminator, host.Services.GetRequiredService<AdapterStopTokens>());
        }

        /// <summary>
        /// Starts the host and waits until both services are waiting on the database.
        /// </summary>
        static async Task StartAndWaitForTheOutageAsync(IHost host, Probe probe, CancellationToken cancellationToken)
        {
            await host.StartAsync(cancellationToken).WaitAsync(HostTimeout, cancellationToken);
            await probe.TrackerReadStarted.Task.WaitAsync(HostTimeout, cancellationToken);
            await probe.DatabaseAttempted.Task.WaitAsync(HostTimeout, cancellationToken);
            // In the retry policy's first wait, which lasts at least 2 seconds.
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }

        static void AssertEveryServiceEndedByTheSharedStopSignal(Probe probe)
        {
            Assert.True(probe.EndedByTheSharedStopSignal.TryGetValue(nameof(TrackerReadingService), out var trackerReader) && trackerReader,
                $"{nameof(TrackerReadingService)} was not ended by the shared stop signal.");
            Assert.True(probe.EndedByTheSharedStopSignal.TryGetValue(nameof(DatabaseRetryingService), out var databaseRetrier) && databaseRetrier,
                $"{nameof(DatabaseRetryingService)} was not ended by the shared stop signal.");
        }

        /// <summary>
        /// A stop requested as a service manager, Ctrl+C or a termination signal requests it: with
        /// <see cref="IHostApplicationLifetime.StopApplication"/>, while the host runs.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task ARequestedStop_DuringADatabaseOutage_EndsEveryServiceByTheSharedSignal_AndDoesNotEndTheProcess()
        {
            var probe = new Probe();
            var (host, terminator, adapterStopTokens) = BuildHost(probe);
            using (host)
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var applicationLifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
                applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
                var stopping = adapterStopTokens.Stopping;
                var grace = adapterStopTokens.Grace;
                var run = host.RunAsync(TestContext.Current.CancellationToken);
                await started.Task.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
                await probe.TrackerReadStarted.Task.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
                await probe.DatabaseAttempted.Task.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

                applicationLifetime.StopApplication();
                // The run disposes the host, and the stop tokens' sources with it.
                await run.WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken);

                Assert.True(stopping.IsCancellationRequested);
                Assert.False(grace.IsCancellationRequested);
            }

            Assert.Empty(terminator.ServicesFailedBeforeStop);
            Assert.False(probe.Terminated);
            AssertEveryServiceEndedByTheSharedStopSignal(probe);
        }

        /// <summary>
        /// The host stopped directly (<see cref="IHost.StopAsync(CancellationToken)"/>), with no prior
        /// <see cref="IHostApplicationLifetime.StopApplication"/>. The host then calls the lifecycle services'
        /// <c>StoppingAsync</c> before it fires <see cref="IHostApplicationLifetime.ApplicationStopping"/>, so the signal
        /// must not be sent until the terminator's check has run.
        /// </summary>
        [Fact(Timeout = 60000)]
        public async Task TheHostStoppedDirectly_DuringADatabaseOutage_EndsEveryServiceByTheSharedSignal_AndDoesNotEndTheProcess()
        {
            var probe = new Probe();
            var (host, terminator, adapterStopTokens) = BuildHost(probe);
            using (host)
            {
                await StartAndWaitForTheOutageAsync(host, probe, TestContext.Current.CancellationToken);

                await host.StopAsync(TestContext.Current.CancellationToken).WaitAsync(PromptStopLimit, TestContext.Current.CancellationToken);

                Assert.True(adapterStopTokens.Stopping.IsCancellationRequested);
                Assert.False(adapterStopTokens.Grace.IsCancellationRequested);
            }

            Assert.Empty(terminator.ServicesFailedBeforeStop);
            Assert.False(probe.Terminated);
            AssertEveryServiceEndedByTheSharedStopSignal(probe);
        }

        /// <summary>
        /// The grace token is cancelled <see cref="AdapterStopTokens.GracePeriod"/> after the stop signal, not with it.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task SignalStop_CancelsStoppingAtOnce_AndGraceAfterTheGracePeriod()
        {
            using var adapterStopTokens = new AdapterStopTokens();
            var stopSignalled = DateTime.UtcNow;

            adapterStopTokens.SignalStop();

            Assert.True(adapterStopTokens.Stopping.IsCancellationRequested);
            Assert.False(adapterStopTokens.Grace.IsCancellationRequested);
            var graceCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = adapterStopTokens.Grace.Register(() => graceCancelled.TrySetResult());
            await graceCancelled.Task.WaitAsync(AdapterStopTokens.GracePeriod + TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            var elapsed = DateTime.UtcNow - stopSignalled;
            Assert.True(elapsed >= AdapterStopTokens.GracePeriod - TimeSpan.FromMilliseconds(100), $"The grace token was cancelled {elapsed.TotalSeconds:0.0} s after the stop signal.");
        }
    }
}
