#nullable enable
using Microsoft.Extensions.Hosting;
using NLog;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Services
{
    /// <summary>
    /// A <see cref="BackgroundService"/> that keeps this copy's writer status rows in the Cloud Analytics Publisher's schema
    /// current, with the batch manifest switched on: every <see cref="DefaultHeartbeatInterval"/> it refreshes their
    /// heartbeat, since a writer service's own loop can sleep far longer, and at a clean stop it marks them stopped. Program.cs
    /// registers it only with the switch on, and before the writer services, so that it stops after all of them.
    /// </summary>
    class GcapWriterHeartbeatService : BackgroundService
    {
        /// <summary>
        /// How often the heartbeat is refreshed.
        /// </summary>
        internal static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromMinutes(2);

        string CurrentClassName { get => $"{GetType().Assembly.GetName().Name}.{GetType().Name} (v{GetType().Assembly.GetName().Version})"; }

        readonly IGcapWriterStatusReporter gcapWriterStatusReporter;
        readonly TimeSpan heartbeatInterval;
        readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapWriterHeartbeatService"/> class.
        /// </summary>
        public GcapWriterHeartbeatService(IGcapWriterStatusReporter gcapWriterStatusReporter)
            : this(gcapWriterStatusReporter, DefaultHeartbeatInterval)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="GcapWriterHeartbeatService"/> class with another interval, for tests.
        /// </summary>
        internal GcapWriterHeartbeatService(IGcapWriterStatusReporter gcapWriterStatusReporter, TimeSpan heartbeatInterval)
        {
            this.gcapWriterStatusReporter = gcapWriterStatusReporter;
            this.heartbeatInterval = heartbeatInterval;
        }

        /// <summary>
        /// Refreshes the heartbeat at each interval until the service is stopped.
        /// </summary>
        /// <param name="stoppingToken"></param>
        /// <returns></returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(heartbeatInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await gcapWriterStatusReporter.RefreshHeartbeatsAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The service is stopping.
            }
        }

        /// <summary>
        /// Starts the current <see cref="GcapWriterHeartbeatService"/> instance.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            logger.Info($"******** STARTING SERVICE: {CurrentClassName}");
            await base.StartAsync(cancellationToken);
        }

        /// <summary>
        /// Stops the current <see cref="GcapWriterHeartbeatService"/> instance: ends the heartbeat, waiting for a refresh in
        /// progress, then marks this copy's rows stopped, so that no refresh follows the stop.
        /// </summary>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/>.</param>
        /// <returns></returns>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            await gcapWriterStatusReporter.MarkStoppedAsync();
            logger.Info($"******** STOPPED SERVICE: {CurrentClassName} ********");
        }
    }
}
