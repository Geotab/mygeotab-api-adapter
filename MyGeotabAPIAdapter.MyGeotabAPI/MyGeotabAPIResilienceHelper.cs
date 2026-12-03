using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.Web;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Retry;
using Polly.Wrap;
using System;
using System.Threading;

namespace MyGeotabAPIAdapter.MyGeotabAPI
{
    /// <summary>
    /// A helper class for enhancing application resiliency through the provision of policies that retry MyGeotab API calls that encounter unhandled exceptions (rather than simply failing on the first attempt when the exception may be transient in nature). The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout (and the MyGeotab API client's request timeout), and a retry uses the same timeout.
    /// </summary>
    public static class MyGeotabAPIResilienceHelper
    {
        static string DefaultErrorMessagePrefix { get => $"{nameof(MyGeotabAPIResilienceHelper)} process caught an exception"; }

        // Known MyGeotab API connextivity-related exception detail constants.
        public const string MyGeotabConnectionExceptionMessage_DbUnavailableException = "DbUnavailableException";
        public const string MyGeotabConnectionExceptionMessage_HttpRequestException_Connection_refused = "HttpRequestException Connection refused";
        public const string MyGeotabConnectionExceptionMessage_ServiceUnavailableException_Service_temporarily_unavailable = "ServiceUnavailableException Service temporarily unavailable";

        // The text that names an ArgumentException-family server error type in an exception's message.
        public const string MyGeotabExceptionType_ArgumentException = "ArgumentException";

        /// <summary>
        /// The maximum allowed number of retries for each MyGeotab API call.
        /// </summary>
        public static int MaxRetries { get => 1000000; } // Essentially unlimited.

        // Polly context variable names:
        public static string PollyContextKeyCallTimeoutTimeSpan { get => "CallTimeoutTimeSpan"; }
        public static string PollyContextKeyCancellationToken { get => "CancellationToken"; }

        /// <summary>
        /// Creates the Polly <see cref="Context"/> for a MyGeotab API call executed through the policies created by <see cref="CreateAsyncPolicyWrapForMyGeotabAPICalls{TException}(ExceptionHelper, Logger)"/>. The context carries the call's timeout, which the retry policies include in the line they log for each retry, and the caller's <paramref name="cancellationToken"/>, if the call has one: once the caller has cancelled the call, the retry policies log nothing for it, and the cancellation ends the call. A retry policy's callback has no token parameter of its own, so the token travels in the context.
        /// </summary>
        /// <param name="timeoutSeconds">The call's timeout, in seconds, which applies to each attempt.</param>
        /// <param name="cancellationToken">The caller's <see cref="CancellationToken"/> for the call, if any. This must be the caller's own token, not a token linked to the call's timeout, so that a timed-out attempt is still logged as a retry.</param>
        /// <returns>A <see cref="Context"/> with the call's timeout and the caller's cancellation token set.</returns>
        public static Context CreateContextForMyGeotabAPICall(int timeoutSeconds, CancellationToken cancellationToken = default)
        {
            var context = new Context();
            context[PollyContextKeyCallTimeoutTimeSpan] = TimeSpan.FromSeconds(timeoutSeconds);
            context[PollyContextKeyCancellationToken] = cancellationToken;
            return context;
        }

        /// <summary>
        /// Gets the call's timeout, for logging, from a Polly <see cref="Context"/> created by <see cref="CreateContextForMyGeotabAPICall(int, CancellationToken)"/>. Never throws: a context without the timeout gives "unknown", since an exception thrown from a retry policy's callback would escape the policy and end the call.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns>The call's timeout as text, or "unknown" if not set.</returns>
        static string GetCallTimeoutTextFromContext(Context context)
        {
            if (context != null && context.TryGetValue(PollyContextKeyCallTimeoutTimeSpan, out var callTimeout) && callTimeout is TimeSpan timeSpan)
            {
                return timeSpan.ToString();
            }
            return "unknown";
        }

        /// <summary>
        /// Indicates whether the caller's cancellation token in a Polly <see cref="Context"/> created by <see cref="CreateContextForMyGeotabAPICall(int, CancellationToken)"/> has been cancelled.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns><c>true</c> if the caller has cancelled the call; otherwise (including when the context has no token), <c>false</c>.</returns>
        static bool IsCallCancelledByCaller(Context context)
        {
            return context != null && context.TryGetValue(PollyContextKeyCancellationToken, out var cancellationToken) && cancellationToken is CancellationToken token && token.IsCancellationRequested;
        }

        /// <summary>
        /// Indicates whether the <paramref name="exception"/> is one that the MyGeotab server will return again on every retry of the same request, so retrying it is pointless and the caller must decide what to do. This is the case for a <see cref="DuplicateException"/>: the server rejected the request as a duplicate (for example, adding a device whose serial number already exists in the database).
        /// </summary>
        /// <param name="exception">The exception to be evaluated.</param>
        /// <returns><c>true</c> if the <paramref name="exception"/> must not be retried; otherwise, <c>false</c>.</returns>
        public static bool IsNonRetryableMyGeotabException(Exception exception) => exception is DuplicateException;

