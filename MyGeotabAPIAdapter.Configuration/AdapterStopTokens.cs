#nullable enable
using System;
using System.Threading;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// The stop signals that every service of an adapter shares (see <see cref="IAdapterStopTokens"/>). <see cref="AdapterStopSignaller"/> signals the stop when the host begins to stop. <see cref="IsStop(Exception, CancellationToken, IAdapterStopTokens?)"/> and <see cref="IsStopOrGraceEnd(Exception, CancellationToken, IAdapterStopTokens?)"/> tell a cancellation that the stop caused from any other, for the catch filters that let a stop pass through as itself.
    /// </summary>
    public sealed class AdapterStopTokens : IAdapterStopTokens, IDisposable
    {
        /// <summary>
        /// How long after the stop the <see cref="Grace"/> token is cancelled. Well within the host's shutdown timeout (30 seconds by default), so that work let finish under it can't make the host fail the stop.
        /// </summary>
        public static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(10);

        readonly CancellationTokenSource stoppingTokenSource = new();
        readonly CancellationTokenSource graceTokenSource = new();

        /// <inheritdoc/>
        public CancellationToken Stopping => stoppingTokenSource.Token;

        /// <inheritdoc/>
        public CancellationToken Grace => graceTokenSource.Token;

        /// <summary>
        /// Cancels <see cref="Stopping"/>, and <see cref="Grace"/> <see cref="GracePeriod"/> later. Calls after the first have no further effect.
        /// </summary>
        public void SignalStop()
        {
            if (stoppingTokenSource.IsCancellationRequested)
            {
                return;
            }
            graceTokenSource.CancelAfter(GracePeriod);
            stoppingTokenSource.Cancel();
        }

        /// <summary>
        /// Whether <paramref name="exception"/> is the adapter's stop rather than a failure: an <see cref="OperationCanceledException"/> (a <see cref="System.Threading.Tasks.TaskCanceledException"/> included) caught while <paramref name="stopToken"/> or <see cref="IAdapterStopTokens.Stopping"/> is cancelled. Any other exception, or a cancellation with neither token cancelled, such as a request's own timeout, is not a stop.
        /// </summary>
        /// <param name="exception">The exception caught.</param>
        /// <param name="stopToken">The caller's stop token: usually a service's stopping token linked with <see cref="IAdapterStopTokens.Stopping"/>.</param>
        /// <param name="adapterStopTokens">The adapter's stop signals. If <c>null</c>, only <paramref name="stopToken"/> counts.</param>
        /// <returns><c>true</c> if <paramref name="exception"/> is the adapter's stop.</returns>
        public static bool IsStop(Exception exception, CancellationToken stopToken, IAdapterStopTokens? adapterStopTokens)
        {
            return exception is OperationCanceledException && IsStopping(stopToken, adapterStopTokens);
        }

        /// <summary>
        /// Whether the adapter is stopping: <paramref name="stopToken"/> or <see cref="IAdapterStopTokens.Stopping"/> is cancelled. Both are checked because a linked token is cancelled just after the token it is linked to, so code that runs in between sees only the latter cancelled.
        /// </summary>
        /// <param name="stopToken">The caller's stop token: usually a service's stopping token linked with <see cref="IAdapterStopTokens.Stopping"/>.</param>
        /// <param name="adapterStopTokens">The adapter's stop signals. If <c>null</c>, only <paramref name="stopToken"/> counts.</param>
        /// <returns><c>true</c> if the adapter is stopping.</returns>
        public static bool IsStopping(CancellationToken stopToken, IAdapterStopTokens? adapterStopTokens)
        {
            return stopToken.IsCancellationRequested || (adapterStopTokens != null && adapterStopTokens.Stopping.IsCancellationRequested);
        }

        /// <summary>
        /// As <see cref="IsStop(Exception, CancellationToken, IAdapterStopTokens?)"/>, but a cancellation caught while <see cref="IAdapterStopTokens.Grace"/> is cancelled counts too: for work let run under the grace token, whose cancellation is the end of the grace period after the stop. <see cref="SignalStop"/> cancels <see cref="Grace"/> only after <see cref="Stopping"/>, so with this class the answer is the same as <see cref="IsStop(Exception, CancellationToken, IAdapterStopTokens?)"/>'s; this one states the intent where the grace token is in play, and holds for any <see cref="IAdapterStopTokens"/>.
        /// </summary>
        /// <param name="exception">The exception caught.</param>
        /// <param name="stopToken">The caller's stop token: usually a service's stopping token linked with <see cref="IAdapterStopTokens.Stopping"/>.</param>
        /// <param name="adapterStopTokens">The adapter's stop signals. If <c>null</c>, only <paramref name="stopToken"/> counts.</param>
        /// <returns><c>true</c> if <paramref name="exception"/> is the adapter's stop or the end of its grace period.</returns>
        public static bool IsStopOrGraceEnd(Exception exception, CancellationToken stopToken, IAdapterStopTokens? adapterStopTokens)
        {
            return IsStop(exception, stopToken, adapterStopTokens)
                || (exception is OperationCanceledException && adapterStopTokens != null && adapterStopTokens.Grace.IsCancellationRequested);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            stoppingTokenSource.Dispose();
            graceTokenSource.Dispose();
        }
    }
}
