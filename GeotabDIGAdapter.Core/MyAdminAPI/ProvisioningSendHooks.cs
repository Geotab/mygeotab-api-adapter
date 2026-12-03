namespace MyGeotabAPIAdapter.MyAdminAPI
{
    /// <summary>
    /// Steps a caller of <see cref="IMyAdminAPIHelper.ProvisionDeviceToAccountAsync"/> runs around each attempt that may reach MyAdmin. The DIG Adapter uses them to mark a device's queue record as sent before each attempt, and to clear that mark when MyAdmin rejects the attempt before processing it, so that a record whose request may have reached MyAdmin is never handed to MyAdmin again by the queue.
    /// </summary>
    public sealed class ProvisioningSendHooks
    {
        /// <summary>
        /// Awaited immediately before each attempt that may reach MyAdmin: the first, every retry of an attempt MyAdmin rejected before processing it, and the retry after a session expiry and a new login. It runs after the rate limiter's wait and before the request's own timeout starts, and is passed the call's <c>cancellationToken</c>. If it throws, other than by that token's cancellation, the attempt is not sent and the call throws a <see cref="MyGeotabAPIAdapter.Exceptions.MyAdminProvisioningRequestNotSentException"/> whose inner exception is the failure.
        /// </summary>
        public required Func<CancellationToken, Task> BeforeSendAsync { get; init; }

        /// <summary>
        /// Awaited when MyAdmin provably rejected an attempt before processing it (an HTTP 429, a connection that could not be made, or MyAdmin's answer that the session has expired), before the attempt's failure goes on to the retry policies. It takes no token: a caller that must finish it during a stop uses a token of its own. Its failure is logged at Warn and dropped, so that it never changes how the attempt's failure is handled.
        /// </summary>
        public required Func<Task> AfterRejectedBeforeProcessingAsync { get; init; }
    }
}
