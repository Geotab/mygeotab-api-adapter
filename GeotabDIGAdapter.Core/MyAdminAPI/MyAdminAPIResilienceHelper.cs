using Geotab.Checkmate.Web;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly;
using Polly.Retry;
using Polly.Wrap;
using System.Net;
using System.Text.RegularExpressions;

namespace MyGeotabAPIAdapter.MyAdminAPI
{
    /// <summary>
    /// A helper class for enhancing application resiliency through the provision of policies that retry MyAdmin API calls. The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout (and the MyAdmin API client's request timeout), and a retry uses the same timeout.
    /// </summary>
    public static class MyAdminAPIResilienceHelper
    {
        static string DefaultErrorMessagePrefix { get => $"{nameof(MyAdminAPIResilienceHelper)} process caught an exception"; }

        // Known MyAdmin API connectivity-related exception detail constants.
        public const string MyAdminConnectionExceptionMessage_HttpRequestException = "HttpRequestException";
        public const string MyAdminConnectionExceptionMessage_ServiceUnavailable = "Service temporarily unavailable";
        public const string MyAdminTimeoutExceptionMessage_OperationTimedOut = "The operation has timed out.";

        // Session expiry-related exception message constant.
        public const string MyAdminSessionExpiredExceptionMessage = "SessionExpiredException";

        // Rate limit-related exception message constants.
        public const string MyAdminRateLimitExceptionMessage_TooManyRequests = "429";
        public const string MyAdminRateLimitExceptionMessage_RateLimitExceeded = "rate limit";

        // MyAdminException message constant.
        public const string MyAdminApiErrorExceptionMessage = "MyAdminException";

        // Non-retryable HTTP status/error message constants (fail fast per MyAdmin Exceptions Practices).
        public const string MyAdminNonRetryableMessage_BadRequest = "Bad Request";
        public const string MyAdminNonRetryableMessage_Unauthorized = "Unauthorized";
        public const string MyAdminNonRetryableMessage_Forbidden = "Forbidden";
        public const string MyAdminNonRetryableMessage_StatusCode400 = "400";
        public const string MyAdminNonRetryableMessage_StatusCode401 = "401";
        public const string MyAdminNonRetryableMessage_StatusCode403 = "403";
        // Non-retryable MyAdminException business error code constants.
        public const string MyAdminNonRetryableMessage_IllegalFieldValue = "illegal_field_value";
        public const string MyAdminNonRetryableMessage_DuplicateEntityError = "duplicate_entity_error";
        // Non-retryable whitelisted exception type message constants (per MYA WHITELISTED_TYPES).
        public const string MyAdminNonRetryableMessage_SecurityException = "SecurityException";
        public const string MyAdminNonRetryableMessage_DuplicateException = "DuplicateException";
        public const string MyAdminNonRetryableMessage_InvalidDataException = "InvalidDataException";
        public const string MyAdminNonRetryableMessage_UserAuthenticationException = "UserAuthenticationException";

        // MyAdmin's business-rejection exception types. A JSON-RPC answer of one of these types is MyAdmin's verdict on the
        // request itself (an invalid request, a duplicate, a missing permission), not a sign that MyAdmin, or something it
        // depends on, is failing. A MyAdminException or NotSupportedException answer is a verdict only for the messages below,
        // and a SecurityException answer is one except when its message is exactly "Unauthorized" (see
        // MyAdminUnauthorizedAfterBillingAnswer).
        static readonly HashSet<string> MyAdminBusinessRejectionTypes = new(StringComparer.Ordinal)
        {
            nameof(ArgumentException),
            MyAdminNonRetryableMessage_InvalidDataException,
            MyAdminNonRetryableMessage_DuplicateException,
            MyAdminNonRetryableMessage_SecurityException,
            MyAdminNonRetryableMessage_UserAuthenticationException
        };

        // The public messages of the MyAdminException answers for the checks MyAdmin runs on a provisioning request before it
        // provisions anything: the credentials, account (an ErpNo it can't find, too), user's permission, product, quantity,
        // subscription plan and hardware ID. MyAdmin also answers with a MyAdminException when something behind it fails during or after a provisioning (its
        // gateway, a slot of a bulk provisioning, the OEM registry, billing), so any other MyAdminException answer is not a
        // business rejection.
        static readonly string[] MyAdminProvisioningVerdictMessages =
        [
            "No credentials provided.",
            "Unspecified erpNo.",
            "Invalid ERP",
            "ERP Account is invalid",
            "Account cannot be found.",
            "User is not permitted to make request",
            "Invalid Product ID",
            "Invalid quantity; quantity must be between",
            "Must provide subscription plan when registering OEM devices",
            "SubscriptionPlan provided is not valid for productId provided",
            "Hardware ID must be greater than 0",
            "CVAAS product code used; CVAAS devices can only be registered when provided with an existing GO device hardware ID",
            "Device contract is inactive for given hardware ID",
            "Hardware ID is only allowed when registering CVAAS devices",
            "Hardware ID is required when registering CVAAS devices"
        ];

