using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Retry;
using Polly.Wrap;

namespace MyGeotabAPIAdapter.DIGAPI
{
    /// <summary>
    /// A helper class for enhancing application resiliency through the provision of policies that retry DIG API calls. The policies do not limit the duration of an attempt: each attempt is bounded by the request's own time limit (the HTTP client's timeout), and a retry has the same limit.
    /// </summary>
    public static class DIGAPIResilienceHelper
    {
        static string DefaultErrorMessagePrefix { get => $"{nameof(DIGAPIResilienceHelper)} process caught an exception"; }

        // Known DIG API connectivity-related exception detail constants.
        public const string DIGConnectionExceptionMessage_HttpRequestException = "HttpRequestException";
        public const string DIGConnectionExceptionMessage_ServiceUnavailable = "Service is unavailable";

        // Status-code exception message constants. THE BRACKETS ARE LOAD-BEARING and must match
        // the form DIGAPIHelper throws; changing one without the other silently stops a policy
        // matching anything.
        //
        // These are matched with String.Contains against an exception message that also carries
        // upstream text - the DIG error array at DIGAPIHelper.ExtractErrorDetail's second return
        // path, and the whole response body on the three DIGConnectionException throws. As bare
        // digits they matched that text too: a 5xx whose body happened to contain 400, 401, 403,
        // 413 or 429 anywhere - a batch id, an offset, a byte count, an epoch - was excluded from
        // the general retry policy, matched by no other policy, and dead-lettered on one attempt.
        // Policy.WrapAsync has no catch-all member, so "handled by nothing" is a real outcome. And
        // because a deployment's error pages are a fixed shape, it would repeat for every such
        // error rather than occur occasionally - the same argument that earlier removed an
        // interpolated character count from the descriptor of an unusable error body.
        //
        // Delimiting them moves the routing onto a token the THROWER controls. That alone was not
        // enough: upstream text naming an array element ("records[400]") produced the token too,
        // so every site that interpolates upstream text into a thrown message passes it through
        // DIGAPIHelper.NeutraliseStatusTokens, which rewrites square brackets as parentheses. A new
        // site that interpolates upstream text must do the same.
        //
        // The two textual constants below are deliberately left as they are. "rate limit" in an
        // upstream body still routes a 5xx to the rate-limit policy - but that policy RETRIES it,
        // so in the wrap that has one the consequence is a wrong backoff, not a dead letter. The
        // wrap without re-authentication (authenticate, refresh and revoke) has no rate-limit
        // policy, and its non-timeout retry policy excludes rate-limit messages, so there a message
        // carrying "[429]" or "rate limit" is retried by nothing and fails on its first attempt. Of
        // those three calls only the token refresh reports its status as "[429]"; authentication and
        // revocation report it by name ("TooManyRequests"), which the non-timeout policy does retry -
        // without the rate-limit backoff - unless the body happens to say "rate limit".

        // Token expiry-related exception message constants.
        // 401 = Unauthorized (token expired), 403 = Forbidden (token already refreshed/not found)
        public const string DIGTokenExpiredExceptionMessage = "[401]";
        public const string DIGTokenInvalidExceptionMessage = "[403]";

        // Rate limit-related exception message constants.
        public const string DIGRateLimitExceptionMessage_TooManyRequests = "[429]";
        public const string DIGRateLimitExceptionMessage_RateLimitExceeded = "rate limit";

        // Non-retryable client error exception message constants (should not be retried).
        public const string DIGBadRequestExceptionMessage = "[400]";
        public const string DIGPayloadTooLargeExceptionMessage = "[413]";

        // Non-retryable deserialization error type name (should not be retried — the response is malformed). For the two
        // data calls it means a successful response labelled JSON that won't parse: any other successful response that is not
        // the DIG API's answer (one not labelled JSON, or JSON that parses without what the call asked for) gets a plain
        // exception from DIGAPIHelper, which the general retry policy retries. The login
        // and the token refresh still parse any successful body, so for them it also means a body that isn't JSON at all.
        static readonly Type JsonExceptionType = typeof(System.Text.Json.JsonException);

        /// <summary>
        /// Indicates whether an exception is a <see cref="System.Text.Json.JsonException"/>: a response that won't parse,
        /// which no policy retries. Every policy checks the type before it reads the message, because a JsonException's
        /// message carries the JSON path, which is built from the response body: an array index such as <c>[401]</c>, or a
        /// property name such as <c>rate limit</c>, must not start a re-login, a rate-limit back-off or any other retry.
        /// </summary>
        static bool IsMalformedJsonResponse(Exception exception) => JsonExceptionType.IsAssignableFrom(exception.GetType());

