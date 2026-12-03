using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using NLog;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher
{
    /// <summary>
    /// Reports a start refused before the publisher's host could be built: a setting the publisher refuses, an
    /// <c>appsettings.json</c> it can't read, or any other failure in building the host. As a Windows service, such a
    /// failure would otherwise end the process before the service manager saw the service start, so the manager would
    /// report a start that timed out and its recovery actions would never restart the service. This host connects to the
    /// manager instead, so that the service starts, waits a short delay that gives the manager time to see the service
    /// running, and then refuses the start through a <see cref="PublisherStopper"/> as every later refusal does: the
    /// service stops in order with exit code 1, and recovery restarts it. If the host is stopped during the delay (an
    /// operator stopped the service), the refusal's reason is logged and the stop keeps exit code 0.
    /// </summary>
    internal static class StartupRefusalHost
    {
        /// <summary>
        /// Builds the refusal host from <paramref name="hostBuilder"/>, runs it until it stops, and returns the exit code:
        /// <see cref="PublisherExitCodes.StartupRefused"/> once the refusal has stopped it, or
        /// <see cref="PublisherExitCodes.Success"/> if it was stopped during the delay.
        /// </summary>
        /// <param name="hostBuilder">A host builder that reads no settings, configured with the host's lifetime and
        /// logging.</param>
        /// <param name="reason">The refusal's reason, naming what to fix, or pointing at the error logged before.</param>
        /// <param name="exitCodeReporter">Returns, from the host's services, what hands the exit code to the service
        /// manager, or null when there's none to hand it to.</param>
        /// <param name="refusalDelay">How long the host waits, once started, before it refuses the start.</param>
        /// <param name="timeProvider">The clock the delay is waited on.</param>
        /// <returns>The stopper's exit code.</returns>
        public static async Task<int> RunAsync(IHostBuilder hostBuilder, string reason, Func<IServiceProvider, Action<int>?> exitCodeReporter, TimeSpan refusalDelay, TimeProvider timeProvider)
        {
            hostBuilder.ConfigureServices(services => services
                .AddSingleton(serviceProvider => new PublisherStopper(serviceProvider.GetRequiredService<IHostApplicationLifetime>(), exitCodeReporter(serviceProvider)))
                .AddHostedService(serviceProvider => new RefusalService(serviceProvider.GetRequiredService<PublisherStopper>(), reason, refusalDelay, timeProvider)));
            var host = hostBuilder.Build();
            // Resolved before the run, which disposes the host's services when it ends.
            var stopper = host.Services.GetRequiredService<PublisherStopper>();
            await host.RunAsync();
            return stopper.ExitCode;
        }

        /// <summary>
        /// The refusal host's one hosted service: its start returns at once, leaving a background task that waits the
        /// refusal delay and then refuses the start. If the host stops first, the wait is cancelled and the refusal's
        /// reason is logged instead, without refusing, so the stop keeps exit code 0; the stop waits for that task, so
        /// nothing of it runs after the host has stopped.
        /// </summary>
        sealed class RefusalService : IHostedService, IDisposable
        {
            readonly Logger logger = LogManager.GetCurrentClassLogger();
            readonly PublisherStopper stopper;
            readonly string reason;
            readonly TimeSpan refusalDelay;
            readonly TimeProvider timeProvider;
            readonly CancellationTokenSource stopping = new();
            Task refusal = Task.CompletedTask;

            public RefusalService(PublisherStopper stopper, string reason, TimeSpan refusalDelay, TimeProvider timeProvider)
            {
                this.stopper = stopper;
                this.reason = reason;
                this.refusalDelay = refusalDelay;
                this.timeProvider = timeProvider;
            }

            public Task StartAsync(CancellationToken cancellationToken)
            {
                refusal = RefuseAfterDelayAsync();
                return Task.CompletedTask;
            }

            async Task RefuseAfterDelayAsync()
            {
                try
                {
                    await Task.Delay(refusalDelay, timeProvider, stopping.Token);
                }
                catch (OperationCanceledException)
                {
                    // Stopped during the delay: the stop keeps its exit code, and the reason isn't lost.
                    logger.Error($"The Cloud Analytics Publisher can't start. {reason}");
                    return;
                }
                logger.Info("Reporting the refused start to the Windows service manager.");
                stopper.RefuseStart(reason);
            }

            public async Task StopAsync(CancellationToken cancellationToken)
            {
                await stopping.CancelAsync();
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the refusal is this service's own, started by StartAsync.
                await refusal;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            }

            public void Dispose()
            {
                stopping.Dispose();
            }
        }
    }
}