        // MyAdmin's promo-code verdict, "Promo Code <code> is not valid for account <account>". A bulk provisioning checks the
        // promo code before it provisions anything; a single-device provisioning checks it while setting up billing after it
        // has created the device, which it keeps. It is a verdict on the request either way: for a single device it doesn't
        // stop a batch or count toward the run of consecutive failures, but the failure says that MyAdmin may already have
        // provisioned the device (see IsMyAdminPromoCodeVerdict).
        const string MyAdminPromoCodeVerdictMessage_Start = "Promo Code ";
        const string MyAdminPromoCodeVerdictMessage_End = " is not valid for account";

        // MyAdmin's MyAdminException answer when its gateway fails a provisioning, "Remote server encountered exception: <the
        // gateway's error>". It is never a verdict, whatever the gateway's error says.
        const string MyAdminGatewayFailureMessage = "Remote server encountered exception";

        // MyAdmin's SecurityException answer whose message is exactly "Unauthorized", as the MyAdmin client words it (the
        // closing quote ends the message). In a provisioning, MyAdmin throws it only while setting up billing for a device it
        // has created, after it has added the device's contract, so it is never a verdict. Its session and permission checks
        // throw SecurityExceptions with other messages, which stay verdicts.
        const string MyAdminUnauthorizedAfterBillingAnswer = "SecurityException: Unauthorized'";

        // MyAdmin's NotSupportedException answer when a provisioning method is called in its sandbox, which it checks before it
        // provisions anything.
        const string MyAdminSandboxUnsupportedMessage = "is not supported in the sandbox environment";

        // The MyAdmin client words a JSON-RPC error as "WebServerInvoker exception in a call to '<method>': '<type> <type>:
        // <message>'". The first group is the type MyAdmin named.
        static readonly Regex MyAdminJsonRpcErrorTypeRegex = new(@"in a call to '[^']*': '([A-Za-z_][A-Za-z0-9_.]*)[ :']", RegexOptions.CultureInvariant);

        // A MyAdminLoginFailedException is excluded from EVERY policy below, by its type. It means the helper has no usable
        // login and is waiting for the Orchestrator's next one: retrying the call would only repeat it, and its session-expiry
        // handling would start another login with credentials MyAdmin may have just rejected. The exclusion is by type rather
        // than by message because the policies match message text with Contains, or search the exception's inner chain for a
        // MyAdmin answer or an HTTP failure, and the exception's inner failure may carry upstream text such as "429" or "rate
        // limit", MyAdmin's answer to the login, or the login's HTTP failure.

        /// <summary>
        /// The maximum allowed number of retries for each MyAdmin API call.
        /// </summary>
        public static int MaxRetries { get => 1000000; } // Essentially unlimited.

