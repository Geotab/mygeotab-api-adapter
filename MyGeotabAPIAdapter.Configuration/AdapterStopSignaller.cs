using Microsoft.Extensions.Hosting;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Signals the stop of every service of an adapter at once (<see cref="AdapterStopTokens.SignalStop"/>) when the host begins to stop, before the host stops its hosted services one at a time. Register it with <c>AddHostedService</c> right after <see cref="ServiceFailureProcessTerminator"/> and before every other hosted service.
    /// <para>
    /// The signal is sent from <see cref="StoppingAsync(CancellationToken)"/>, not from a callback on <see cref="IHostApplicationLifetime.ApplicationStopping"/>. <see cref="ServiceFailureProcessTerminator"/> decides whether a service failed by looking, from its own callback on <see cref="IHostApplicationLifetime.ApplicationStopping"/>, at which services had already ended when the host began to stop; a service ended by a callback registered after that one would run first and be taken for one that failed, and its requested stop would end the process with an error (see the terminator's remarks). The host calls <see cref="StoppingAsync(CancellationToken)"/> before it stops any hosted service.
    /// </para>
    /// <para>
    /// The order inside <see cref="StoppingAsync(CancellationToken)"/> matters for the same reason. A stop requested by a service manager or a signal calls <see cref="IHostApplicationLifetime.StopApplication"/> first, but the host's own stop can begin on another thread before that call has run every <see cref="IHostApplicationLifetime.ApplicationStopping"/> callback, the terminator's included; and a host stopped directly (<c>IHost.StopAsync</c>) calls <see cref="StoppingAsync(CancellationToken)"/> before <see cref="IHostApplicationLifetime.StopApplication"/>. So <see cref="StoppingAsync(CancellationToken)"/> calls <see cref="IHostApplicationLifetime.StopApplication"/> itself first: it returns only once every <see cref="IHostApplicationLifetime.ApplicationStopping"/> callback has run (it runs them, or waits for the call already running them), so the terminator has made its check before any service is cancelled.
    /// </para>
    /// </summary>
    public sealed class AdapterStopSignaller : IHostedLifecycleService
    {
        readonly IHostApplicationLifetime applicationLifetime;
        readonly AdapterStopTokens adapterStopTokens;

        /// <summary>
        /// Initializes a new instance of the <see cref="AdapterStopSignaller"/> class.
        /// </summary>
        /// <param name="applicationLifetime">The host's <see cref="IHostApplicationLifetime"/>.</param>
        /// <param name="adapterStopTokens">The <see cref="AdapterStopTokens"/> to signal.</param>
        public AdapterStopSignaller(IHostApplicationLifetime applicationLifetime, AdapterStopTokens adapterStopTokens)
        {
            this.applicationLifetime = applicationLifetime;
            this.adapterStopTokens = adapterStopTokens;
        }

        /// <inheritdoc/>
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StoppingAsync(CancellationToken cancellationToken)
        {
            // First, so that every ApplicationStopping callback - ServiceFailureProcessTerminator's check of which services
            // had failed before the stop among them - has run before any service is cancelled. See the remarks on this class.
            applicationLifetime.StopApplication();
            adapterStopTokens.SignalStop();
            return Task.CompletedTask;
        }

        /// <inheritdoc/>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <inheritdoc/>
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
