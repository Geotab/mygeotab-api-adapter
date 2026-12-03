using MyGeotabAPIAdapter.DIGAPI.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly.Wrap;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MyGeotabAPIAdapter.DIGAPI
{
    /// <summary>
    /// A helper class to assist in working with the DIG (Data Intake Gateway) API.
    /// </summary>
    public class DIGAPIHelper : IDIGAPIHelper
    {
        /// <summary>
        /// The DIG API request limit, in seconds: the timeout of the <see cref="HttpClient"/> that <see cref="CreateHttpClient"/>
        /// builds. Each request, which is each attempt of a call, is ended after it if it is still running; a request that times
        /// out is retried with the same limit. It is not configurable: the DIG Adapter's <c>TimeoutSecondsForDIGTasks</c> setting does not change it.
        /// </summary>
        public const int RequestTimeoutSeconds = 100;

        /// <summary>
        /// Creates an <see cref="HttpClient"/> for DIG API requests, whose timeout is <see cref="RequestTimeoutSeconds"/>.
        /// </summary>
        /// <returns>A new <see cref="HttpClient"/> whose timeout is the DIG API request limit.</returns>
        public static HttpClient CreateHttpClient() => new() { Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds) };

        // Polly-related items:
        AsyncPolicyWrap? asyncDIGAPICallTimeoutAndRetryPolicyWrap;
        AsyncPolicyWrap? asyncDIGAPICallWithReauthPolicyWrap;

        readonly IDIGExceptionHelper exceptionHelper;
        readonly IDIGAPIRateLimiter rateLimiter;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly HttpClient httpClient;

        // DIG API connection parameters
        string digAPIEndpoint = string.Empty;
        string digAPIUsername = string.Empty;
        string digAPIPassword = string.Empty;

        // Token management
        DIGToken? bearerToken;
        DIGToken? refreshToken;

        // Lock object for thread-safe re-authentication
        readonly SemaphoreSlim reauthenticationLock = new(1, 1);

        // Keeps track of the current session generation for re-authentication
        long digSessionGeneration = 0;

        // The last login that gave up, or null once a login has succeeded since. While it is set, every call fails at once
        // with a DIGLoginFailedException, and only a direct login (the Orchestrator's) may try again: see
        // AuthenticateDIGAPIAsync and EnsureCredentials. Volatile, because the services read it on their own threads.
        volatile LoginFailureInfo? loginFailure;

        // Whether a login has ever succeeded. After one has, a helper without a usable token has lost its login, which is a
        // DIGLoginFailedException (the services wait for the Orchestrator's next login), not the InvalidOperationException
        // of a helper that was never logged in, which the services treat as fatal.
        volatile bool hasLoggedIn;

        /// <summary>
        /// The bearer token is proactively re-authenticated once its remaining lifetime falls to this buffer (in
        /// minutes) ahead of expiry. This is an internal resilience heuristic, not an operator setting — see
        /// <see cref="ShouldProactivelyRefreshBearerToken"/>, which additionally caps the effective buffer at half
        /// the token's lifetime so short-lived tokens are not refreshed on every call.
        /// </summary>
        public const int ProactiveTokenRefreshBufferMinutes = 60;

        static readonly TimeSpan ProactiveTokenRefreshBuffer = TimeSpan.FromMinutes(ProactiveTokenRefreshBufferMinutes);

        /// <summary>
        /// The most answers to one token refresh that DIG may give as successful but reporting an error before the refresh
        /// fails and the helper logs in again in full. Other failures in between (a timeout, a 5xx answer) are not counted,
        /// and are retried as before. With the general retry policy's waits (1 second, then 10 seconds), the login follows
        /// about 11 seconds after the first such answer when they come one after another; an error text saying "Service is
        /// unavailable" is retried every second instead, and one saying "rate limit" is not retried at all, so the login then
        /// follows sooner.
        /// </summary>
        public const int MaxRefreshErrorAnswers = 3;

        /// <summary>
        /// Maximum number of characters of a non-JSON DIG API error body retained by <see cref="ExtractErrorDetail"/>.
        /// A gateway's HTML error page can run to many kilobytes, all of which would otherwise reach both the log and
        /// the queue's failure-reason column.
        /// </summary>
        public const int MaxRawErrorBodyLength = 500;

        /// <summary>
        /// Stand-in used by <see cref="ExtractErrorDetail"/> when an unsuccessful response carries no body at all, so
        /// that the resulting message does not trail off after the status code.
        /// </summary>
        public const string EmptyErrorBodyPlaceholder = "(no response body)";

        /// <inheritdoc/>
        public bool DIGAPIIsAuthenticated { get; private set; }

        /// <inheritdoc/>
        public DIGToken? CurrentBearerToken => bearerToken;

        /// <inheritdoc/>
        public DIGToken? CurrentRefreshToken => refreshToken;

        /// <inheritdoc/>
        public LoginFailureInfo? LoginFailure => loginFailure;

        /// <summary>
        /// Initializes a new instance of the <see cref="DIGAPIHelper"/> class.
        /// </summary>
        /// <param name="exceptionHelper">The <see cref="IDIGExceptionHelper"/> to use for exception handling.</param>
        /// <param name="rateLimiter">The <see cref="IDIGAPIRateLimiter"/> to use for rate limiting. If null, a default rate limiter is created.</param>
        /// <param name="httpClient">The <see cref="HttpClient"/> to use for HTTP requests, whose timeout ends each request. If null, one is created by <see cref="CreateHttpClient"/>, with a timeout of <see cref="RequestTimeoutSeconds"/>.</param>
        public DIGAPIHelper(IDIGExceptionHelper exceptionHelper, IDIGAPIRateLimiter? rateLimiter = null, HttpClient? httpClient = null)
        {
            this.exceptionHelper = exceptionHelper;
            this.rateLimiter = rateLimiter ?? new DIGAPIRateLimiter();
            this.httpClient = httpClient ?? CreateHttpClient();
        }

        /// <inheritdoc/>
        public async Task AuthenticateDIGAPIAsync(string digApiEndpoint, string username, string password, CancellationToken cancellationToken = default)
        {
            // A caller of the public method is the Orchestrator (or a tool), whose login is the one that may try again after
            // a login has given up.
            cancellationToken.ThrowIfCancellationRequested();

            // Taken, as the re-authentication of a data call takes it, so that two logins never run at once. The login state
            // is several fields: a login that succeeds and one that gives up, interleaved, could leave the helper with no
            // tokens and no recorded failure.
            await reauthenticationLock.WaitAsync(cancellationToken);
            try
            {
                await AuthenticateDIGAPIAsync(digApiEndpoint, username, password, isDirectLogin: true, cancellationToken);

                // A data call that was waiting for the lock to log in again finds that this login has done so.
                Interlocked.Increment(ref digSessionGeneration);
            }
            finally
            {
                reauthenticationLock.Release();
            }
        }

        /// <summary>
        /// Authenticates with the DIG API.
        /// </summary>
        /// <param name="digApiEndpoint">The DIG API endpoint.</param>
        /// <param name="username">The DIG username.</param>
        /// <param name="password">The DIG password.</param>
        /// <param name="isDirectLogin"><c>false</c> for a re-login started by a data call (see <see cref="ReauthenticateAsync"/>). Such a login is refused while <see cref="LoginFailure"/> is set, so that only the Orchestrator logs in again after a login has given up, at the pace of its back-off.</param>
        /// <param name="cancellationToken">Ends the authentication, including its retries and the waits between them.</param>
        async Task AuthenticateDIGAPIAsync(string digApiEndpoint, string username, string password, bool isDirectLogin, CancellationToken cancellationToken)
        {
            const string MethodName = "Authenticate";

            // A caller that has already been cancelled (the adapter is stopping) gets its cancellation before any attempt.
            cancellationToken.ThrowIfCancellationRequested();

            // Refused here, not only in ReauthenticateAsync, so that every non-direct path is covered, including the full
            // login that follows a failed token refresh. A refusal is not a new failure: it neither counts nor resets anything.
            var lastLoginFailure = loginFailure;
            if (!isDirectLogin && lastLoginFailure != null)
            {
                throw new DIGLoginFailedException(lastLoginFailure.Cause);
            }

            logger.Info($"Authenticating DIG API (URL: '{digApiEndpoint}', username: '{username}').");

            // The tokens of the last successful login, if any, are kept while this login is retried or if it is cancelled,
            // replaced when it succeeds, and cleared only if it gives up (see the general catch below). The helper is shared
            // by every service, and this login may be retried for as long as an outage lasts: the other callers go on using
            // the last good tokens meanwhile, rather than finding the helper unauthenticated.

            // Store connection parameters for re-authentication.
            digAPIEndpoint = digApiEndpoint.TrimEnd('/');
            digAPIUsername = username;
            digAPIPassword = password;

            SetAsyncPolicyWrapForDIGAPICalls();

            try
            {
                var pollyContext = DIGAPIResilienceHelper.CreateContextForDIGAPICall(MethodName, httpClient.Timeout, cancellationToken);

                // The caller's token reaches the retry policy, which stops retrying and ends its wait between attempts
                // when it is cancelled, and the request itself. The Polly context carries it too, so that the retry policies
                // log nothing once the caller has cancelled the login. The token the policy passes to the delegate is left
                // unused, as before; the request's time limit is the HTTP client's timeout.
                await asyncDIGAPICallTimeoutAndRetryPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName, cancellationToken);

                    var requestBody = new
                    {
                        Username = digAPIUsername,
                        Password = digAPIPassword
                    };

                    var content = new StringContent(
                        JsonSerializer.Serialize(requestBody),
                        Encoding.UTF8,
                        "application/json");

                    var response = await httpClient.PostAsync(
                        $"{digAPIEndpoint}/authentication/authenticate",
                        content,
                        cancellationToken);

                    var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

                    // DIG answers 401 to credentials it can't authenticate. A 403 is treated the same way: the login is
                    // forbidden, and repeating it unchanged won't help. Neither is retried (the policies exclude the
                    // exception by type): logging in again and again with rejected credentials risks locking the account.
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        throw new DIGLoginFailedException(LoginFailureCause.CredentialsRejected,
                            new DIGConnectionException($"DIG API authentication failed with status [{(int)response.StatusCode}] ({response.StatusCode}): {NeutraliseStatusTokens(responseContent)}"));
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new DIGConnectionException($"DIG API authentication failed with status {response.StatusCode}: {NeutraliseStatusTokens(responseContent)}");
                    }

                    var authResponse = JsonSerializer.Deserialize<DIGAPIResponse<DIGAuthenticationResult>>(
                        responseContent,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    // A success without a bearer token is not a usable login: it fails, and the last good tokens are kept.
                    if (authResponse?.Data != null && authResponse.Data.Authenticated && !string.IsNullOrEmpty(authResponse.Data.BearerToken?.TokenString))
                    {
                        bearerToken = authResponse.Data.BearerToken;
                        refreshToken = authResponse.Data.RefreshToken;
                        DIGAPIIsAuthenticated = true;
                        hasLoggedIn = true;

                        // Any successful login ends the login-failed state. In practice that is the Orchestrator's, as the
                        // others are refused while it lasts. Cleared after the tokens are in place, so that a caller that
                        // finds it cleared also finds them.
                        loginFailure = null;
                        logger.Info($"DIG API authentication successful. User: '{digAPIUsername}'.");
                    }
                    else if (authResponse?.Data != null && !authResponse.Data.Authenticated)
                    {
                        // DIG's specification documents a 401 for credentials it can't authenticate, not a success that
                        // reports the login as not authenticated. Should one come, it is taken at its word, as rejected
                        // credentials. A response without data at all is retried as before.
                        var errorMessage = authResponse.HasErrors
                            ? NeutraliseStatusTokens(string.Join(", ", authResponse.Error))
                            : "the response reported the login as not authenticated";
                        throw new DIGLoginFailedException(LoginFailureCause.CredentialsRejected,
                            new DIGConnectionException($"DIG API authentication failed: {errorMessage}"));
                    }
                    else
                    {
                        var errorMessage = authResponse?.HasErrors == true
                            ? NeutraliseStatusTokens(string.Join(", ", authResponse.Error))
                            : authResponse?.Data?.Authenticated == true ? "the response carried no bearer token" : "Unknown authentication error";
                        throw new DIGConnectionException($"DIG API authentication failed: {errorMessage}");
                    }
                }, pollyContext, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller, not a loss of connectivity: let the cancellation through as it is. The last good
                // tokens are kept, as other callers may still be using them.
                throw;
            }
            catch (Exception exception)
            {
                // The login has given up: its retry policy does not retry this failure. Whatever the cause, the helper is
                // now in the login-failed state: the failure is recorded, for the back-off of the next login to be measured
                // from, and every call fails at once with a DIGLoginFailedException until a direct login succeeds. A
                // connectivity loss is retried inside the login, so it can't normally end up here; if it does, it counts as
                // any other failure.
                var cause = exception is DIGLoginFailedException { Cause: LoginFailureCause.CredentialsRejected }
                    ? LoginFailureCause.CredentialsRejected
                    : LoginFailureCause.Other;
                var previousLoginFailure = loginFailure;

                // Recorded BEFORE the tokens are cleared, so that a call that finds no tokens also finds the failure and
                // throws a DIGLoginFailedException rather than an InvalidOperationException, which the services treat as fatal.
                loginFailure = new LoginFailureInfo(cause, (previousLoginFailure?.ConsecutiveFailures ?? 0) + 1, DateTime.UtcNow);

                // Only now is the authentication reset, so that the next data call fails at once instead of trying the last
                // tokens.
                bearerToken = null;
                refreshToken = null;
                DIGAPIIsAuthenticated = false;

                if (exception is DIGLoginFailedException)
                {
                    throw;
                }
                throw new DIGLoginFailedException(cause, exception);
            }
        }

        /// <summary>
        /// Checks that the helper has a usable login before a DIG API call, and on each attempt within one, and returns the
        /// bearer token to send. Each attempt reads the token through this method, right before building its request, so
        /// that a login giving up during the call's retries stops the call rather than letting it send a request without a
        /// token.
        /// </summary>
        /// <param name="isWithinAttempt"><c>true</c> when called inside an attempt, once the call has passed its entry check.</param>
        /// <returns>The bearer token's string.</returns>
        /// <exception cref="DIGLoginFailedException">The last login gave up; or a login has succeeded, but the token is no longer usable. The policies don't retry it.</exception>
        /// <exception cref="InvalidOperationException">At entry, the helper has never had a usable login: <see cref="AuthenticateDIGAPIAsync(string, string, string, CancellationToken)"/> has not been called, or has not yet succeeded.</exception>
        string EnsureCredentials(bool isWithinAttempt = false)
        {
            ThrowIfLoginFailed();

            var token = bearerToken;
            if (DIGAPIIsAuthenticated && token != null && !string.IsNullOrEmpty(token.TokenString))
            {
                return token.TokenString;
            }

            // A login that gives up records its failure before it clears the tokens, so a failure recorded since the first
            // check is found here.
            ThrowIfLoginFailed();

            // Once a login has succeeded (always so within an attempt: the call got past its entry check), a token that is no
            // longer usable means the login has been lost. That is not retried, as an InvalidOperationException would be,
            // and the services wait for the next login rather than treating it as fatal.
            if (isWithinAttempt || hasLoggedIn)
            {
                throw new DIGLoginFailedException(LoginFailureCause.Other);
            }
            throw new InvalidOperationException($"DIG API is not authenticated. Authenticate using the {nameof(AuthenticateDIGAPIAsync)} method first.");
        }

        /// <summary>
        /// Reads the refresh token inside an attempt, after <see cref="EnsureCredentials"/>, for a call that sends it.
        /// </summary>
        /// <returns>The refresh token's string.</returns>
        /// <exception cref="DIGLoginFailedException">The refresh token is no longer usable. The policies don't retry it.</exception>
        string GetRefreshTokenWithinAttempt()
        {
            var token = refreshToken;
            if (token == null || string.IsNullOrEmpty(token.TokenString))
            {
                throw new DIGLoginFailedException(LoginFailureCause.Other);
            }
            return token.TokenString;
        }

        /// <inheritdoc/>
        public async Task RefreshTokensAsync(CancellationToken cancellationToken = default)
        {
            const string MethodName = "RefreshToken";

            cancellationToken.ThrowIfCancellationRequested();
            EnsureCredentials();

            if (refreshToken == null || string.IsNullOrEmpty(refreshToken.TokenString))
            {
                throw new InvalidOperationException("No refresh token available. Please re-authenticate.");
            }

            logger.Debug("Refreshing DIG API tokens.");

            SetAsyncPolicyWrapForDIGAPICalls();

            // Set when DIG answers the refresh as a success that carries neither a usable bearer token nor an error.
            var refreshAnswerUnusable = false;

            // The successes that reported an error so far, and the text of the last one. Once there are
            // MaxRefreshErrorAnswers of them, the refresh fails below, after the retries.
            var refreshErrorAnswers = 0;
            string? lastRefreshError = null;

            try
            {
                var pollyContext = DIGAPIResilienceHelper.CreateContextForDIGAPICall(MethodName, httpClient.Timeout, cancellationToken);

                // As for the login: the caller's token reaches the retry policy, the rate limiter, the request and the Polly
                // context.
                await asyncDIGAPICallTimeoutAndRetryPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName, cancellationToken);

                    // The tokens are read now, on each attempt, not once before the retries: see EnsureCredentials.
                    var requestBody = new
                    {
                        BearerToken = EnsureCredentials(isWithinAttempt: true),
                        RefreshToken = GetRefreshTokenWithinAttempt()
                    };

                    var content = new StringContent(
                        JsonSerializer.Serialize(requestBody),
                        Encoding.UTF8,
                        "application/json");

                    var response = await httpClient.PostAsync(
                        $"{digAPIEndpoint}/authentication/refresh-token",
                        content,
                        cancellationToken);

                    var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        // Emit the NUMERIC status code (mirroring PostRecordsAsync/GetInvalidRecordsAsync) so a rejected
                        // refresh token (401/403) is NOT swallowed by the generic non-reauth retry policy
                        // (CreateAsyncRetryPolicyForDIGAPICallsNotTimedOut excludes messages containing "401"/"403"). With the
                        // numeric code present, the exception propagates to ReauthenticateAsync's catch, which escalates to a
                        // full re-login (AuthenticateDIGAPIAsync) instead of retrying the dead refresh token forever.
                        throw new DIGConnectionException($"DIG API token refresh failed with status [{(int)response.StatusCode}] ({response.StatusCode}): {NeutraliseStatusTokens(responseContent)}");
                    }

                    var refreshResponse = JsonSerializer.Deserialize<DIGAPIResponse<DIGAuthenticationResult>>(
                        responseContent,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    // Only a bearer token with a token string makes a usable refresh. Installed, an empty one would fail every
                    // data call after it.
                    if (refreshResponse?.Data != null && !string.IsNullOrEmpty(refreshResponse.Data.BearerToken?.TokenString))
                    {
                        bearerToken = refreshResponse.Data.BearerToken;
                        refreshToken = refreshResponse.Data.RefreshToken;
                        refreshAnswerUnusable = false;
                        logger.Info("DIG API tokens refreshed successfully.");
                    }
                    else if (refreshResponse?.HasErrors == true)
                    {
                        // An error DIG reports in a success: retried, in case it passes, but only until MaxRefreshErrorAnswers
                        // such answers have come. The caller holds the re-authentication lock, so every DIG call that needs a
                        // new token, and the Orchestrator's own login, waits for this refresh: retried without end, it would
                        // stall them all. The last one fails below, after the retries, so that the caller logs in again.
                        lastRefreshError = NeutraliseStatusTokens(string.Join(", ", refreshResponse.Error));
                        if (++refreshErrorAnswers >= MaxRefreshErrorAnswers)
                        {
                            return;
                        }
                        throw new DIGConnectionException($"DIG API token refresh failed: {lastRefreshError}");
                    }
                    else
                    {
                        // A success with neither a usable bearer token nor an error: not retried, since DIG may give the same
                        // answer to every refresh. It fails below, after the retries, so that the caller logs in again.
                        refreshAnswerUnusable = true;
                    }
                }, pollyContext, cancellationToken);

                if (refreshAnswerUnusable)
                {
                    // The last good tokens are kept. ReauthenticateAsync falls back to a full login, as for a rejected refresh
                    // token.
                    throw new DIGConnectionException("DIG API token refresh failed: the response carried no bearer token.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller, not a loss of connectivity: let the cancellation through as it is.
                throw;
            }
            catch (Exception exception)
            {
                if (exceptionHelper.ExceptionIsRelatedToDIGConnectivityLoss(exception))
                {
                    throw new DIGConnectionException("An exception occurred while attempting to refresh DIG API tokens.", exception);
                }
                throw;
            }

            if (refreshErrorAnswers >= MaxRefreshErrorAnswers)
            {
                // As for an answer with no bearer token: the last good tokens are kept, and ReauthenticateAsync falls back to a
                // full login. Thrown here, after the catches, so that DIG's error text, which this message carries for the
                // log, is never classified as a loss of connectivity (it may say "Service is unavailable"), which would
                // replace the message with a generic one.
                throw new DIGConnectionException($"DIG API token refresh failed: DIG answered {refreshErrorAnswers} refresh attempts as successful but reported an error, the last one: {lastRefreshError}");
            }
        }

        /// <inheritdoc/>
        public async Task RevokeTokensAsync()
        {
            const string MethodName = "RevokeToken";

            EnsureCredentials();

            logger.Debug("Revoking DIG API tokens.");

            SetAsyncPolicyWrapForDIGAPICalls();

            try
            {
                var pollyContext = DIGAPIResilienceHelper.CreateContextForDIGAPICall(MethodName, httpClient.Timeout);

                await asyncDIGAPICallTimeoutAndRetryPolicyWrap!.ExecuteAsync(async ctx =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName);

                    // The tokens are read now, on each attempt, not once before the retries: see EnsureCredentials.
                    var requestBody = new
                    {
                        BearerToken = EnsureCredentials(isWithinAttempt: true),
                        RefreshToken = GetRefreshTokenWithinAttempt()
                    };

                    var content = new StringContent(
                        JsonSerializer.Serialize(requestBody),
                        Encoding.UTF8,
                        "application/json");

                    var response = await httpClient.PostAsync(
                        $"{digAPIEndpoint}/authentication/revoke-token",
                        content);

                    if (!response.IsSuccessStatusCode)
                    {
                        var responseContent = await response.Content.ReadAsStringAsync();
                        throw new DIGConnectionException($"DIG API token revocation failed with status {response.StatusCode}: {NeutraliseStatusTokens(responseContent)}");
                    }

                    bearerToken = null;
                    refreshToken = null;
                    DIGAPIIsAuthenticated = false;
                    logger.Info("DIG API tokens revoked successfully.");
                }, pollyContext);
            }
            catch (Exception exception)
            {
                if (exceptionHelper.ExceptionIsRelatedToDIGConnectivityLoss(exception))
                {
                    throw new DIGConnectionException("An exception occurred while attempting to revoke DIG API tokens.", exception);
                }
                throw;
            }
        }

        /// <inheritdoc/>
        public async Task<PostRecordsResult> PostRecordsAsync(IList<object> records, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default)
        {
            const string MethodName = "PostRecords";

            ArgumentNullException.ThrowIfNull(records);

            if (records.Count == 0)
            {
                return new PostRecordsResult
                {
                    IsSuccess = true,
                    TrackingId = null
                };
            }

            if (records.Count > 5000)
            {
                throw new ArgumentException("Maximum of 5000 records can be posted at once.", nameof(records));
            }

            logger.Debug($"Posting {records.Count} record(s) to DIG API.");

            // A caller that has already been cancelled gets its cancellation, not the exception of a helper without a usable
            // login: an InvalidOperationException before its first login succeeds, or a DIGLoginFailedException after a login
            // gave up.
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCredentials();
            SetAsyncPolicyWrapForDIGAPICallsWithReauthentication();
            await EnsureBearerTokenFreshAsync(cancellationToken);

            PostRecordsResult? result = null;
            var stopwatch = Stopwatch.StartNew();

            // The retry policy observes both tokens, so that a request cancelled on its own ends the call instead of
            // being retried.
            using var pollyCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestCancellationToken);

            try
            {
                var pollyContext = DIGAPIResilienceHelper.CreateContextForDIGAPICall(MethodName, httpClient.Timeout, cancellationToken);

                // The caller's cancellationToken ends the retry policy's waits, any further attempt, the rate limiter's wait
                // and a re-authentication; the request itself takes only the requestCancellationToken, so that a request
                // already on the wire can be let finish. The token the policy passes to the delegate is left unused, as
                // before; the request's time limit is the HTTP client's timeout.
                await asyncDIGAPICallWithReauthPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName, cancellationToken);

                    // Read on each attempt, right before the request is built: a login may have given up during an earlier
                    // attempt's retry wait (see EnsureCredentials).
                    var currentBearerToken = EnsureCredentials(isWithinAttempt: true);

                    var content = new StringContent(
                        JsonSerializer.Serialize(records),
                        Encoding.UTF8,
                        "application/json");

                    var request = new HttpRequestMessage(HttpMethod.Post, $"{digAPIEndpoint}/records")
                    {
                        Content = content
                    };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", currentBearerToken);

                    var response = await httpClient.SendAsync(request, requestCancellationToken);
                    var responseContent = await response.Content.ReadAsStringAsync(requestCancellationToken);

                    if (response.IsSuccessStatusCode)
                    {
                        // Returns only DIG's answer, carrying a tracking id. Any other body throws a retryable exception,
                        // except one labelled JSON that won't parse (JsonException): see DeserializeSuccessResponse.
                        var apiResponse = DeserializeSuccessResponse<DIGAPIResponse<Guid>>(MethodName, response, responseContent, answer => answer.Data != Guid.Empty, cancellationToken);

                        result = new PostRecordsResult
                        {
                            IsSuccess = true,
                            TrackingId = apiResponse.Data
                        };

                        logger.Debug($"Successfully posted {records.Count} record(s). TrackingId: {result.TrackingId}");
                    }
                    else
                    {
                        var statusCode = (int)response.StatusCode;

                        // Parsed defensively: an error body is not necessarily JSON (see ExtractErrorDetail). Letting a
                        // JsonException escape here would pre-empt the throw below, which is the only thing that puts
                        // the numeric status code in front of the resilience predicates.
                        var errorDetail = ExtractErrorDetail(responseContent, out var rawErrorBody);
                        if (rawErrorBody != null)
                        {
                            // The character count is reported HERE and not in errorDetail: errorDetail is
                            // interpolated into the thrown message the resilience predicates read, and a length of
                            // 400 or 429 would steer it. A log line steers nothing.
                            logger.Warn($"DIG API {MethodName} received an unusable error body ({responseContent.Trim().Length} characters) with HTTP {statusCode} ({response.StatusCode}): {rawErrorBody}");
                        }

                        // Non-retryable client errors — return error result immediately without throwing.
                        if (statusCode == 400 || statusCode == 413)
                        {
                            result = new PostRecordsResult
                            {
                                IsSuccess = false,
                                TrackingId = null,
                                ErrorMessage = $"DIG API returned {response.StatusCode}: {errorDetail}",
                                ErrorSource = ErrorSource.DIGAPI,
                                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                            };
                            logger.Error($"DIG API {MethodName} non-retryable error: {result.ErrorMessage}");
                            return;
                        }

                        // All other errors — throw so Polly policies can handle retries, token refresh, or rate limiting.
                        // The numeric status code MUST appear in the message: the token-expiry/rate-limit Polly predicates
                        // match on "401"/"403"/"429", whereas {response.StatusCode} renders the enum name (e.g. "Unauthorized").
                        throw new Exception($"DIG API returned [{statusCode}] ({response.StatusCode}): {errorDetail}");
                    }
                }, pollyContext, pollyCancellationTokenSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || requestCancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller (the adapter is stopping): neither a loss of connectivity nor a failed post. Let the
                // cancellation through as it is, so that the caller keeps the records queued rather than recording them as
                // failed.
                throw;
            }
            catch (Exception exception)
            {
                stopwatch.Stop();

                // A DIGConnectionException - in practice a DIGLoginFailedException, when the re-login this call started gave
                // up or the helper has no usable login - says nothing about the records. Let it through as it is, so that the
                // caller keeps them queued, rather than returning a failure, which moves them to the fail tables.
                if (exception is DIGConnectionException)
                {
                    throw;
                }

                if (exceptionHelper.ExceptionIsRelatedToDIGConnectivityLoss(exception))
                {
                    throw new DIGConnectionException("An exception occurred while attempting to post records to the DIG API.", exception);
                }

                result = new PostRecordsResult
                {
                    IsSuccess = false,
                    TrackingId = null,
                    ErrorMessage = exception.Message,
                    ErrorSource = ErrorSource.Middleware,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                };

                logger.Error($"DIG API {MethodName} failed: {exception.Message}");
            }

            stopwatch.Stop();
            if (result != null)
            {
                result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            }

            return result ?? throw new InvalidOperationException($"{MethodName} failed to return a result.");
        }

        /// <inheritdoc/>
        public DIGAPIRateLimiterStatistics GetRateLimiterStatistics()
        {
            return rateLimiter.GetStatistics();
        }

        /// <inheritdoc/>
        public DIGAPIRateLimiterMethodStatistics GetRateLimiterStatistics(string methodName)
        {
            return rateLimiter.GetStatistics(methodName);
        }

        /// <inheritdoc/>
        public async Task<GetInvalidRecordsResult> GetInvalidRecordsAsync(long? nextResultKey = null, int numberOfResults = 1000, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default)
        {
            const string MethodName = "GetInvalidRecords";

            if (numberOfResults < 1 || numberOfResults > 50000)
            {
                throw new ArgumentException("NumberOfResults must be between 1 and 50000.", nameof(numberOfResults));
            }

            logger.Debug($"Retrieving invalid records from DIG API (NextResultKey: {nextResultKey?.ToString() ?? "null"}, NumberOfResults: {numberOfResults}).");

            // As in PostRecordsAsync: a caller that has already been cancelled gets its cancellation first.
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCredentials();
            SetAsyncPolicyWrapForDIGAPICallsWithReauthentication();
            await EnsureBearerTokenFreshAsync(cancellationToken);

            GetInvalidRecordsResult? result = null;
            var stopwatch = Stopwatch.StartNew();

            // The retry policy observes both tokens, so that a request cancelled on its own ends the call instead of
            // being retried.
            using var pollyCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestCancellationToken);

            try
            {
                var pollyContext = DIGAPIResilienceHelper.CreateContextForDIGAPICall(MethodName, httpClient.Timeout, cancellationToken);

                // The tokens are used as in PostRecordsAsync.
                await asyncDIGAPICallWithReauthPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName, cancellationToken);

                    // Build query string
                    var queryParams = new List<string>
                    {
                        $"NumberOfResults={numberOfResults}"
                    };
                    if (nextResultKey.HasValue)
                    {
                        queryParams.Add($"NextResultKey={nextResultKey.Value}");
                    }
                    var queryString = string.Join("&", queryParams);

                    // Read on each attempt, as in PostRecordsAsync.
                    var currentBearerToken = EnsureCredentials(isWithinAttempt: true);

                    var request = new HttpRequestMessage(HttpMethod.Get, $"{digAPIEndpoint}/invalidrecords?{queryString}");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", currentBearerToken);

                    var response = await httpClient.SendAsync(request, requestCancellationToken);
                    var responseContent = await response.Content.ReadAsStringAsync(requestCancellationToken);

                    if (response.IsSuccessStatusCode)
                    {
                        // As in PostRecordsAsync: the answer returned carries invalid record data.
                        var apiResponse = DeserializeSuccessResponse<DIGAPIResponse<DIGInvalidRecordsResponseData>>(MethodName, response, responseContent, answer => answer.Data != null, cancellationToken);
                        var data = apiResponse.Data!;

                        result = new GetInvalidRecordsResult
                        {
                            IsSuccess = true,
                            NextResultKey = data.NextResultKey,
                            CurrentResultKey = data.CurrentResultKey,
                            TotalNumberOfInvalidRecords = data.TotalNumberOfInvalidRecords,
                            CurrentNumberOfInvalidRecords = data.CurrentNumberOfInvalidRecords,
                            InvalidRecords = data.InvalidRecords ?? new List<DIGInvalidRecord>()
                        };

                        logger.Debug($"Successfully retrieved {result.CurrentNumberOfInvalidRecords} invalid record(s) from DIG API. Total available: {result.TotalNumberOfInvalidRecords}");
                    }
                    else
                    {
                        var statusCode = (int)response.StatusCode;

                        // Parsed defensively: an error body is not necessarily JSON (see ExtractErrorDetail). Letting a
                        // JsonException escape here would pre-empt the throw below, which is the only thing that puts
                        // the numeric status code in front of the resilience predicates.
                        var errorDetail = ExtractErrorDetail(responseContent, out var rawErrorBody);
                        if (rawErrorBody != null)
                        {
                            // The character count is reported HERE and not in errorDetail: errorDetail is
                            // interpolated into the thrown message the resilience predicates read, and a length of
                            // 400 or 429 would steer it. A log line steers nothing.
                            logger.Warn($"DIG API {MethodName} received an unusable error body ({responseContent.Trim().Length} characters) with HTTP {statusCode} ({response.StatusCode}): {rawErrorBody}");
                        }

                        // Non-retryable client errors — return error result immediately without throwing.
                        if (statusCode == 400)
                        {
                            result = new GetInvalidRecordsResult
                            {
                                IsSuccess = false,
                                NextResultKey = null,
                                CurrentResultKey = nextResultKey,
                                TotalNumberOfInvalidRecords = 0,
                                CurrentNumberOfInvalidRecords = 0,
                                InvalidRecords = new List<DIGInvalidRecord>(),
                                ErrorMessage = $"DIG API returned {response.StatusCode}: {errorDetail}",
                                ErrorSource = ErrorSource.DIGAPI,
                                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                            };
                            logger.Error($"DIG API {MethodName} non-retryable error: {result.ErrorMessage}");
                            return;
                        }

                        // All other errors — throw so Polly policies can handle retries, token refresh, or rate limiting.
                        // The numeric status code MUST appear in the message: the token-expiry/rate-limit Polly predicates
                        // match on "401"/"403"/"429", whereas {response.StatusCode} renders the enum name (e.g. "Unauthorized").
                        throw new Exception($"DIG API returned [{statusCode}] ({response.StatusCode}): {errorDetail}");
                    }
                }, pollyContext, pollyCancellationTokenSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || requestCancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller (the adapter is stopping): neither a loss of connectivity nor a failed retrieval.
                throw;
            }
            catch (Exception exception)
            {
                stopwatch.Stop();

                // As in PostRecordsAsync: a DIGConnectionException (in practice a DIGLoginFailedException) is let through
                // rather than returned as a failure.
                if (exception is DIGConnectionException)
                {
                    throw;
                }

                if (exceptionHelper.ExceptionIsRelatedToDIGConnectivityLoss(exception))
                {
                    throw new DIGConnectionException("An exception occurred while attempting to retrieve invalid records from the DIG API.", exception);
                }

                result = new GetInvalidRecordsResult
                {
                    IsSuccess = false,
                    NextResultKey = null,
                    CurrentResultKey = nextResultKey,
                    TotalNumberOfInvalidRecords = 0,
                    CurrentNumberOfInvalidRecords = 0,
                    InvalidRecords = new List<DIGInvalidRecord>(),
                    ErrorMessage = exception.Message,
                    ErrorSource = ErrorSource.Middleware,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                };

                logger.Error($"DIG API {MethodName} failed: {exception.Message}");
            }

            stopwatch.Stop();
            if (result != null)
            {
                result.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            }

            return result ?? throw new InvalidOperationException($"{MethodName} failed to return a result.");
        }

        /// <summary>
        /// Determines whether the supplied bearer token should be proactively re-authenticated ahead of expiry.
        /// Refresh is triggered once the token's remaining lifetime falls to <paramref name="buffer"/>, except that
        /// the buffer is capped at half the token's total lifetime (when the token's <see cref="DIGToken.Created"/>
        /// time is known) so that short-lived tokens are not refreshed on every call. Returns <c>false</c> when the
        /// token is null or has no known expiry, in which case the reactive 401/403 retry policy is relied upon.
        /// </summary>
        /// <param name="bearerToken">The current bearer token.</param>
        /// <param name="buffer">How close to expiry the token may be before a proactive refresh is warranted.</param>
        public static bool ShouldProactivelyRefreshBearerToken(DIGToken? bearerToken, TimeSpan buffer)
        {
            if (bearerToken == null || bearerToken.Expires == default)
            {
                return false;
            }

            var effectiveBuffer = buffer;
            if (bearerToken.Created != default && bearerToken.Expires > bearerToken.Created)
            {
                var halfLifetime = TimeSpan.FromTicks((bearerToken.Expires - bearerToken.Created).Ticks / 2);
                if (halfLifetime < effectiveBuffer)
                {
                    effectiveBuffer = halfLifetime;
                }
            }

            return bearerToken.TimeUntilExpiry <= effectiveBuffer;
        }

        /// <summary>
        /// Extracts a human-readable error detail from the body of an unsuccessful DIG API response.
        /// <para>
        /// The body is NOT guaranteed to be JSON: an intervening gateway or load balancer may answer a 5xx with its
        /// own HTML error page. Deserializing such a body throws a <see cref="JsonException"/>, and because the
        /// general retry policy deliberately excludes <see cref="JsonException"/> (a <i>successful</i> response
        /// labelled JSON that won't parse is a malformed DIG answer and not worth retrying; for the two data calls, a
        /// successful response that is not labelled JSON never gets that far, see <see cref="DeserializeSuccessResponse{T}"/>,
        /// while the login and the token refresh still parse any successful body and fail on one that isn't JSON) that exception
        /// reaches no policy at all — the call is abandoned without a
        /// single retry and the caller discards the payload. Callers therefore MUST route error bodies through this
        /// method rather than deserializing them directly, so that the numeric-status-code exception the resilience
        /// predicates match on is the exception that actually gets thrown.
        /// </para>
        /// </summary>
        /// <param name="responseContent">The raw response body.</param>
        /// <param name="rawErrorBody">
        /// When the body yielded no usable detail - it is not JSON, or it parsed but carried no <c>error</c>
        /// property - receives it trimmed and truncated to <see cref="MaxRawErrorBodyLength"/> characters, for the
        /// caller to log. <c>null</c> otherwise.
        /// </param>
        /// <returns>
        /// The joined <see cref="DIGAPIResponse{T}.Error"/> entries when the body carries any; otherwise a short
        /// descriptor. See the remarks on why the raw body is deliberately excluded from the return value.
        /// </returns>
        /// <remarks>
        /// The raw body is returned via <paramref name="rawErrorBody"/> rather than inlined into the detail
        /// because the detail is interpolated into the exception message that the resilience predicates inspect.
        /// An error page happening to contain a status code — in a request id, a byte count, a timestamp — must not
        /// route a 5xx to the re-authentication or non-retryable path, which is the very class of defect this guard
        /// removes.
        /// <para>
        /// That guarantee no longer rests on this method alone, and the earlier wording here overstated what it
        /// gives. The second return path below joins <see cref="DIGAPIResponse{T}.Error"/> and so returns upstream
        /// text verbatim, by design and unchanged since before this guard existed — so "the detail is free of
        /// unvetted upstream text" was never true of every path. What makes the routing safe is that the predicates
        /// now match a DELIMITED status code ("[401]", not "401") that only the thrower emits, and that the upstream
        /// text on that path has its square brackets rewritten (<see cref="NeutraliseStatusTokens"/>), so no upstream
        /// text can produce one. See the constants in DIGAPIResilienceHelper; the two forms are a pair and changing
        /// one without the other breaks the routing silently.
        /// </para>
        /// <para>
        /// The same reasoning bars any number COMPUTED from the body. A descriptor reading "… response body (400
        /// characters) …" steers policy exactly as a request id would, and a given gateway returns a fixed-shape
        /// error page, so an unlucky page length would misroute every one of that deployment's upstream errors
        /// rather than an occasional one. The descriptors this method can return are therefore fixed strings, and
        /// the character count is logged by the caller alongside the body.
        /// </para>
        /// </remarks>
        public static string ExtractErrorDetail(string responseContent, out string? rawErrorBody)
        {
            rawErrorBody = null;

            // JsonSerializer.Deserialize raises ArgumentNullException - NOT JsonException - for a null input,
            // so the catch below would not hold it and it would escape, pre-empting the throw that puts the
            // numeric status code in front of the resilience predicates. That guarantee is the only reason
            // this method exists. No caller in this solution reaches it, because HttpContent.ReadAsStringAsync
            // returns "" and never null; the guard is here because the method is public and the guarantee
            // should not rest on that staying true. Widening the catch to Exception would close the same hole
            // by also swallowing real faults, which is why it is a guard and not a wider catch. An empty or
            // whitespace body already produced this placeholder by way of a JsonException, and still does.
            if (string.IsNullOrWhiteSpace(responseContent))
            {
                return EmptyErrorBodyPlaceholder;
            }

            try
            {
                var apiResponse = JsonSerializer.Deserialize<DIGAPIResponse<string>>(
                    responseContent,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                // A body that CARRIES errors is returned as those errors, with square brackets rewritten - see
                // NeutraliseStatusTokens.
                var detail = string.Join(", ", apiResponse?.Error ?? new List<string>());
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    return NeutraliseStatusTokens(detail);
                }

                // The body parsed but produced nothing to say, by either of two routes. Its "error" property was
                // absent or empty - DIGAPIResponse<T>.Error initialises to an EMPTY LIST, so the join yields "" -
                // or the body was the JSON literal "null", which deserialises to a null response altogether.
                //
                // That second route used to fall back to inlining the WHOLE RAW BODY as the detail, which is the
                // one thing this method must never do: the return value is interpolated into the exception
                // message the resilience predicates read, and they match on bare substrings. A four-character
                // "null" carries no digits and so could not in fact steer anything - but the invariant should
                // hold by construction, not by arithmetic on the single body shape that happens to reach it.
                //
                // An intervening gateway answering a 502 with
                // {"message":"upstream connect error"} lands here, and used to be discarded twice over: the thrown
                // message trailed off after the colon, and because no JsonException was raised the body was never
                // logged either. Route it the same way as a non-JSON body, so the gateway's explanation at least
                // reaches the log.
                return DescribeUnusableErrorBody(responseContent, "unrecognized-shape", out rawErrorBody);
            }
            catch (JsonException)
            {
                return DescribeUnusableErrorBody(responseContent, "non-JSON", out rawErrorBody);
            }
        }

        /// <summary>
        /// Rewrites square brackets in upstream text as parentheses, for text that is about to be interpolated into
        /// an exception message the resilience predicates read.
        /// </summary>
        /// <remarks>
        /// The predicates route on a bracketed status code ("[400]", "[401]") that only the thrower is meant to emit.
        /// Upstream text naming an array element - "records[400]" - contains the token itself, and a 5xx carrying it
        /// was excluded from the general retry policy, matched by no other one, and dead-lettered after one
        /// attempt. Brackets are the one character the tokens and ordinary upstream text share, so rewriting them
        /// makes the tokens thrower-only while the text still reads the same in the log.
        /// </remarks>
        /// <param name="upstreamText">Text taken from a DIG API response.</param>
        /// <returns>The text, with every '[' and ']' replaced by '(' and ')'.</returns>
        public static string NeutraliseStatusTokens(string upstreamText)
        {
            return upstreamText.Replace('[', '(').Replace(']', ')');
        }

        /// <summary>
        /// Renders an error body that yielded no usable detail and hands the body itself back for the caller to
        /// log. Shared by the two ways that happens - a body that is not JSON at all, and one that parses but
        /// carries no <c>error</c> property - so that both reach the log by the same route.
        /// </summary>
        /// <param name="responseContent">The raw response body.</param>
        /// <param name="bodyKind">Short label naming why the body was unusable; appears in the returned descriptor.</param>
        /// <param name="rawErrorBody">
        /// Receives the body trimmed and truncated to <see cref="MaxRawErrorBodyLength"/> characters, or
        /// <c>null</c> when there is no body to log.
        /// </param>
        /// <returns>
        /// A short descriptor, deliberately free of unvetted upstream text AND of any number derived from it. See
        /// the remarks on <see cref="ExtractErrorDetail"/>: the descriptor is interpolated into the exception
        /// message the resilience predicates inspect, and a body's own character count is as capable of steering
        /// policy selection as its text. The count belongs in the log line beside the body, and the callers put it
        /// there.
        /// </returns>
        static string DescribeUnusableErrorBody(string responseContent, string bodyKind, out string? rawErrorBody)
        {
            rawErrorBody = null;

            if (string.IsNullOrWhiteSpace(responseContent))
            {
                return EmptyErrorBodyPlaceholder;
            }

            rawErrorBody = TrimAndTruncateBodyForLog(responseContent);

            // Every value this method can return is a FIXED string carrying no digits - this one, the two
            // bodyKind labels, and EmptyErrorBodyPlaceholder. That is the invariant, and it is what keeps
            // routing dependent on the real status code alone. Do not interpolate a length here.
            return $"{bodyKind} response body; see log for content";
        }

        /// <summary>
        /// Trims a response body and truncates it to <see cref="MaxRawErrorBodyLength"/> characters, for a log line.
        /// </summary>
        /// <param name="responseContent">The raw response body, which must not be blank.</param>
        /// <returns>The trimmed body, truncated with a note of its full length if it was longer.</returns>
        static string TrimAndTruncateBodyForLog(string responseContent)
        {
            var trimmed = responseContent.Trim();
            return trimmed.Length <= MaxRawErrorBodyLength
                ? trimmed
                : $"{trimmed[..MaxRawErrorBodyLength]}... (truncated; {trimmed.Length} characters total)";
        }

        /// <summary>
        /// Indicates whether a media type labels a JSON body: <c>application/json</c>, <c>text/json</c>, or any type with
        /// the <c>+json</c> structured syntax suffix (such as <c>application/problem+json</c>), in any letter case.
        /// </summary>
        /// <param name="mediaType">The media type, without parameters.</param>
        static bool IsJsonMediaType(string mediaType)
        {
            return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || mediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase)
                || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Deserializes the body of a successful (2xx) answer to a data call (a record post or an invalid record retrieval),
        /// or throws a retryable exception if the answer did not come from the DIG API.
        /// <para>
        /// DIG answers in JSON, labelled <c>application/json</c>, and its successful answer carries what the call asked for: a
        /// post's tracking id, or a page of invalid record data (<paramref name="isDigAnswer"/>). A successful answer without
        /// it comes from something in between, such as a proxy's or gateway's page, so the request almost certainly did not
        /// reach DIG. Reporting it as a failure would move the records to the fail tables, and reporting it as a success would
        /// take them off the queue with nothing to show that DIG has them. It is retried instead, with the same back-off as a
        /// timeout. The <c>Content-Type</c> header, compared without its parameters and in any letter case, decides how a body
        /// that won't parse is treated, and whether DIG's answer under another content type is used with a warning:
        /// </para>
        /// <list type="bullet">
        /// <item>A JSON media type (see <see cref="IsJsonMediaType"/>): the body is deserialized. A body that won't parse
        /// (not JSON, an empty body, or a value of the wrong type, such as a post's <c>data</c> that is <c>null</c> or not a
        /// GUID) throws <see cref="JsonException"/>, which no retry policy handles: a malformed DIG answer would only be
        /// repeated, so the call fails. A body that parses but is not DIG's answer (<c>{}</c>, <c>null</c>, other JSON, a
        /// post's empty tracking id, invalid records' <c>data</c> missing or <c>null</c>) is retried.</item>
        /// <item>Any other media type, no <c>Content-Type</c> header, or one that can't be read: if the body is DIG's answer it
        /// is used, with a warning: retrying it would post records DIG has already accepted, again and again, if DIG or
        /// something on the way ever labelled its answers differently. Any other body (a page, an empty body, other JSON) is
        /// not from DIG, and the call is retried.</item>
        /// </list>
        /// </summary>
        /// <remarks>
        /// The exception's message holds only fixed text and the numeric status code. The content type and the body are
        /// upstream text, which the resilience predicates must never see (see <see cref="ExtractErrorDetail"/>): they go to
        /// the log line written here instead.
        /// </remarks>
        /// <typeparam name="T">The type of the response body.</typeparam>
        /// <param name="methodName">The name of the DIG API method, for the log line.</param>
        /// <param name="response">The successful response.</param>
        /// <param name="responseContent">The response's body.</param>
        /// <param name="isDigAnswer">Whether a deserialized body is DIG's answer to this call, carrying what it asked for.</param>
        /// <param name="cancellationToken">The caller's token: once it is cancelled, the call is not retried, and the log line
        /// says so.</param>
        /// <returns>The deserialized body: DIG's answer, for which <paramref name="isDigAnswer"/> holds.</returns>
        T DeserializeSuccessResponse<T>(string methodName, HttpResponseMessage response, string responseContent, Func<T, bool> isDigAnswer, CancellationToken cancellationToken) where T : class
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var jsonSerializerOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var isLabelledJson = !string.IsNullOrWhiteSpace(mediaType) && IsJsonMediaType(mediaType);

            // The typed header is null both when there is none and when it can't be parsed, so the log lines read the header
            // as it was sent.
            var contentTypeForLog = response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var contentTypeValues)
                ? $"content type '{contentTypeValues}'"
                : "no content type";

            T? parsed = null;
            if (isLabelledJson)
            {
                // Throws JsonException for a body that won't parse: see the summary.
                parsed = JsonSerializer.Deserialize<T>(responseContent, jsonSerializerOptions);
                if (parsed != null && isDigAnswer(parsed))
                {
                    return parsed;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(responseContent))
                {
                    try
                    {
                        parsed = JsonSerializer.Deserialize<T>(responseContent, jsonSerializerOptions);
                    }
                    catch (JsonException)
                    {
                        // Not JSON: not DIG's answer.
                    }
                }

                if (parsed != null && isDigAnswer(parsed))
                {
                    logger.Warn($"DIG API {methodName} received the DIG API's answer with {contentTypeForLog}, not a JSON content type. The answer is used.");
                    return parsed;
                }
            }

            // A FIXED string carrying no digits, as for DescribeUnusableErrorBody: it goes into the thrown message.
            var reason = isLabelledJson
                ? "a JSON content type and a body that is not a DIG API answer"
                : string.IsNullOrWhiteSpace(mediaType)
                    ? "no usable content type and a body that is not a DIG API answer"
                    : "a content type that is not JSON and a body that is not a DIG API answer";

            var statusCode = (int)response.StatusCode;
            var bodyForLog = string.IsNullOrWhiteSpace(responseContent)
                ? "no body"
                : $"a body of {responseContent.Trim().Length} characters: {TrimAndTruncateBodyForLog(responseContent)}";
            var outcome = cancellationToken.IsCancellationRequested
                ? "The adapter is stopping, so the request is not retried."
                : "The request is retried.";
            logger.Warn($"DIG API {methodName} received a successful response that did not come from the DIG API. {outcome} HTTP {statusCode} ({response.StatusCode}), {contentTypeForLog}, {bodyForLog}");

            throw new Exception($"DIG API returned [{statusCode}] ({response.StatusCode}) with {reason}: the response did not come from the DIG API; see log for content");
        }

        /// <summary>
        /// Proactively re-authenticates ahead of bearer-token expiry when the token is within
        /// <see cref="ProactiveTokenRefreshBuffer"/> of expiring. Best-effort: any failure is logged and swallowed so
        /// the reactive 401/403 re-authentication retry policy can still recover on the subsequent API call. A cancellation
        /// by the caller is not a failure, and is let through.
        /// </summary>
        /// <param name="cancellationToken">Ends the re-authentication, including its retries and the waits between them; used when the adapter stops.</param>
        async Task EnsureBearerTokenFreshAsync(CancellationToken cancellationToken)
        {
            var token = bearerToken;
            if (!ShouldProactivelyRefreshBearerToken(token, ProactiveTokenRefreshBuffer))
            {
                return;
            }

            logger.Info($"DIG bearer token expires in {token!.TimeUntilExpiry.TotalSeconds:F0}s; re-authenticating ahead of expiry.");
            try
            {
                await ReauthenticateAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DIGLoginFailedException)
            {
                // The re-login gave up, or was refused because an earlier one had: there is no backstop to fall back on, so
                // the call ends here rather than logging that one remains.
                throw;
            }
            catch (Exception exception)
            {
                logger.Warn($"Proactive DIG token refresh failed; the reactive 401/403 re-authentication retry policy remains as a backstop. Error: {exception.Message}");
            }

            // If the re-login gave up, it cleared the tokens: the call must not go on to send its request without one, which
            // its retry policy would then retry for good. This throws a DIGLoginFailedException in that case: the call has
            // passed its entry check, so a login has succeeded.
            EnsureCredentials(isWithinAttempt: true);
        }

        /// <summary>
        /// Re-authenticates with the DIG API using stored credentials.
        /// </summary>
        /// <param name="cancellationToken">Ends the wait for another thread's re-authentication, the token refresh and the login, including their retries; used when the adapter stops.</param>
        async Task ReauthenticateAsync(CancellationToken cancellationToken)
        {
            long generationAtEntry = Interlocked.Read(ref digSessionGeneration);

            // After a login has given up, only the Orchestrator logs in again, at the pace of its back-off. A data call that
            // gets a 401 meanwhile, for a request it sent before the failure, gets this instead of a login of its own.
            ThrowIfLoginFailed();

            await reauthenticationLock.WaitAsync(cancellationToken);
            try
            {
                // Checked again: the login another caller ran while this one waited for the lock may have given up.
                ThrowIfLoginFailed();

                if (Interlocked.Read(ref digSessionGeneration) != generationAtEntry)
                {
                    logger.Debug("Re-authentication skipped - another thread already re-authenticated.");
                    return;
                }

                if (string.IsNullOrEmpty(digAPIEndpoint) || string.IsNullOrEmpty(digAPIUsername) || string.IsNullOrEmpty(digAPIPassword))
                {
                    throw new InvalidOperationException("Cannot re-authenticate: credentials or API endpoint not available. Call AuthenticateDIGAPIAsync first.");
                }

                // Try to use refresh token first if available and not expired
                if (refreshToken != null && !refreshToken.IsExpired)
                {
                    logger.Info("Refreshing DIG API tokens due to bearer token expiry.");
                    try
                    {
                        await RefreshTokensAsync(cancellationToken: cancellationToken);
                        Interlocked.Increment(ref digSessionGeneration);
                        return;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // A cancelled refresh is not a failed one: the full login below would throw away a refresh token
                        // that may still be good.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.Warn($"Token refresh failed, falling back to full re-authentication: {ex.Message}");
                    }
                }

                logger.Info("Re-authenticating with DIG API.");
                await AuthenticateDIGAPIAsync(digAPIEndpoint, digAPIUsername, digAPIPassword, isDirectLogin: false, cancellationToken);
                Interlocked.Increment(ref digSessionGeneration);
            }
            finally
            {
                reauthenticationLock.Release();
            }
        }

        /// <summary>
        /// Throws a <see cref="DIGLoginFailedException"/> if the last login gave up.
        /// </summary>
        void ThrowIfLoginFailed()
        {
            var lastLoginFailure = loginFailure;
            if (lastLoginFailure != null)
            {
                throw new DIGLoginFailedException(lastLoginFailure.Cause);
            }
        }

        /// <summary>
        /// Sets the async policy wrap for DIG API calls (without re-authentication). The policies do not limit the duration of an attempt: each request is bounded by the HTTP client's timeout, which the call passes to the policies, for logging, in the Polly context created by <see cref="DIGAPIResilienceHelper.CreateContextForDIGAPICall(string, TimeSpan, CancellationToken)"/>.
        /// </summary>
        void SetAsyncPolicyWrapForDIGAPICalls()
        {
            asyncDIGAPICallTimeoutAndRetryPolicyWrap ??= DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICalls<Exception>(
                (DIGExceptionHelper)exceptionHelper,
                logger);
        }

        /// <summary>
        /// Sets the async policy wrap for DIG API calls with automatic re-authentication on token expiry. As for <see cref="SetAsyncPolicyWrapForDIGAPICalls"/>, each request is bounded by the HTTP client's timeout.
        /// </summary>
        void SetAsyncPolicyWrapForDIGAPICallsWithReauthentication()
        {
            asyncDIGAPICallWithReauthPolicyWrap ??= DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication<Exception>(
                (DIGExceptionHelper)exceptionHelper,
                logger,
                ReauthenticateAsync,
                rateLimiter);
        }
    }
}