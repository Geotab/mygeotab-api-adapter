using MyGeotabAPIAdapter.Exceptions;

namespace MyGeotabAPIAdapter.DIGAPI
{
    /// <summary>
    /// Interface for a helper class to assist in working with the DIG API. Each request a call makes is ended, if it is still running, after the timeout of the helper's <see cref="HttpClient"/>: <see cref="DIGAPIHelper.RequestTimeoutSeconds"/> (100) seconds as the DIG Adapter builds that client.
    /// </summary>
    public interface IDIGAPIHelper
    {
        /// <summary>
        /// Indicates whether the DIG API session is authenticated. Once a login has succeeded, this stays true, with the
        /// tokens of the last successful login or token refresh, while a later login is retried or after it is cancelled;
        /// it becomes false when a later login gives up or the tokens are revoked.
        /// </summary>
        bool DIGAPIIsAuthenticated { get; }

        /// <summary>
        /// Gets the current bearer token, if authenticated.
        /// </summary>
        DIGToken? CurrentBearerToken { get; }

        /// <summary>
        /// Gets the current refresh token, if authenticated.
        /// </summary>
        DIGToken? CurrentRefreshToken { get; }

        /// <summary>
        /// The last login that gave up, or <c>null</c> if none has since the last successful login. While it is set, the
        /// helper is logged out: every call throws a <see cref="DIGLoginFailedException"/> without a request, and a re-login
        /// that a call would start is refused. Only a call of <see cref="AuthenticateDIGAPIAsync"/> logs in again, and its
        /// success clears this. A caller that logs in again uses <see cref="LoginBackoff.NextAttemptUtc"/> to pace its
        /// attempts.
        /// </summary>
        LoginFailureInfo? LoginFailure { get; }

        /// <summary>
        /// Authenticates with the DIG API.
        /// </summary>
        /// <param name="digApiEndpoint">The DIG API endpoint (e.g., "https://dig.geotab.com:443").</param>
        /// <param name="username">The DIG username.</param>
        /// <param name="password">The DIG password.</param>
        /// <param name="cancellationToken">Ends the authentication, including its retries and the waits between them, with an <see cref="OperationCanceledException"/>; used when the adapter stops.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        /// <exception cref="DIGLoginFailedException">The login gave up: DIG rejected the credentials (HTTP 401 or 403, or a response reporting the login as not authenticated), which is not retried, or the login failed in a way its retry policy does not retry. <see cref="LoginFailure"/> records the failure, and the helper is logged out until a login succeeds. A loss of connectivity is retried, not thrown.</exception>
        Task AuthenticateDIGAPIAsync(string digApiEndpoint, string username, string password, CancellationToken cancellationToken = default);

        /// <summary>
        /// Refreshes the current tokens using the existing bearer and refresh tokens.
        /// </summary>
        /// <param name="cancellationToken">Ends the refresh, including its retries and the waits between them, with an <see cref="OperationCanceledException"/>; used when the adapter stops.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        /// <exception cref="DIGLoginFailedException">The last login gave up (see <see cref="LoginFailure"/>), or the tokens were lost during the refresh's retries.</exception>
        /// <exception cref="DIGConnectionException">The refresh did not produce usable tokens, and the current tokens are kept: the caller logs in again. Among the causes: DIG rejected the refresh token (HTTP 401 or 403), or answered with another status that is not retried; DIG answered as a success with neither a usable bearer token nor an error, which is not retried; DIG answered as a success that reported an error, <see cref="DIGAPIHelper.MaxRefreshErrorAnswers"/> times; or the refresh failed in a way classified as a loss of connectivity.</exception>
        Task RefreshTokensAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Revokes the current tokens.
        /// </summary>
        /// <returns>A task representing the asynchronous operation.</returns>
        /// <exception cref="DIGLoginFailedException">The last login gave up (see <see cref="LoginFailure"/>), or the tokens were lost during the revocation's retries.</exception>
        Task RevokeTokensAsync();

        /// <summary>
        /// Posts records to the DIG API.
        /// </summary>
        /// <param name="records">The records to post.</param>
        /// <param name="cancellationToken">Ends the call with an <see cref="OperationCanceledException"/> at its next wait or attempt: the retry policy's waits, the rate limiter's wait and any re-authentication. It does not end a request already under way; used when the adapter stops.</param>
        /// <param name="requestCancellationToken">Ends a request already under way, and the call with it, with an <see cref="OperationCanceledException"/>. A caller cancels it later than <paramref name="cancellationToken"/> to let a request in progress finish.</param>
        /// <returns>A <see cref="PostRecordsResult"/>. A cancellation is never returned as a failure result: it is thrown.</returns>
        /// <exception cref="DIGLoginFailedException">The re-login the call started gave up, the last login had given up (see <see cref="LoginFailure"/>), or a login succeeded but its tokens have since been lost (revoked, for example). It is never returned as a failure result: the records were not rejected, and stay queued.</exception>
        /// <exception cref="InvalidOperationException">No login has succeeded yet.</exception>
        Task<PostRecordsResult> PostRecordsAsync(IList<object> records, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default);

        /// <summary>
        /// Gets the current rate limiter statistics.
        /// </summary>
        /// <returns>A <see cref="DIGAPIRateLimiterStatistics"/> object.</returns>
        DIGAPIRateLimiterStatistics GetRateLimiterStatistics();

        /// <summary>
        /// Gets the current rate limiter statistics for a specific method.
        /// </summary>
        /// <param name="methodName">The name of the API method.</param>
        /// <returns>A <see cref="DIGAPIRateLimiterMethodStatistics"/> object.</returns>
        DIGAPIRateLimiterMethodStatistics GetRateLimiterStatistics(string methodName);

        /// <summary>
        /// Retrieves invalid records from the DIG API.
        /// </summary>
        /// <param name="nextResultKey">The cursor value to continue pagination. Null for the first request.</param>
        /// <param name="numberOfResults">The maximum number of records to retrieve per request. Default is 1000, max is 50000.</param>
        /// <param name="cancellationToken">Ends the call with an <see cref="OperationCanceledException"/> at its next wait or attempt: the retry policy's waits, the rate limiter's wait and any re-authentication. It does not end a request already under way; used when the adapter stops.</param>
        /// <param name="requestCancellationToken">Ends a request already under way, and the call with it, with an <see cref="OperationCanceledException"/>.</param>
        /// <returns>A <see cref="GetInvalidRecordsResult"/>. A cancellation is never returned as a failure result: it is thrown.</returns>
        /// <exception cref="DIGLoginFailedException">The re-login the call started gave up, the last login had given up (see <see cref="LoginFailure"/>), or a login succeeded but its tokens have since been lost (revoked, for example). It is never returned as a failure result.</exception>
        /// <exception cref="InvalidOperationException">No login has succeeded yet.</exception>
        Task<GetInvalidRecordsResult> GetInvalidRecordsAsync(long? nextResultKey = null, int numberOfResults = 1000, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default);
    }
}