        // A DIGLoginFailedException is excluded from EVERY policy below, by its type. It means the helper has no usable login
        // and is waiting for the Orchestrator's next one: retrying the call would only repeat it, and its token-expiry
        // handling would start another login. The exclusion is by type rather than by message because the policies match
        // message text with Contains, and the exception's inner failure may carry upstream text such as "rate limit".

        /// <summary>
        /// The maximum allowed number of retries for each DIG API call.
        /// </summary>
        public static int MaxRetries { get => 1000000; } // Essentially unlimited.

        /// <summary>
        /// The maximum number of re-authentication attempts when token expires.
        /// </summary>
        public static int MaxReauthenticationRetries { get => 1000000; }

        /// <summary>
        /// The maximum number of retries for rate limit (429) responses.
        /// </summary>
        public static int MaxRateLimitRetries { get => 1000000; }

        // Polly context variable names:
        public static string PollyContextKeyCallTimeoutTimeSpan { get => "CallTimeoutTimeSpan"; }
        public static string PollyContextKeyMethodName { get => "MethodName"; }
        public static string PollyContextKeyCancellationToken { get => "CancellationToken"; }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes rate limiting, token expiry handling and retry policies for DIG API calls. The policies do not limit the duration of an attempt: each attempt is bounded by the request's own time limit, and a retry has the same limit. Execute each call with a <see cref="Context"/> created by <see cref="CreateContextForDIGAPICall(string, TimeSpan, CancellationToken)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="DIGExceptionHelper"/> to be used for logging.</param>
        /// <param name="logger">The logger to be used for logging.</param>
        /// <param name="reauthenticateAsync">The async function to call for re-authentication when token expires. It is passed the <see cref="CancellationToken"/> that the call's <see cref="Context"/> carries (see <see cref="CreateContextWithMethodName(string, CancellationToken)"/>), or <see cref="CancellationToken.None"/> if it carries none.</param>
        /// <param name="rateLimiter">The rate limiter to use for proactive rate limiting.</param>
        /// <returns>An <see cref="AsyncPolicyWrap"/> with rate limiting and token expiry handling.</returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication<TException>(
            DIGExceptionHelper exceptionHelper,
            Logger logger,
            Func<CancellationToken, Task> reauthenticateAsync,
            IDIGAPIRateLimiter? rateLimiter = null) where TException : Exception
        {
            var asyncRateLimitRetryPolicy = CreateAsyncRetryPolicyForRateLimiting<TException>(exceptionHelper, logger, rateLimiter);
            var asyncTokenExpiryRetryPolicy = CreateAsyncRetryPolicyForTokenExpiry<TException>(exceptionHelper, logger, reauthenticateAsync);
            var asyncRetryPolicyForServiceUnavailable = CreateAsyncRetryPolicyForDIGAPICallsServiceUnavailable<TException>(exceptionHelper, logger);
            var asyncRetryPolicyForNonTimedOut = CreateAsyncRetryPolicyForDIGAPICallsNotTimedOut<TException>(exceptionHelper, logger);

            // Rate limit policy is outermost so it can handle 429s and wait before any retry.
            return Policy.WrapAsync(asyncRateLimitRetryPolicy, asyncTokenExpiryRetryPolicy, asyncRetryPolicyForServiceUnavailable, asyncRetryPolicyForNonTimedOut);
        }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes retry policies for DIG API calls (without re-authentication). As for <see cref="CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication{TException}"/>, each attempt is bounded by the request's own time limit, and each call is executed with a <see cref="Context"/> created by <see cref="CreateContextForDIGAPICall(string, TimeSpan, CancellationToken)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="DIGExceptionHelper"/> to be used for logging.</param>
        /// <param name="logger">The logger to be used for logging.</param>
        /// <returns></returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForDIGAPICalls<TException>(DIGExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            var asyncRetryPolicyForServiceUnavailable = CreateAsyncRetryPolicyForDIGAPICallsServiceUnavailable<TException>(exceptionHelper, logger);
            var asyncRetryPolicyForNonTimedOut = CreateAsyncRetryPolicyForDIGAPICallsNotTimedOut<TException>(exceptionHelper, logger);
            return Policy.WrapAsync(asyncRetryPolicyForServiceUnavailable, asyncRetryPolicyForNonTimedOut);
        }

        /// <summary>
        /// Creates a Polly <see cref="Context"/> with the method name set for rate limiting purposes.
        /// </summary>
        /// <param name="methodName">The name of the API method being called.</param>
        /// <returns>A <see cref="Context"/> with the method name set.</returns>
        public static Context CreateContextWithMethodName(string methodName)
        {
            var context = new Context();
            context[PollyContextKeyMethodName] = methodName;
            return context;
        }

        /// <summary>
        /// Creates a Polly <see cref="Context"/> with the method name set for rate limiting purposes, and the <paramref name="cancellationToken"/> that a re-authentication run by the token expiry policy is to observe. A retry policy's callback has no token parameter of its own, so the token travels in the context.
        /// </summary>
        /// <param name="methodName">The name of the API method being called.</param>
        /// <param name="cancellationToken">The <see cref="CancellationToken"/> that ends a re-authentication run during the call.</param>
        /// <returns>A <see cref="Context"/> with the method name and the cancellation token set.</returns>
        public static Context CreateContextWithMethodName(string methodName, CancellationToken cancellationToken)
        {
            var context = CreateContextWithMethodName(methodName);
            context[PollyContextKeyCancellationToken] = cancellationToken;
            return context;
        }

        /// <summary>
        /// Creates the Polly <see cref="Context"/> for a DIG API call executed through the policies created by <see cref="CreateAsyncPolicyWrapForDIGAPICalls{TException}(DIGExceptionHelper, Logger)"/> or <see cref="CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication{TException}"/>. Besides the method name and the <paramref name="cancellationToken"/> (as <see cref="CreateContextWithMethodName(string, CancellationToken)"/> sets them), the context carries the request's time limit, which the retry policies include in the line they log for each retry. Once the caller has cancelled the call, the retry policies log nothing for it, and the cancellation ends the call.
        /// </summary>
        /// <param name="methodName">The name of the API method being called.</param>
        /// <param name="requestTimeout">The time limit of each of the call's requests: the HTTP client's timeout.</param>
        /// <param name="cancellationToken">The caller's <see cref="CancellationToken"/> for the call, if any. This must be the caller's own token, not a token linked to a time limit, so that a timed-out attempt is still logged as a retry.</param>
        /// <returns>A <see cref="Context"/> with the method name, the request's time limit and the caller's cancellation token set.</returns>
        public static Context CreateContextForDIGAPICall(string methodName, TimeSpan requestTimeout, CancellationToken cancellationToken = default)
        {
            var context = CreateContextWithMethodName(methodName, cancellationToken);
            context[PollyContextKeyCallTimeoutTimeSpan] = requestTimeout;
            return context;
        }

        /// <summary>
        /// Gets the request's time limit, for logging, from a Polly <see cref="Context"/> created by <see cref="CreateContextForDIGAPICall(string, TimeSpan, CancellationToken)"/>. Never throws: a context without it gives "unknown", since an exception thrown from a retry policy's callback would escape the policy and end the call.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns>The request's time limit as text ("infinite" if it has none), or "unknown" if not set.</returns>
        static string GetCallTimeoutTextFromContext(Context context)
        {
            if (context != null && context.TryGetValue(PollyContextKeyCallTimeoutTimeSpan, out var callTimeout) && callTimeout is TimeSpan timeSpan)
            {
                return timeSpan == Timeout.InfiniteTimeSpan ? "infinite" : timeSpan.ToString();
            }
            return "unknown";
        }

        /// <summary>
        /// Indicates whether the caller's cancellation token in a Polly <see cref="Context"/> has been cancelled.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns><c>true</c> if the caller has cancelled the call; otherwise (including when the context has no token), <c>false</c>.</returns>
        static bool IsCallCancelledByCaller(Context context)
        {
            return GetCancellationTokenFromContext(context).IsCancellationRequested;
        }

        /// <summary>
        /// Gets the cancellation token from a Polly context, or <see cref="CancellationToken.None"/> if not set.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns>The cancellation token, or <see cref="CancellationToken.None"/> if not set.</returns>
        static CancellationToken GetCancellationTokenFromContext(Context context)
        {
            if (context != null && context.TryGetValue(PollyContextKeyCancellationToken, out var cancellationToken) && cancellationToken is CancellationToken token)
            {
                return token;
            }
            return CancellationToken.None;
        }

        /// <summary>
        /// Gets the method name from a Polly context, or returns a default value if not set.
        /// </summary>
        /// <param name="context">The Polly context.</param>
        /// <returns>The method name or "Unknown" if not set.</returns>
        static string GetMethodNameFromContext(Context context)
        {
            if (context != null && context.TryGetValue(PollyContextKeyMethodName, out var methodName) && methodName is string name)
            {
                return name;
            }
            return "Unknown";
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for handling rate limit (429) responses.
        /// </summary>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForRateLimiting<TException>(
            DIGExceptionHelper exceptionHelper,
            Logger logger,
            IDIGAPIRateLimiter? rateLimiter) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not DIGLoginFailedException &&
                    !IsMalformedJsonResponse(exception) &&
                    (exception.Message.Contains(DIGRateLimitExceptionMessage_TooManyRequests, StringComparison.OrdinalIgnoreCase) ||
                    exception.Message.Contains(DIGRateLimitExceptionMessage_RateLimitExceeded, StringComparison.OrdinalIgnoreCase)))
                .WaitAndRetryAsync(
                    retryCount: MaxRateLimitRetries,
                    sleepDurationProvider: (retryAttempt, exception, context) =>
                    {
                        int retryAfterSeconds = ParseRetryAfterFromException(exception) ?? GetExponentialBackoffSeconds(retryAttempt);

                        if (rateLimiter != null)
                        {
                            var methodName = GetMethodNameFromContext(context);
                            rateLimiter.RecordRateLimitResponse(methodName, retryAfterSeconds);
                        }

                        return TimeSpan.FromSeconds(retryAfterSeconds);
                    },
                    onRetryAsync: async (exception, sleepDuration, attemptNumber, context) =>
                    {
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(DIGAPIResilienceHelper)} caught rate limit (429) exception: '{exception.Message}'. Waiting {sleepDuration.TotalSeconds:F0} seconds before retry (attempt {attemptNumber} of {MaxRateLimitRetries}).");
                        await Task.CompletedTask;
                    }
                );
        }

        /// <summary>
        /// Attempts to parse a Retry-After value from an exception message.
        /// </summary>
        static int? ParseRetryAfterFromException(Exception exception)
        {
            var message = exception.Message;
            var retryAfterIndex = message.IndexOf("Retry-After:", StringComparison.OrdinalIgnoreCase);
            if (retryAfterIndex >= 0)
            {
                var valueStart = retryAfterIndex + "Retry-After:".Length;
                var remaining = message[valueStart..].TrimStart();
                var numberStr = new string(remaining.TakeWhile(char.IsDigit).ToArray());
                if (int.TryParse(numberStr, out var seconds))
                {
                    return seconds;
                }
            }
            return null;
        }

        /// <summary>
        /// Calculates exponential backoff seconds for rate limit retries.
        /// </summary>
        static int GetExponentialBackoffSeconds(int retryAttempt)
        {
            const int BaseDelaySeconds = 10;
            const int MaxDelaySeconds = 120;

            var delay = BaseDelaySeconds * (int)Math.Pow(2, retryAttempt - 1);
            return Math.Min(delay, MaxDelaySeconds);
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for every exception except a ServiceUnavailable answer (handled by <see cref="CreateAsyncRetryPolicyForDIGAPICallsServiceUnavailable{TException}(DIGExceptionHelper, Logger)"/>), a token expiry or rejection, a rate limit (429) answer, a non-retryable client error (400, 413), a malformed JSON response (<see cref="System.Text.Json.JsonException"/>) and a login that gave up (<c>DIGLoginFailedException</c>, which no policy retries). This includes timeouts, whichever form they take: the request's time limit (a <see cref="TaskCanceledException"/> or <see cref="OperationCanceledException"/> that the caller did not cause), a <see cref="TimeoutException"/>, and a timeout the DIG API reports. It also includes a successful data-call response that did not come from the DIG API: one whose body is not the DIG API's answer (a proxy's or gateway's page, an empty body, or JSON without a tracking id or invalid record data), except a body labelled JSON that won't parse. A request that times out is retried with the same time limit, so retrying it at once would mostly repeat the same request against a server that is slow or unavailable. A cancellation by the caller is not retried: the wait before the retry observes the caller's token and ends the call with the cancellation.
        /// A staggered delay is implemented between successive retry attempts: 1 second, then 10 seconds (attempts 2-10), 30 seconds (11-20), 1 minute (21-30), 5 minutes (31-40) and 10 minutes after that.
        /// </summary>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForDIGAPICallsNotTimedOut<TException>(DIGExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not DIGLoginFailedException
                    && !IsMalformedJsonResponse(exception)
                    && !exception.Message.Contains(DIGConnectionExceptionMessage_ServiceUnavailable)
                    && !exception.Message.Contains(DIGTokenExpiredExceptionMessage)
                    && !exception.Message.Contains(DIGTokenInvalidExceptionMessage)
                    && !exception.Message.Contains(DIGRateLimitExceptionMessage_TooManyRequests, StringComparison.OrdinalIgnoreCase)
                    && !exception.Message.Contains(DIGRateLimitExceptionMessage_RateLimitExceeded, StringComparison.OrdinalIgnoreCase)
                    && !exception.Message.Contains(DIGBadRequestExceptionMessage)
                    && !exception.Message.Contains(DIGPayloadTooLargeExceptionMessage))
                .WaitAndRetryAsync(
                    retryCount: MaxRetries,
                    sleepDurationProvider: (retryAttempt) =>
                    {
                        int sleepDurationSeconds;
                        if (retryAttempt < 2)
                            sleepDurationSeconds = 1;
                        else if (retryAttempt < 11)
                            sleepDurationSeconds = 10;
                        else if (retryAttempt < 21)
                            sleepDurationSeconds = 30;
                        else if (retryAttempt < 31)
                            sleepDurationSeconds = 60;
                        else if (retryAttempt < 41)
                            sleepDurationSeconds = 300;
                        else
                            sleepDurationSeconds = 600;
                        return TimeSpan.FromSeconds(sleepDurationSeconds);
                    },
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        // The caller has cancelled the call (for example, the adapter is stopping): log nothing. The wait before the retry then ends the call with the cancellation.
                        if (IsCallCancelledByCaller(context))
                        {
                            return;
                        }
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(DIGAPIResilienceHelper)} caught exception: '{exception.Message}'. DIG API request timeout was {GetCallTimeoutTextFromContext(context)}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                );
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for a ServiceUnavailable answer (an exception whose message contains <see cref="DIGConnectionExceptionMessage_ServiceUnavailable"/>). There is a one second delay before each retry attempt. Timeouts are not handled here: they get the staggered delays of <see cref="CreateAsyncRetryPolicyForDIGAPICallsNotTimedOut{TException}(DIGExceptionHelper, Logger)"/>.
        /// </summary>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForDIGAPICallsServiceUnavailable<TException>(DIGExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not DIGLoginFailedException
                    && !IsMalformedJsonResponse(exception)
                    && exception.Message.Contains(DIGConnectionExceptionMessage_ServiceUnavailable))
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
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(DIGAPIResilienceHelper)} caught exception: '{exception.Message}'. DIG API request timeout was {GetCallTimeoutTextFromContext(context)}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                );
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> that handles DIG token expiry by re-authenticating and retrying.
        /// </summary>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForTokenExpiry<TException>(DIGExceptionHelper exceptionHelper, Logger logger, Func<CancellationToken, Task> reauthenticateAsync) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not DIGLoginFailedException &&
                    !IsMalformedJsonResponse(exception) &&
                    (exception.Message.Contains(DIGTokenExpiredExceptionMessage) ||
                    exception.Message.Contains(DIGTokenInvalidExceptionMessage)))
                .WaitAndRetryAsync(
                    retryCount: MaxReauthenticationRetries,
                    sleepDurationProvider: (retryAttempt) => TimeSpan.FromSeconds(1),
                    onRetryAsync: async (exception, sleepDuration, attemptNumber, context) =>
                    {
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(DIGAPIResilienceHelper)} detected DIG token expiry/invalid: '{exception.Message}'. Attempting re-authentication (attempt {attemptNumber} of {MaxReauthenticationRetries}).");

                        var cancellationToken = GetCancellationTokenFromContext(context);
                        try
                        {
                            await reauthenticateAsync(cancellationToken);
                            logger.Info("DIG re-authentication successful. Retrying original operation.");
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            // Cancelled by the caller (the adapter is stopping), not a failed re-authentication.
                            throw;
                        }
                        catch (Exception reauthException)
                        {
                            logger.Error($"Re-authentication failed: {reauthException.Message}");
                            throw;
                        }
                    }
                );
        }
    }
}