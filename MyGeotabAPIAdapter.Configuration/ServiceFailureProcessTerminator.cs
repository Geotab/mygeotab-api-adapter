using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NLog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Ends the process abnormally when the host stops because a <see cref="BackgroundService"/> failed, so that a service manager set to restart the adapter on failure, such as Windows service recovery or systemd's <c>Restart=on-failure</c>, restarts it. Register it with <c>AddHostedService</c> before every other hosted service, so that its <see cref="StoppedAsync(CancellationToken)"/> runs after that of any other <see cref="IHostedLifecycleService"/>.
    /// <para>
    /// An exception that escapes a <see cref="BackgroundService"/>'s <c>ExecuteAsync</c>, rather than being caught by the service's own handler, reaches the host. With the default <see cref="BackgroundServiceExceptionBehavior.StopHost"/>, the host then stops every service gracefully and <c>RunAsync</c> returns normally, so the process would exit with code 0. Run as a Windows service, the host also reports the service to the Service Control Manager as stopped, after <see cref="IHostApplicationLifetime.ApplicationStopped"/>; recovery then sees a clean stop and doesn't restart it, and neither a non-zero exit code nor ending the process once <c>RunAsync</c> has returned changes that.
    /// </para>
    /// <para>
    /// Whether a service failed is decided at the moment the host begins to stop. A stop that was requested (a service stop, Ctrl+C, a termination signal) cancels the services only after that moment, so none has ended yet. A stop that the host began because a service failed finds that service's task already ended, faulted or canceled. A service that throws while it is being stopped, as some do when cancelled, therefore doesn't count. The check is registered when the host starts its services, after the host's own startup cancellation, so that it runs before a stop requested during startup cancels any service.
    /// </para>
    /// <para>
    /// That relies on one rule: no hosted service may end its <c>ExecuteAsync</c> from a callback registered on <see cref="IHostApplicationLifetime.ApplicationStopping"/>, for example by awaiting a task that such a callback completes. Callbacks run in the reverse order of their registration, so one registered after this check runs before it, and a service ended that way would be taken for one that failed, and its requested stop end the process with an error. Waiting on the stopping token passed to <c>ExecuteAsync</c> is fine: the host cancels it only after this check.
    /// </para>
    /// <para>
    /// The process is ended in <see cref="StoppedAsync(CancellationToken)"/>, which the host calls once every service's <c>StopAsync</c> has returned, so after every other service has stopped gracefully, and before it fires <see cref="IHostApplicationLifetime.ApplicationStopped"/> and reports the service as stopped.
    /// </para>
    /// </summary>
    public sealed class ServiceFailureProcessTerminator : IHostedLifecycleService
    {
        static readonly TimeSpan LogFlushTimeout = TimeSpan.FromSeconds(5);

        readonly IHostApplicationLifetime applicationLifetime;
        readonly IServiceProvider serviceProvider;
        readonly Action terminateProcess;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        IReadOnlyList<BackgroundService> backgroundServices = Array.Empty<BackgroundService>();
        volatile IReadOnlyList<string> servicesFailedBeforeStop = Array.Empty<string>();
        CancellationTokenRegistration applicationStoppingRegistration;

        /// <summary>
        /// Initializes a new instance of the <see cref="ServiceFailureProcessTerminator"/> class. It ends the process with <see cref="Process.Kill()"/>, as a service that logs a Fatal error does.
        /// </summary>
        /// <param name="applicationLifetime">The host's <see cref="IHostApplicationLifetime"/>.</param>
        /// <param name="serviceProvider">The host's services, from which the hosted services are taken once the host has created them.</param>
        public ServiceFailureProcessTerminator(IHostApplicationLifetime applicationLifetime, IServiceProvider serviceProvider)
            : this(applicationLifetime, serviceProvider, () => Process.GetCurrentProcess().Kill())
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ServiceFailureProcessTerminator"/> class with the action that ends the process.
        /// </summary>
        /// <param name="applicationLifetime">The host's <see cref="IHostApplicationLifetime"/>.</param>
        /// <param name="serviceProvider">The host's services, from which the hosted services are taken once the host has created them.</param>
        /// <param name="terminateProcess">Ends the process abnormally.</param>
        internal ServiceFailureProcessTerminator(IHostApplicationLifetime applicationLifetime, IServiceProvider serviceProvider, Action terminateProcess)
        {
            this.applicationLifetime = applicationLifetime;
            this.serviceProvider = serviceProvider;
            this.terminateProcess = terminateProcess;
        }

        /// <summary>
        /// Gets the names of the services that had failed when the host began to stop. Empty until then, and after a stop that was requested.
        /// </summary>
        public IReadOnlyList<string> ServicesFailedBeforeStop => servicesFailedBeforeStop;

        /// <inheritdoc/>
        public Task StartingAsync(CancellationToken cancellationToken)
        {
            // The host has created its hosted services by now; taking them any earlier would create every one of them before a Windows service reports that it has started.
            backgroundServices = serviceProvider.GetServices<IHostedService>().OfType<BackgroundService>().ToList();
            applicationStoppingRegistration = applicationLifetime.ApplicationStopping.Register(RecordServicesFailedBeforeStop);
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public async Task StoppedAsync(CancellationToken cancellationToken)
        {
            await applicationStoppingRegistration.DisposeAsync();
            var failedServices = servicesFailedBeforeStop;
            if (failedServices.Count == 0)
            {
                return;
            }

            try
            {
                logger.Fatal($"The adapter stopped because {string.Join(", ", failedServices)} failed with an unexpected error (see the \"BackgroundService failed\" error above). Ending the process with an error, so that a service manager set to restart the adapter on failure restarts it.");
                LogManager.Flush(LogFlushTimeout);
            }
            finally
            {
                terminateProcess();
            }
        }

        void RecordServicesFailedBeforeStop()
        {
            servicesFailedBeforeStop = backgroundServices
                .Where(service => service.ExecuteTask is Task executeTask && (executeTask.IsFaulted || executeTask.IsCanceled))
                .Select(service => service.GetType().Name)
                .ToList();
        }
    }
}