        /// <summary>
        /// Indicates whether the <paramref name="exception"/> is the MyGeotab server's rejection of the request as invalid, as the MyGeotab API client reports it: an <see cref="ArgumentException"/>, including an <see cref="ArgumentNullException"/> or <see cref="ArgumentOutOfRangeException"/> (the client's exception types for those server error types), or a <see cref="WebServerInvokerJsonException"/> whose message contains "ArgumentException". The client delivers a server error type it does not map to an exception type of its own, such as "InvalidEnumArgumentException", as a <see cref="WebServerInvokerJsonException"/> that names the server's type in its message. No other exception matches, whatever its message says: an HTTP error's body, which may come from the infrastructure in front of the server, is an exception's message too, and so is a server error such as a DbUnavailableException whose message happens to contain the word. The server returns a rejection again on every retry of the same request, and it is not a loss of connectivity, so <see cref="MyGeotabAPIHelper"/> passes it to its caller as itself rather than as a <see cref="MyGeotabAPIAdapter.Exceptions.MyGeotabConnectionException"/>.
        /// </summary>
        /// <param name="exception">The exception to be evaluated.</param>
        /// <returns><c>true</c> if the <paramref name="exception"/> is an <see cref="ArgumentException"/>, or a <see cref="WebServerInvokerJsonException"/> whose message contains "ArgumentException"; otherwise, <c>false</c>.</returns>
        public static bool IsMyGeotabRequestRejectedAsInvalid(Exception exception) => exception is ArgumentException || (exception is WebServerInvokerJsonException && exception.Message.Contains(MyGeotabExceptionType_ArgumentException));

        /// <summary>
        /// Indicates whether <see cref="CreateAsyncRetryPolicyForMyGeotabAPICallsNotTimedOut{TException}(ExceptionHelper, Logger)"/> leaves the <paramref name="exception"/> unretried as a possible rejection of the request as invalid: the server's rejection of the request as invalid (see <see cref="IsMyGeotabRequestRejectedAsInvalid(Exception)"/>), or any other exception whose message contains "ArgumentException". The message check is the one the policy has always made, so nothing it left unretried for its message is retried now. Only the retry policy uses this: <see cref="MyGeotabAPIHelper"/> decides from <see cref="IsMyGeotabRequestRejectedAsInvalid(Exception)"/> alone whether to pass an exception on as itself, so an exception that matches only for its message is passed on as a <see cref="MyGeotabAPIAdapter.Exceptions.MyGeotabConnectionException"/> if it is related to a loss of connectivity, and as itself otherwise.
        /// </summary>
        /// <param name="exception">The exception to be evaluated.</param>
        /// <returns><c>true</c> if <see cref="IsMyGeotabRequestRejectedAsInvalid(Exception)"/> is <c>true</c> for the <paramref name="exception"/> or its message contains "ArgumentException"; otherwise, <c>false</c>.</returns>
        public static bool IsMyGeotabRequestRejectedAsInvalidOrNamesArgumentException(Exception exception) => IsMyGeotabRequestRejectedAsInvalid(exception) || exception.Message.Contains(MyGeotabExceptionType_ArgumentException);

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for the <typeparamref name="TException"/> - handling every <typeparamref name="TException"/> except known exceptions that are already handled by existing MyGeotab connectivity restoration logic, a ServiceUnavailableException (handled by <see cref="CreateAsyncRetryPolicyForMyGeotabAPICallsServiceUnavailable{TException}(ExceptionHelper, Logger)"/>), the server's rejection of the request as invalid and any other exception whose message contains "ArgumentException" (see <see cref="IsMyGeotabRequestRejectedAsInvalidOrNamesArgumentException(Exception)"/>), and non-retryable ones (see <see cref="IsNonRetryableMyGeotabException(Exception)"/>). This includes timeouts, whichever form they take: the MyGeotab API client's own request timeout, the call timeout set by <see cref="MyGeotabAPIHelper"/>, and a timeout reported by the MyGeotab server. A call that times out is retried with the same timeout, so retrying it at once would mostly repeat the same request against a server that is slow or unavailable. Because unhandled exceptions can range from those that are transient in nature (which might be resolved with a quick retry) to those which are outage-related (and could extend over long periods of time), a staggered delay is implemented between succesive retry attempts. A delay of 1 second will be applied before the first retry attempt. Attempts 2-10 will each be preceeded by a 10-second delay. Attempts 11-20 will each be preceeded by a 30-second delay. Attempts 21-30 will each be preceeded by a 1-minute delay. Attempts 31-40 will each be preceeded by a 5-minute delay. All further retry attempts will each be preceeded by a 10-minute delay.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="ExceptionHelper"/> to be used for logging details of the <typeparam name="TException">.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForMyGeotabAPICallsNotTimedOut<TException>(ExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception.Message.Contains(MyGeotabConnectionExceptionMessage_DbUnavailableException) == false
                    && exception.Message.Contains(MyGeotabConnectionExceptionMessage_HttpRequestException_Connection_refused) == false
                    && exception.Message.Contains(MyGeotabConnectionExceptionMessage_ServiceUnavailableException_Service_temporarily_unavailable) == false
                    && IsMyGeotabRequestRejectedAsInvalidOrNamesArgumentException(exception) == false
                    && IsNonRetryableMyGeotabException(exception) == false)
                .WaitAndRetryAsync(
                    retryCount: MaxRetries,
                    sleepDurationProvider: (retryAttempt) => 
                    {
                        // Set the delay time before retrying based on the retry attempt number.
                        int sleepDurationSeconds = 0;
                        if (retryAttempt < 2)
                        {
                            sleepDurationSeconds = 1;
                        }
                        else if (retryAttempt < 11)
                        {
                            sleepDurationSeconds = 10;
                        }
                        else if (retryAttempt < 21)
                        {
                            sleepDurationSeconds = 30;
                        }
                        else if (retryAttempt < 31)
                        {
                            sleepDurationSeconds = 60;
                        }
                        else if (retryAttempt < 41)
                        {
                            sleepDurationSeconds = 300;
                        }
                        else 
                        {
                            sleepDurationSeconds = 600;
                        }
                        return TimeSpan.FromSeconds(sleepDurationSeconds); 
                    },
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        // The caller has cancelled the call (for example, the adapter is stopping): log nothing. The wait before the retry then ends the call with the cancellation.
                        if (IsCallCancelledByCaller(context))
                        {
                            return;
                        }

                        // Log the exception first so that full details are available for debugging if needed.
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);