        /// <summary>
        /// The maximum number of re-authentication attempts when session expires.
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
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes rate limiting, session expiry handling and retry policies for MyAdmin API calls. The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout, and a retry uses the same timeout. Execute each call with a <see cref="Context"/> created by <see cref="CreateContextForMyAdminAPICall(string, int, CancellationToken)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging.</param>
        /// <param name="logger">The logger to be used for logging.</param>
        /// <param name="reauthenticateAsync">The async function to call for re-authentication when session expires. It is passed the <see cref="CancellationToken"/> that the call's <see cref="Context"/> carries (see <see cref="CreateContextWithMethodName(string, CancellationToken)"/>), or <see cref="CancellationToken.None"/> if it carries none.</param>
        /// <param name="rateLimiter">The rate limiter to use for proactive rate limiting.</param>
        /// <returns>An <see cref="AsyncPolicyWrap"/> with rate limiting and session expiry handling.</returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication<TException>(
            IMyAdminExceptionHelper exceptionHelper,
            Logger logger,
            Func<CancellationToken, Task> reauthenticateAsync,
            IMyAdminAPIRateLimiter? rateLimiter = null) where TException : Exception
        {
            var asyncRateLimitRetryPolicy = CreateAsyncRetryPolicyForRateLimiting<TException>(exceptionHelper, logger, rateLimiter);
            var asyncSessionExpiryRetryPolicy = CreateAsyncRetryPolicyForSessionExpiry<TException>(exceptionHelper, logger, reauthenticateAsync);
            var asyncRetryPolicyForServiceUnavailable = CreateAsyncRetryPolicyForMyAdminAPICallsServiceUnavailable<TException>(exceptionHelper, logger);
            var asyncRetryPolicyForNonTimedOut = CreateAsyncRetryPolicyForMyAdminAPICallsNotTimedOut<TException>(exceptionHelper, logger);

            // Rate limit policy is outermost so it can handle 429s and wait before any retry.
            return Policy.WrapAsync(asyncRateLimitRetryPolicy, asyncSessionExpiryRetryPolicy, asyncRetryPolicyForServiceUnavailable, asyncRetryPolicyForNonTimedOut);
        }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> for MyAdmin calls that provision devices. MyAdmin carries a provisioning through to the end whether or not its client is still waiting for the answer, so a provisioning request that may have reached it is never sent again: only a request MyAdmin provably rejected before processing it is retried. That is an HTTP 429 from MyAdmin's rate limiting, a connection that could not be made, or MyAdmin's answer that the session has expired, after a new login. There is no timeout policy and no retry of any other failure: the request's own timeout is the caller's.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging.</param>
        /// <param name="logger">The logger to be used for logging.</param>
        /// <param name="reauthenticateAsync">The async function to call for re-authentication when session expires, as for <see cref="CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication{TException}"/>. A <see cref="MyAdminLoginFailedException"/> from it comes out of the policy as it is; any other failure of it, other than the cancellation of the token it is passed, as a <see cref="MyAdminReauthenticationFailedException"/>.</param>
        /// <param name="rateLimiter">The rate limiter to notify of 429 responses.</param>
        /// <returns>An <see cref="AsyncPolicyWrap"/> with session expiry handling outermost, then the retry of requests rejected before processing.</returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForMyAdminProvisioningCalls<TException>(
            IMyAdminExceptionHelper exceptionHelper,
            Logger logger,
            Func<CancellationToken, Task> reauthenticateAsync,
            IMyAdminAPIRateLimiter? rateLimiter = null) where TException : Exception
        {
            var asyncSessionExpiryRetryPolicy = CreateAsyncRetryPolicyForSessionExpiry<TException>(exceptionHelper, logger, reauthenticateAsync, IsMyAdminJsonRpcSessionExpiry, wrapReauthenticationFailure: true);
            var asyncRetryPolicyForRejectedBeforeProcessing = CreateAsyncRetryPolicyForProvisioningRequestsRejectedBeforeProcessing<TException>(exceptionHelper, logger, rateLimiter);
            return Policy.WrapAsync(asyncSessionExpiryRetryPolicy, asyncRetryPolicyForRejectedBeforeProcessing);
        }

        /// <summary>
        /// Indicates whether MyAdmin answered the call: the exception's chain holds the MyAdmin client's <see cref="WebServerInvokerJsonException"/>, which it raises only for a JSON-RPC error that MyAdmin returned. Message text never makes an exception an answer: an HTTP error's body, which may come from the infrastructure in front of MyAdmin, is an exception's message too.
        /// </summary>
        /// <param name="exception">The exception to evaluate.</param>
        /// <returns><c>true</c> if MyAdmin answered with an error; otherwise, <c>false</c>.</returns>
        public static bool IsMyAdminJsonRpcAnswer(Exception exception)
        {
            return FindMyAdminJsonRpcAnswer(exception) != null;
        }

        /// <summary>
        /// Indicates whether MyAdmin provably rejected a provisioning request before processing it, so that sending it again can't provision anything twice: an HTTP 429 (MyAdmin's rate limiting runs before its JSON-RPC endpoint), or a connection that could not be made (<see cref="HttpRequestError.ConnectionError"/>, <see cref="HttpRequestError.NameResolutionError"/>, <see cref="HttpRequestError.SecureConnectionError"/> or <see cref="HttpRequestError.ProxyTunnelError"/>) anywhere in the exception's chain. Neither a session expiry nor rate-limit text in a message counts.
        /// </summary>
        /// <param name="exception">The exception to evaluate.</param>
        /// <returns><c>true</c> if the request provably did not reach MyAdmin's processing; otherwise, <c>false</c>.</returns>
        public static bool IsMyAdminProvisioningRequestRejectedBeforeProcessing(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is HttpRequestException httpRequestException
                    && (httpRequestException.StatusCode == HttpStatusCode.TooManyRequests
                        || httpRequestException.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Gets the exception type that MyAdmin named in a JSON-RPC error, from the MyAdmin client's message for it ("... in a call to '&lt;method&gt;': '&lt;type&gt; &lt;type&gt;: &lt;message&gt;'").
        /// </summary>
        /// <param name="message">The message of an exception, or a failure result's error message, that is known to come from a MyAdmin answer.</param>
        /// <returns>The type, or <c>null</c> if the message is not in that form.</returns>
        public static string? GetMyAdminJsonRpcErrorType(string? message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return null;
            }
            var match = MyAdminJsonRpcErrorTypeRegex.Match(message);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Indicates whether a MyAdmin answer is a business rejection: MyAdmin's verdict on the request itself, such as an invalid account, product, promo code, quantity or hardware ID, rather than a failure of MyAdmin or of something it depends on. The type is the one MyAdmin named (see <see cref="GetMyAdminJsonRpcErrorType(string?)"/>); a message whose type can't be read is not a business rejection. A <c>MyAdminException</c> answer is one only when its message is MyAdmin's for a check it runs before it creates the device, or its verdict on the promo code (which a single-device provisioning gives after it has created the device: see <see cref="IsMyAdminPromoCodeVerdict(string?)"/>), and never when it reports its gateway failing ("Remote server encountered exception"). A <c>NotSupportedException</c> answer is one only when MyAdmin says the method is not supported in its sandbox, and a <c>SecurityException</c> answer only when its message isn't exactly "Unauthorized", which MyAdmin gives after it has set up billing for the device.
        /// </summary>
        /// <param name="message">The message of an exception, or a failure result's error message, that is known to come from a MyAdmin answer.</param>
        /// <returns><c>true</c> if MyAdmin answered with a verdict on the request; otherwise, <c>false</c>.</returns>
        public static bool IsMyAdminBusinessRejection(string? message)
        {
            var type = GetMyAdminJsonRpcErrorType(message);
            if (type == null)
            {
                return false;
            }
            if (type == MyAdminApiErrorExceptionMessage)
            {
                if (message!.Contains(MyAdminGatewayFailureMessage, StringComparison.Ordinal))
                {
                    return false;
                }
                return MyAdminProvisioningVerdictMessages.Any(verdictMessage => message.Contains(verdictMessage, StringComparison.Ordinal))
                    || IsMyAdminPromoCodeVerdict(message);
            }
            if (type == nameof(NotSupportedException))
            {
                return message!.Contains(MyAdminSandboxUnsupportedMessage, StringComparison.Ordinal);
            }
            if (type == MyAdminNonRetryableMessage_SecurityException && message!.Contains(MyAdminUnauthorizedAfterBillingAnswer, StringComparison.Ordinal))
            {
                return false;
            }
            return MyAdminBusinessRejectionTypes.Contains(type);
        }

        /// <summary>
        /// Indicates whether a MyAdmin answer is its verdict on the promo code, "Promo Code &lt;code&gt; is not valid for account &lt;account&gt;", a <c>MyAdminException</c>. A single-device provisioning checks the promo code only after MyAdmin has created the device, which it keeps; a bulk provisioning checks it before it creates any.
        /// </summary>
        /// <param name="message">The message of an exception, or a failure result's error message, that is known to come from a MyAdmin answer.</param>
        /// <returns><c>true</c> if MyAdmin rejected the promo code; otherwise, <c>false</c>.</returns>
        public static bool IsMyAdminPromoCodeVerdict(string? message)
        {
            return GetMyAdminJsonRpcErrorType(message) == MyAdminApiErrorExceptionMessage
                && !message!.Contains(MyAdminGatewayFailureMessage, StringComparison.Ordinal)
                && message.Contains(MyAdminPromoCodeVerdictMessage_Start, StringComparison.Ordinal)
                && message.Contains(MyAdminPromoCodeVerdictMessage_End, StringComparison.Ordinal);
        }

        /// <summary>
        /// Indicates whether MyAdmin answered that the session has expired: the type MyAdmin named in its answer (see <see cref="GetMyAdminJsonRpcErrorType(string?)"/>) is <c>SessionExpiredException</c>. MyAdmin checks the session before it carries out a request, so the request was not carried out.
        /// </summary>
        internal static bool IsMyAdminJsonRpcSessionExpiry(Exception exception)
        {
            var answer = FindMyAdminJsonRpcAnswer(exception);
            return answer != null && string.Equals(GetMyAdminJsonRpcErrorType(answer.Message), MyAdminSessionExpiredExceptionMessage, StringComparison.Ordinal);
        }

        static WebServerInvokerJsonException? FindMyAdminJsonRpcAnswer(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is WebServerInvokerJsonException answer)
                {
                    return answer;
                }
            }
            return null;
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for provisioning requests that MyAdmin provably rejected before processing them (see <see cref="IsMyAdminProvisioningRequestRejectedBeforeProcessing(Exception)"/>). An HTTP 429 is retried after the exponential backoff used for rate limiting, which the rate limiter is told of; a connection that could not be made, after the staggered delays used for other retries.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging details.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <param name="rateLimiter">The rate limiter to notify of 429 responses.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForProvisioningRequestsRejectedBeforeProcessing<TException>(
            IMyAdminExceptionHelper exceptionHelper,
            Logger logger,
            IMyAdminAPIRateLimiter? rateLimiter) where TException : Exception
        {
            static bool IsRateLimitResponse(Exception exception)
            {
                for (var current = exception; current != null; current = current.InnerException)
                {
                    if (current is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
                    {
                        return true;
                    }
                }
                return false;
            }

            return Policy
                .Handle<TException>(exception =>
                    exception is not MyAdminLoginFailedException
                    && IsMyAdminProvisioningRequestRejectedBeforeProcessing(exception))
                .WaitAndRetryAsync(
                    retryCount: MaxRetries,
                    sleepDurationProvider: (retryAttempt, exception, context) =>
                    {
                        if (!IsRateLimitResponse(exception))
                        {
                            return TimeSpan.FromSeconds(GetStaggeredRetryDelaySeconds(retryAttempt));
                        }

                        int retryAfterSeconds = GetExponentialBackoffSeconds(retryAttempt);
                        rateLimiter?.RecordRateLimitResponse(GetMethodNameFromContext(context), retryAfterSeconds);
                        return TimeSpan.FromSeconds(retryAfterSeconds);
                    },
                    onRetryAsync: async (exception, sleepDuration, attemptNumber, context) =>
                    {
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        var rejection = IsRateLimitResponse(exception) ? "rate limit (429)" : "connection could not be made";
                        logger.Warn($"[{methodName}] {nameof(MyAdminAPIResilienceHelper)}: MyAdmin rejected the request before processing it ({rejection}): '{exception.Message}'. Nothing was provisioned by it. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                        await Task.CompletedTask;
                    }
                );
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
        /// Creates a Polly <see cref="Context"/> with the method name set for rate limiting purposes, and the <paramref name="cancellationToken"/> that a re-authentication run by the session expiry policy is to observe. A retry policy's callback has no token parameter of its own, so the token travels in the context.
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
        /// Creates the Polly <see cref="Context"/> for a MyAdmin API call executed through the policies created by <see cref="CreateAsyncPolicyWrapForMyAdminAPICalls{TException}(IMyAdminExceptionHelper, Logger)"/> or <see cref="CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication{TException}"/>. Besides the method name and the <paramref name="cancellationToken"/> (as <see cref="CreateContextWithMethodName(string, CancellationToken)"/> sets them), the context carries the call's timeout, which the retry policies include in the line they log for each retry. Once the caller has cancelled the call, the retry policies log nothing for it, and the cancellation ends the call.
        /// </summary>
        /// <param name="methodName">The name of the API method being called.</param>
        /// <param name="timeoutSeconds">The call's timeout, in seconds, which applies to each attempt.</param>
        /// <param name="cancellationToken">The caller's <see cref="CancellationToken"/> for the call, if any. This must be the caller's own token, not a token linked to the call's timeout, so that a timed-out attempt is still logged as a retry.</param>
        /// <returns>A <see cref="Context"/> with the method name, the call's timeout and the caller's cancellation token set.</returns>
        public static Context CreateContextForMyAdminAPICall(string methodName, int timeoutSeconds, CancellationToken cancellationToken = default)
        {
            var context = CreateContextWithMethodName(methodName, cancellationToken);
            context[PollyContextKeyCallTimeoutTimeSpan] = TimeSpan.FromSeconds(timeoutSeconds);
            return context;
        }

        /// <summary>
        /// Gets the call's timeout, for logging, from a Polly <see cref="Context"/> created by <see cref="CreateContextForMyAdminAPICall(string, int, CancellationToken)"/>. Never throws: a context without the timeout gives "unknown", since an exception thrown from a retry policy's callback would escape the policy and end the call.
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
        /// Creates an <see cref="AsyncRetryPolicy"/> for handling rate limit (429) responses. Uses exponential backoff with the Retry-After header when available.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging details.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <param name="rateLimiter">The rate limiter to notify of 429 responses.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForRateLimiting<TException>(
            IMyAdminExceptionHelper exceptionHelper,
            Logger logger,
            IMyAdminAPIRateLimiter? rateLimiter) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not MyAdminLoginFailedException &&
                    (exception.Message.Contains(MyAdminRateLimitExceptionMessage_TooManyRequests, StringComparison.OrdinalIgnoreCase) ||
                    exception.Message.Contains(MyAdminRateLimitExceptionMessage_RateLimitExceeded, StringComparison.OrdinalIgnoreCase)))
                .WaitAndRetryAsync(
                    retryCount: MaxRateLimitRetries,
                    sleepDurationProvider: (retryAttempt, exception, context) =>
                    {
                        // Try to parse Retry-After from exception message or use exponential backoff
                        int retryAfterSeconds = ParseRetryAfterFromException(exception) ?? GetExponentialBackoffSeconds(retryAttempt);

                        // Notify the rate limiter of the 429 response (with method name from context)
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
                        logger.Warn($"[{methodName}] {nameof(MyAdminAPIResilienceHelper)} caught rate limit (429) exception: '{exception.Message}'. Waiting {sleepDuration.TotalSeconds:F0} seconds before retry (attempt {attemptNumber} of {MaxRateLimitRetries}).");

                        // Log rate limiter statistics if available
                        if (rateLimiter != null)
                        {
                            var stats = rateLimiter.GetStatistics(methodName);
                            logger.Debug($"[{methodName}] Rate limiter stats - Requests in last minute: {stats.RequestsInLastMinute}/{stats.MaxRequestsPerMinute}, " +
                                        $"Requests in last day: {stats.RequestsInLastDay}/{stats.MaxRequestsPerDay}");
                        }

                        await Task.CompletedTask;
                    }
                );
        }

        /// <summary>
        /// Attempts to parse a Retry-After value from an exception message.
        /// </summary>
        /// <param name="exception">The exception to parse.</param>
        /// <returns>The retry-after seconds if found, otherwise null.</returns>
        static int? ParseRetryAfterFromException(Exception exception)
        {
            // Look for patterns like "Retry-After: 60" or "retry after 60 seconds"
            var message = exception.Message;

            // Try to find "Retry-After:" header pattern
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
        /// <param name="retryAttempt">The current retry attempt number.</param>
        /// <returns>The number of seconds to wait.</returns>
        static int GetExponentialBackoffSeconds(int retryAttempt)
        {
            // Exponential backoff: 5, 10, 20, 40, 60, 60, 60...
            const int BaseDelaySeconds = 5;
            const int MaxDelaySeconds = 60;

            var delay = BaseDelaySeconds * (int)Math.Pow(2, retryAttempt - 1);
            return Math.Min(delay, MaxDelaySeconds);
        }

        /// <summary>
        /// Determines whether the specified exception represents a non-retryable error that should fail fast.
        /// Per the MyAdmin Exceptions Practices document, 400, 401, and 403 errors should not be retried
        /// unless the underlying input or credentials are changed. Programming errors (ArgumentException,
        /// InvalidOperationException) are also non-retryable.
        /// </summary>
        /// <param name="exception">The exception to evaluate.</param>
        /// <returns><c>true</c> if the exception is non-retryable; otherwise, <c>false</c>.</returns>
        public static bool IsNonRetryableException(Exception exception)
        {
            // Programming errors should never be retried.
            if (exception is ArgumentException || exception is InvalidOperationException)
            {
                return true;
            }

            // Check for non-retryable HTTP status codes, business error patterns, and whitelisted
            // exception types in the exception message. Per MYA WHITELISTED_TYPES guidance,
            // SecurityException, ArgumentException, DuplicateException, InvalidDataException,
            // and UserAuthenticationException should not be retried.
            var message = exception.Message;
            if (message.Contains(MyAdminNonRetryableMessage_BadRequest, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminNonRetryableMessage_Unauthorized, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminNonRetryableMessage_Forbidden, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminNonRetryableMessage_StatusCode400)
                || message.Contains(MyAdminNonRetryableMessage_StatusCode401)
                || message.Contains(MyAdminNonRetryableMessage_StatusCode403)
                || message.Contains(MyAdminNonRetryableMessage_IllegalFieldValue, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminNonRetryableMessage_DuplicateEntityError, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminNonRetryableMessage_SecurityException)
                || message.Contains(MyAdminNonRetryableMessage_DuplicateException)
                || message.Contains(MyAdminNonRetryableMessage_InvalidDataException)
                || message.Contains(MyAdminNonRetryableMessage_UserAuthenticationException))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for every exception except a ServiceUnavailable answer (handled by <see cref="CreateAsyncRetryPolicyForMyAdminAPICallsServiceUnavailable{TException}(IMyAdminExceptionHelper, Logger)"/>), a session expiry, a rate limit (429) answer, a MyAdminException answer (unless it reports a timeout), a login that gave up (<c>MyAdminLoginFailedException</c>, which no policy retries) and non-retryable exceptions. This includes timeouts, whichever form they take: the MyAdmin API client's own request timeout, the call timeout set by <see cref="MyAdminAPIHelper"/>, and a timeout reported by MyAdmin, including a MyAdminException answer that reports one. A call that times out is retried with the same timeout, so retrying it at once would mostly repeat the same request against a server that is slow or unavailable.
        /// A staggered delay is implemented between successive retry attempts.
        /// Non-retryable exceptions (400, 401, 403, business errors, programming errors) are excluded
        /// per the MyAdmin Exceptions Practices "Fail Fast" guidance.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging details.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForMyAdminAPICallsNotTimedOut<TException>(IMyAdminExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception.Message.Contains(MyAdminConnectionExceptionMessage_ServiceUnavailable) == false
                    && exception.Message.Contains(MyAdminSessionExpiredExceptionMessage) == false
                    && (exception.Message.Contains(MyAdminApiErrorExceptionMessage) == false || exception.Message.Contains(MyAdminTimeoutExceptionMessage_OperationTimedOut))
                    && !exception.Message.Contains(MyAdminRateLimitExceptionMessage_TooManyRequests, StringComparison.OrdinalIgnoreCase)
                    && !exception.Message.Contains(MyAdminRateLimitExceptionMessage_RateLimitExceeded, StringComparison.OrdinalIgnoreCase)
                    && !IsNonRetryableException(exception)
                    && exception is not MyAdminLoginFailedException)
                .WaitAndRetryAsync(
                    retryCount: MaxRetries,
                    sleepDurationProvider: (retryAttempt) => TimeSpan.FromSeconds(GetStaggeredRetryDelaySeconds(retryAttempt)),
                    onRetry: (exception, sleepDuration, attemptNumber, context) =>
                    {
                        // The caller has cancelled the call (for example, the adapter is stopping): log nothing. The wait before the retry then ends the call with the cancellation.
                        if (IsCallCancelledByCaller(context))
                        {
                            return;
                        }
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var callTimeout = GetCallTimeoutTextFromContext(context);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(MyAdminAPIResilienceHelper)} caught exception of type '{exception.GetType().Name}' with message '{exception.Message}'. MyAdmin API call timeout was {callTimeout}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                );
        }

        /// <summary>
        /// Returns the staggered delay, in seconds, before the given retry attempt: 1 second, then 10, 30, 60 and 300 seconds, then 600 seconds from the 41st attempt.
        /// </summary>
        static int GetStaggeredRetryDelaySeconds(int retryAttempt)
        {
            int sleepDurationSeconds;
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
            return sleepDurationSeconds;
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> for a ServiceUnavailable answer (an exception whose message contains <see cref="MyAdminConnectionExceptionMessage_ServiceUnavailable"/>).
        /// There is a one second delay before each retry attempt. Timeouts are not handled here: they get the staggered delays of <see cref="CreateAsyncRetryPolicyForMyAdminAPICallsNotTimedOut{TException}(IMyAdminExceptionHelper, Logger)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging details.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForMyAdminAPICallsServiceUnavailable<TException>(IMyAdminExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not MyAdminLoginFailedException
                    && exception.Message.Contains(MyAdminConnectionExceptionMessage_ServiceUnavailable))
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
                        var callTimeout = GetCallTimeoutTextFromContext(context);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(MyAdminAPIResilienceHelper)} caught exception of type '{exception.GetType().Name}' with message '{exception.Message}'. MyAdmin API call timeout was {callTimeout}. Retrying in {sleepDuration} (attempt {attemptNumber} of {MaxRetries}).");
                    }
                );
        }

        /// <summary>
        /// Creates an <see cref="AsyncRetryPolicy"/> that handles MyAdmin SessionExpiredException by re-authenticating and retrying.
        /// There is a one second delay before each retry attempt.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging details.</param>
        /// <param name="logger">The logger to be used for logging any exception and retry-related information.</param>
        /// <param name="reauthenticateAsync">The async function to call for re-authentication when session expires.</param>
        /// <param name="isSessionExpiry">Identifies a session expiry. If null, any exception whose message contains <see cref="MyAdminSessionExpiredExceptionMessage"/> is one.</param>
        /// <param name="wrapReauthenticationFailure">If <c>true</c>, a failed re-authentication, other than a <see cref="MyAdminLoginFailedException"/> or the cancellation of the token the call's <see cref="Context"/> carries, comes out of the policy as a <see cref="MyAdminReauthenticationFailedException"/>; otherwise, as itself.</param>
        /// <returns></returns>
        static AsyncRetryPolicy CreateAsyncRetryPolicyForSessionExpiry<TException>(IMyAdminExceptionHelper exceptionHelper, Logger logger, Func<CancellationToken, Task> reauthenticateAsync, Func<TException, bool>? isSessionExpiry = null, bool wrapReauthenticationFailure = false) where TException : Exception
        {
            return Policy
                .Handle<TException>(exception =>
                    exception is not MyAdminLoginFailedException
                    && (isSessionExpiry != null
                        ? isSessionExpiry(exception)
                        : exception.Message.Contains(MyAdminSessionExpiredExceptionMessage) == true))
                .WaitAndRetryAsync(
                    retryCount: MaxReauthenticationRetries,
                    sleepDurationProvider: (retryAttempt) => TimeSpan.FromSeconds(1),
                    onRetryAsync: async (exception, sleepDuration, attemptNumber, context) =>
                    {
                        exceptionHelper.LogException(exception, NLogLogLevelName.Warn, DefaultErrorMessagePrefix);
                        var methodName = GetMethodNameFromContext(context);
                        logger.Warn($"[{methodName}] {nameof(MyAdminAPIResilienceHelper)} detected MyAdmin session expiry: '{exception.Message}'. Attempting re-authentication (attempt {attemptNumber} of {MaxReauthenticationRetries}).");

                        var cancellationToken = GetCancellationTokenFromContext(context);
                        try
                        {
                            await reauthenticateAsync(cancellationToken);
                            logger.Info("MyAdmin re-authentication successful. Retrying original operation.");
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            // Cancelled by the caller (the adapter is stopping), not a failed re-authentication.
                            throw;
                        }
                        catch (Exception reauthException)
                        {
                            logger.Error($"Re-authentication failed: {reauthException.Message}");
                            // A MyAdminLoginFailedException is already the failure of the login, and comes out of every policy
                            // as it is, so that the caller can tell it apart.
                            if (wrapReauthenticationFailure && reauthException is not MyAdminLoginFailedException)
                            {
                                throw new MyAdminReauthenticationFailedException($"MyAdmin answered [{methodName}] that the session had expired, and the login to renew the session failed: {reauthException.Message}", reauthException);
                            }
                            throw;
                        }
                    }
                );
        }

        /// <summary>
        /// Creates an <see cref="AsyncPolicyWrap"/> that includes retry policies for MyAdmin API calls. The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout, and a retry uses the same timeout. Execute each call with a <see cref="Context"/> created by <see cref="CreateContextForMyAdminAPICall(string, int, CancellationToken)"/>.
        /// </summary>
        /// <typeparam name="TException">The type of <see cref="Exception"/> to be handled by the policy.</typeparam>
        /// <param name="exceptionHelper">The <see cref="MyAdminExceptionHelper"/> to be used for logging.</param>
        /// <param name="logger">The logger to be used for logging.</param>
        /// <returns></returns>
        public static AsyncPolicyWrap CreateAsyncPolicyWrapForMyAdminAPICalls<TException>(IMyAdminExceptionHelper exceptionHelper, Logger logger) where TException : Exception
        {
            var asyncRetryPolicyForServiceUnavailable = CreateAsyncRetryPolicyForMyAdminAPICallsServiceUnavailable<TException>(exceptionHelper, logger);
            var asyncRetryPolicyForNonTimedOut = CreateAsyncRetryPolicyForMyAdminAPICallsNotTimedOut<TException>(exceptionHelper, logger);
            return Policy.WrapAsync(asyncRetryPolicyForServiceUnavailable, asyncRetryPolicyForNonTimedOut);
        }
    }
}