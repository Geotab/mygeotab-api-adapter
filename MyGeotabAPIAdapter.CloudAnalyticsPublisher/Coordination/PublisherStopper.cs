using NLog;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// Interface for the one way the publisher ends itself: a refused start, or a stop at once while running. Either sets
    /// the process's exit code (the first reason given wins), cancels <see cref="StopToken"/> so that no further work
    /// starts, and asks the host to stop.
    /// </summary>
    public interface IPublisherStopper
    {
        /// <summary>
        /// Cancelled when the publisher refuses its start or stops at once.
        /// </summary>
        CancellationToken StopToken { get; }

        /// <summary>
        /// The process's exit code: <see cref="PublisherExitCodes.Success"/> until a stop sets another.
        /// </summary>
        int ExitCode { get; }

        /// <summary>
        /// Refuses the start, with <see cref="PublisherExitCodes.StartupRefused"/>.
        /// </summary>
        /// <param name="reason">The problem, naming what to fix.</param>
        /// <param name="exception">An exception whose stack is worth logging, or null.</param>
        void RefuseStart(string reason, Exception? exception = null);

        /// <summary>
        /// Stops at once, with <see cref="PublisherExitCodes.StoppedAtOnce"/>.
        /// </summary>
        /// <param name="reason">The reason, naming what was found.</param>
        /// <param name="exception">An exception whose stack is worth logging, or null.</param>
        void StopAtOnce(string reason, Exception? exception = null);
    }

    /// <summary>
    /// The <see cref="IPublisherStopper"/>.
    /// </summary>
    public sealed class PublisherStopper : IPublisherStopper, IDisposable
    {
        readonly IHostApplicationLifetime hostApplicationLifetime;
        readonly Action<int>? reportExitCode;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly CancellationTokenSource stopTokenSource = new();
        int exitCode = PublisherExitCodes.Success;
        int exitCodeRecorded;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherStopper"/> class.
        /// </summary>
        /// <param name="hostApplicationLifetime">The host, asked to stop.</param>
        /// <param name="reportExitCode">Given the exit code when a stop sets it, before the host is asked to stop; as a
        /// Windows service, it hands the code to the service manager, which otherwise sees a clean stop and doesn't
        /// restart the service. Null elsewhere: there the process's exit code is what <c>Main</c> returns.</param>
        public PublisherStopper(IHostApplicationLifetime hostApplicationLifetime, Action<int>? reportExitCode = null)
        {
            this.hostApplicationLifetime = hostApplicationLifetime;
            this.reportExitCode = reportExitCode;
        }

        /// <inheritdoc/>
        public CancellationToken StopToken => stopTokenSource.Token;

        /// <inheritdoc/>
        public int ExitCode => Volatile.Read(ref exitCode);

        /// <inheritdoc/>
        public void RefuseStart(string reason, Exception? exception = null)
        {
            Stop(PublisherExitCodes.StartupRefused, $"The Cloud Analytics Publisher can't start. {reason}", exception);
        }

        /// <inheritdoc/>
        public void StopAtOnce(string reason, Exception? exception = null)
        {
            Stop(PublisherExitCodes.StoppedAtOnce, $"The Cloud Analytics Publisher is stopping at once. {reason}", exception);
        }

        void Stop(int code, string message, Exception? exception)
        {
            if (Interlocked.CompareExchange(ref exitCodeRecorded, 1, 0) == 0)
            {
                Volatile.Write(ref exitCode, code);
                logger.Error(exception, message);
                reportExitCode?.Invoke(code);
            }
            else
            {
                // Already stopping for an earlier reason, which keeps its exit code.
                logger.Warn(exception, message);
            }
            try
            {
                stopTokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            hostApplicationLifetime.StopApplication();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            stopTokenSource.Dispose();
        }
    }
}