                        // Log details of the exception handling policy.
                        var callTimeout = GetCallTimeoutTextFromContext(context);
                        logger.Warn($"{nameof(MyGeotabAPIResilienceHelper)} caught exception of type \'{exception.GetType().Name}\' with message \'{exception.Message}\'. Full details were logged immediately before this message. Geotab API call timeout was {callTimeout}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                 );
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for the <typeparamref name="TException"/> - handling only a ServiceUnavailableException reported by the MyGeotab server (itself or as an inner exception). There is a one second delay before each retry attempt. Timeouts are not handled here: they get the staggered delays of <see cref="CreateAsyncRetryPolicyForMyGeotabAPICallsNotTimedOut{TException}(ExceptionHelper, Logger)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="ExceptionHelper"/> to be used for logging details of the <typeparam name="TException">.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForMyGeotabAPICallsServiceUnavailable<TException>(ExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception.Message.Contains(MyGeotabConnectionExceptionMessage_ServiceUnavailableException_Service_temporarily_unavailable))
                .OrInner<TException>(exception =>
                    exception.Message.Contains(MyGeotabConnectionExceptionMessage_ServiceUnavailableException_Service_temporarily_unavailable))
                .WaitAndRetryAsync(
                    retryCount: MaxRetries,
                    sleepDurationProvider: (retryAttempt) => TimeSpan.FromSeconds(1),
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        // The caller has cancelled the call (for example, the adapter is stopping): log nothing. The wait before the retry then ends the call with the cancellation.
                        if (IsCallCancelledByCaller(context))
                        {
                            return;
                        }

                        // Log the exception first so that full details are available for debugging if needed.
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);

                        // Log details of the exception handling policy.
                        var callTimeout = GetCallTimeoutTextFromContext(context);
                        logger.Warn($"{nameof(MyGeotabAPIResilienceHelper)} caught exception of type \'{exception.GetType().Name}\' with message \'{exception.Message}\'. Full details were logged immediately before this message. Geotab API call timeout was {callTimeout}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                 );
        }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes <see cref="AsyncRetryPolicy"/>s for ServiceUnavailableExceptions and for other exceptions (timeouts included) encountered when making Geotab API calls. Exceptions that are known to be related to Geotab connectivity or outages (e.g. for maintenance windows) are ignored by these policies and continue to be handled by the pre-existing MyGeotab connectivivity loss handling logic. These retry policies are specifically for unhandled/unknown exceptions. The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout (and the MyGeotab API client's request timeout), and a retry uses the same timeout. Execute each call with a <see cref="Context"/> created by <see cref="CreateContextForMyGeotabAPICall(int, CancellationToken)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="ExceptionHelper"/> to be used for logging details of the <typeparam name="TException">.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <returns></returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForMyGeotabAPICalls<TException>(ExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            var asyncRetryPolicyForMyGeotabAPICallsServiceUnavailable = CreateAsyncRetryPolicyForMyGeotabAPICallsServiceUnavailable<TException>(exceptionHelper, logger);
            var asyncRetryPolicyForMyGeotabAPICallsNonTimedOut = CreateAsyncRetryPolicyForMyGeotabAPICallsNotTimedOut<TException>(exceptionHelper, logger);
            return Policy.WrapAsync(asyncRetryPolicyForMyGeotabAPICallsServiceUnavailable, asyncRetryPolicyForMyGeotabAPICallsNonTimedOut);
        }
    }
}
