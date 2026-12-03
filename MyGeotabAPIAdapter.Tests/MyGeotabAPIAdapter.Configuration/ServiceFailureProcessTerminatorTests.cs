using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Whether the process is ended abnormally when the host stops. Each test runs a real host, with <see cref="ServiceFailureProcessTerminator"/> registered first as in the adapters, test services, and an action in place of ending the process that only records that it was called. The host's default <see cref="BackgroundServiceExceptionBehavior.StopHost"/> applies, as in the adapters.
    /// </summary>
    public class ServiceFailureProcessTerminatorTests
    {
        const string Terminated = "terminated";
        const string HostLifetimeStopped = "host lifetime stopped";
        const string RunsUntilStoppedServiceStopped = nameof(RunsUntilStoppedService) + " stopped";
        static readonly TimeSpan HostTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// What happened, in order.
        /// </summary>
        sealed class EventLog
        {
            readonly ConcurrentQueue<string> events = new();
            public void Add(string name) => events.Enqueue(name);
            public string[] Events => events.ToArray();
        }

        /// <summary>
        /// Gates that a test opens to control when services start, and signals that services give.
        /// </summary>
        sealed class Gates
        {
            public TaskCompletionSource SlowStartMayFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource CancelledSynchronouslyServiceRunning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource SlowStartBegun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// A host lifetime that does nothing but record its stop. A Windows service's lifetime reports the service as stopped there, so the process must have been ended before it.
        /// </summary>
        sealed class RecordingHostLifetime(EventLog eventLog) : IHostLifetime
        {
            public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken)
            {
                eventLog.Add(HostLifetimeStopped);
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// Runs until stopped, and records its stop.
        /// </summary>
        sealed class RunsUntilStoppedService(EventLog eventLog) : BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);

            public override async Task StopAsync(CancellationToken cancellationToken)
            {
                await base.StopAsync(cancellationToken);
                eventLog.Add(RunsUntilStoppedServiceStopped);
            }
        }

        /// <summary>
        /// Fails with an exception that escapes ExecuteAsync, as a database error in a processor's wait for its prerequisite services does.
        /// </summary>
        sealed class FailingService : BackgroundService
        {
            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                await Task.Delay(100, stoppingToken);
                throw new InvalidOperationException("Simulated failure.");
            }
        }

        /// <summary>
        /// Fails as soon as it starts.
        /// </summary>
        sealed class FailsAtOnceService : BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken) => throw new InvalidOperationException("Simulated failure.");
        }

        /// <summary>
        /// Ends with an <see cref="OperationCanceledException"/> of its own, before any stop is requested, which the host treats as a failure too.
        /// </summary>
        sealed class SelfCancellingService : BackgroundService
        {
            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                await Task.Delay(100, stoppingToken);
                using var ownCancellation = new CancellationTokenSource();
                await ownCancellation.CancelAsync();
                ownCancellation.Token.ThrowIfCancellationRequested();
            }
        }

        /// <summary>
        /// Throws an ordinary exception when cancelled, as some of the adapter's processors do while the adapter is being stopped. The host logs that as a failed service even though the stop was requested.
        /// </summary>
        sealed class ThrowsWhenStoppedService : BackgroundService
        {
            protected override async Task ExecuteAsync(CancellationToken stoppingToken)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    throw new Exception("Process cancelled.");
                }
            }
        }

        /// <summary>
        /// Ends, canceled, in the same call that cancels it: its task completes inside the cancellation callback.
        /// </summary>
        sealed class CancelledSynchronouslyService(Gates gates) : BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken)
            {
                // Without RunContinuationsAsynchronously, so that the task, and the BackgroundService's task that waits on it, complete inside the cancellation callback.
                var completion = new TaskCompletionSource();
                stoppingToken.Register(() => completion.TrySetCanceled(stoppingToken));
                gates.CancelledSynchronouslyServiceRunning.TrySetResult();
                return completion.Task;
            }
        }

        /// <summary>
        /// Takes until the test lets it finish to start, as a processor whose start waits on the database does; services registered after it don't start until then.
        /// </summary>
        sealed class SlowStartService(Gates gates) : IHostedService
        {
            public async Task StartAsync(CancellationToken cancellationToken)
            {
                gates.SlowStartBegun.TrySetResult();
                await gates.SlowStartMayFinish.Task.WaitAsync(HostTimeout);
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// Disabled, as a processor turned off in configuration is: it doesn't call base.StartAsync, so it has no ExecuteTask.
        /// </summary>
        sealed class DisabledService : BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
            public override Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }

        /// <summary>
        /// Builds a host with <see cref="ServiceFailureProcessTerminator"/> registered first, then the services that <paramref name="addServices"/> adds.
        /// </summary>
        static (IHost host, ServiceFailureProcessTerminator terminator) BuildHost(Action<IServiceCollection> addServices, EventLog eventLog, Gates gates)
        {
            var host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<IHostLifetime, RecordingHostLifetime>();
                    services.AddSingleton(eventLog);
                    services.AddSingleton(gates);
                    services.AddHostedService(serviceProvider => new ServiceFailureProcessTerminator(
                        serviceProvider.GetRequiredService<IHostApplicationLifetime>(), serviceProvider, () => eventLog.Add(Terminated)));
                    addServices(services);
                })
                .Build();
            var terminator = host.Services.GetServices<IHostedService>().OfType<ServiceFailureProcessTerminator>().Single();
            return (host, terminator);
        }

        /// <summary>
        /// Starts the host, then stops it as a service stop or Ctrl+C does.
        /// </summary>
        static async Task StartThenRequestStopAsync(IHost host, CancellationToken cancellationToken)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applicationLifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
            var run = host.RunAsync(cancellationToken);
            await started.Task.WaitAsync(HostTimeout, cancellationToken);
            applicationLifetime.StopApplication();
            await run.WaitAsync(HostTimeout, cancellationToken);
        }

        /// <summary>
        /// Runs the host until <see cref="SlowStartService"/> has begun to start, calls <paramref name="actWhileStarting"/>, lets the start finish, and waits for the host's run to end. Returns the exception the run ended with, if any: an exception that escapes the adapter's Main crashes the process, which a service manager treats as a failure.
        /// </summary>
        static async Task<Exception> RunWithSlowStartAsync(IHost host, Gates gates, Func<Task> actWhileStarting, CancellationToken cancellationToken)
        {
            var run = host.RunAsync(cancellationToken);
            await gates.SlowStartBegun.Task.WaitAsync(HostTimeout, cancellationToken);
            await actWhileStarting();
            gates.SlowStartMayFinish.TrySetResult();
            try
            {
                await run.WaitAsync(HostTimeout, cancellationToken);
                return null;
            }
            catch (Exception ex) when (ex is not TimeoutException)
            {
                return ex;
            }
        }

        [Fact(Timeout = 60000)]
        public async Task AServiceThatFails_EndsTheProcess_AfterEveryOtherServiceHasStopped_AndBeforeTheHostLifetimeStops()
        {
            var eventLog = new EventLog();
            var (host, terminator) = BuildHost(services => services.AddHostedService<RunsUntilStoppedService>().AddHostedService<FailingService>(), eventLog, new Gates());
            using (host)
            {
                await host.RunAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            }

            Assert.Equal(new[] { RunsUntilStoppedServiceStopped, Terminated, HostLifetimeStopped }, eventLog.Events);
            Assert.Equal(new[] { nameof(FailingService) }, terminator.ServicesFailedBeforeStop);
        }

        [Fact(Timeout = 60000)]
        public async Task AServiceEndedByItsOwnCancellation_EndsTheProcess()
        {
            var eventLog = new EventLog();
            var (host, terminator) = BuildHost(services => services.AddHostedService<RunsUntilStoppedService>().AddHostedService<SelfCancellingService>(), eventLog, new Gates());
            using (host)
            {
                await host.RunAsync(TestContext.Current.CancellationToken).WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
            }

            Assert.Equal(new[] { RunsUntilStoppedServiceStopped, Terminated, HostLifetimeStopped }, eventLog.Events);
            Assert.Equal(new[] { nameof(SelfCancellingService) }, terminator.ServicesFailedBeforeStop);
        }

        [Fact(Timeout = 60000)]
        public async Task ARequestedStop_DoesNotEndTheProcess()
        {
            var eventLog = new EventLog();
            var (host, terminator) = BuildHost(services => services.AddHostedService<RunsUntilStoppedService>().AddHostedService<DisabledService>(), eventLog, new Gates());
            using (host)
            {
                await StartThenRequestStopAsync(host, TestContext.Current.CancellationToken);
            }

            Assert.Equal(new[] { RunsUntilStoppedServiceStopped, HostLifetimeStopped }, eventLog.Events);
            Assert.Empty(terminator.ServicesFailedBeforeStop);
        }

        [Fact(Timeout = 60000)]
        public async Task AServiceThatThrowsWhileBeingStopped_DoesNotEndTheProcess()
        {
            var eventLog = new EventLog();
            var (host, terminator) = BuildHost(services => services.AddHostedService<RunsUntilStoppedService>().AddHostedService<ThrowsWhenStoppedService>(), eventLog, new Gates());
            using (host)
            {
                await StartThenRequestStopAsync(host, TestContext.Current.CancellationToken);
            }

            Assert.DoesNotContain(Terminated, eventLog.Events);
            Assert.Empty(terminator.ServicesFailedBeforeStop);
        }

        [Fact(Timeout = 60000)]
        public async Task AStopRequestedWhileServicesAreStarting_DoesNotEndTheProcess()
        {
            // A stop requested during startup cancels the services already started, through the host's startup cancellation, in the same call that begins the stop. A service whose task completes inside that call must not be taken for one that failed.
            var eventLog = new EventLog();
            var gates = new Gates();
            var (host, terminator) = BuildHost(services => services.AddHostedService<CancelledSynchronouslyService>().AddHostedService<SlowStartService>(), eventLog, gates);
            using (host)
            {
                await RunWithSlowStartAsync(host, gates, async () =>
                {
                    await gates.CancelledSynchronouslyServiceRunning.Task.WaitAsync(HostTimeout, TestContext.Current.CancellationToken);
                    host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                }, TestContext.Current.CancellationToken);
            }

            Assert.Empty(terminator.ServicesFailedBeforeStop);
            Assert.DoesNotContain(Terminated, eventLog.Events);
        }

        [Fact(Timeout = 60000)]
        public async Task AServiceThatFailsWhileOthersAreStarting_EndsTheProcess()
        {
            var eventLog = new EventLog();
            var gates = new Gates();
            var (host, terminator) = BuildHost(services => services.AddHostedService<FailsAtOnceService>().AddHostedService<SlowStartService>(), eventLog, gates);
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());
            Exception runException;
            using (host)
            {
                runException = await RunWithSlowStartAsync(host, gates, () => stopping.Task.WaitAsync(HostTimeout, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
            }

            Assert.Null(runException);
            Assert.Equal(new[] { Terminated, HostLifetimeStopped }, eventLog.Events);
            Assert.Equal(new[] { nameof(FailsAtOnceService) }, terminator.ServicesFailedBeforeStop);
        }
    }
}
