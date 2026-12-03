using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;

namespace MyGeotabAPIAdapter.MyAdminAPI
{
    /// <summary>
    /// Interface for a helper class to assist in working with the MyAdmin API.
    /// </summary>
    public interface IMyAdminAPIHelper
    {
        /// <summary>
        /// The default timeout in seconds for MyAdmin API requests.
        /// </summary>
        const int DefaultTimeoutSeconds = 30;

        /// <summary>
        /// Indicates whether the MyAdmin API session is authenticated. Once a login has succeeded, this stays true, with the
        /// session of that login, while a later login is retried or after it is cancelled; it becomes false only when a
        /// later login gives up.
        /// </summary>
        bool MyAdminAPIIsAuthenticated { get; }

        /// <summary>
        /// The last login that gave up, or <c>null</c> if none has since the last successful login. While it is set, the
        /// helper is logged out: every call throws a <see cref="MyAdminLoginFailedException"/> without a request, and a
        /// re-login that a session expiry would start is refused. Only a call of <see cref="AuthenticateMyAdminAPIAsync"/>
        /// logs in again, and its success clears this. A caller that logs in again uses
        /// <see cref="LoginBackoff.NextAttemptUtc"/> to pace its attempts.
        /// </summary>
        LoginFailureInfo? LoginFailure { get; }

        /// <summary>
        /// Authenticates with the MyAdmin API.
        /// </summary>
        /// <param name="myAdminApiEndpoint">The MyAdmin API endpoint.</param>
        /// <param name="username">The MyAdmin username.</param>
        /// <param name="password">The MyAdmin password.</param>
        /// <param name="requestTimeoutSeconds">The timeout, in seconds, for API requests.</param>
        /// <param name="cancellationToken">Ends the authentication, including its retries and the waits between them, with an <see cref="OperationCanceledException"/>; used when the adapter stops.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        /// <exception cref="MyAdminLoginFailedException">The login gave up: MyAdmin rejected the credentials (a UserAuthenticationException, a SecurityException, or an Unauthorized or Forbidden answer), which is not retried, or the login failed in a way its retry policy does not retry. <see cref="LoginFailure"/> records the failure, and the helper is logged out until a login succeeds. A loss of connectivity is retried, not thrown.</exception>
        Task AuthenticateMyAdminAPIAsync(string myAdminApiEndpoint, string username, string password, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default);

        /// <summary>
        /// Calls the MyAdmin API <see href="https://developers.geotab.com/myAdmin/apiReference/methods/GetDeviceDatabaseNamesAsync/index.html">GetDeviceDatabaseNamesAsync</see> method.
        /// </summary>
        /// <param name="serialNumbers">The array of serial numbers for which to retrieve that list of owner and shared databases.</param>
        /// <param name="requestTimeoutSeconds">The timeout, in seconds, for each request. The call uses a MyAdmin API client of its own, so the whole of it applies, even beyond the 5 minutes after which the client shared by the other calls ends a request.</param>
        /// <param name="cancellationToken">Ends the call with an <see cref="OperationCanceledException"/> at its next wait or attempt: the retry policy's waits, the rate limiter's wait and any re-authentication. It does not end a request already under way; used when the adapter stops.</param>
        /// <param name="requestCancellationToken">Ends a request already under way, and the call with it, with an <see cref="OperationCanceledException"/>.</param>
        /// <returns>A <see cref="GetDeviceDatabaseNamesResult"/>. A cancellation is never returned as a failure result: it is thrown.</returns>
        /// <exception cref="MyAdminLoginFailedException">The re-login the call started gave up, or the last login had given up (see <see cref="LoginFailure"/>). It is never returned as a failure result.</exception>
        /// <exception cref="InvalidOperationException">No login has succeeded yet.</exception>
        Task<GetDeviceDatabaseNamesResult> GetDeviceDatabaseNamesAsync(IList<string> serialNumbers, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default);

        /// <summary>
        /// Calls the MyAdmin API <see href="https://developers.geotab.com/myAdmin/apiReference/methods/ProvisionDevicesBulk/index.html">ProvisionDevicesBulk</see> method to provision multiple devices in a single call (up to 1000 per call).
        /// </summary>
        /// <param name="productId">The product ID for the devices to provision.</param>
        /// <param name="quantity">The number of devices to provision (1-1000).</param>
        /// <param name="erpNo">Optional ERP number for the account.</param>
        /// <param name="hardwareId">Optional hardware ID.</param>
        /// <param name="promoCode">Optional promo code for third-party devices.</param>
        /// <param name="subPlan">Optional subscription plan for OEM devices.</param>
        /// <param name="requestTimeoutSeconds">The timeout, in seconds, for API requests. Each request of up to 1000 devices gets at least the timeout <see cref="MyAdminAPIHelper.GetBulkProvisioningTimeoutSeconds(int, int)"/> returns for its size.</param>
        /// <returns>A list of <see cref="ProvisionDeviceResult"/> — one per provisioned device.</returns>
        /// <exception cref="MyAdminLoginFailedException">The last login had given up (see <see cref="LoginFailure"/>) when the call was made, or the login it started to renew an expired session before its first request was answered gave up. MyAdmin checks the session before it carries out a request, so nothing was provisioned. For a later request, the call instead returns the earlier requests' results with a failure result for each device not sent.</exception>
        /// <exception cref="InvalidOperationException">No login has succeeded yet.</exception>
        /// <exception cref="MyGeotabAPIAdapter.Exceptions.MyAdminConnectionException">MyAdmin answered that the session had expired for the call's first request, and the attempt to renew it failed other than by the login giving up. MyAdmin did not process the request. For a later request, the call instead returns the earlier requests' results with a failure result for each device not sent.</exception>
        /// <exception cref="MyGeotabAPIAdapter.Exceptions.MyAdminProvisioningOutcomeUnknownException">A request may have reached MyAdmin but no answer came back, so MyAdmin may have provisioned some or all of its devices without returning their serial numbers. The request is not sent again. The exception carries the results of the call's earlier requests.</exception>
        Task<IList<ProvisionDeviceResult>> ProvisionDevicesBulkAsync(int productId, int quantity, string? erpNo = null, int? hardwareId = null, string? promoCode = null, string? subPlan = null, int requestTimeoutSeconds = DefaultTimeoutSeconds);

        /// <summary>
        /// Calls the MyAdmin API <see href="https://developers.geotab.com/myAdmin/apiReference/methods/ProvisionDeviceToAccount/index.html">ProvisionDeviceToAccount</see> method.
        /// </summary>
        /// <param name="dbGdaQProvisionDevice">The <see cref="DbGdaQProvisionDevice"/> entity containing device provisioning parameters.</param>
        /// <param name="requestTimeoutSeconds">The timeout, in seconds, for API requests.</param>
        /// <param name="cancellationToken">Ends the call with an <see cref="OperationCanceledException"/> at its next wait or attempt: the retry policy's waits, the rate limiter's wait and any re-authentication. It does not end a request already under way; used when the adapter stops.</param>
        /// <param name="requestCancellationToken">Ends a request already under way, and the call with it, with an <see cref="OperationCanceledException"/>. A caller cancels it later than <paramref name="cancellationToken"/> to let a request in progress finish.</param>
        /// <param name="sendHooks">Optional steps run around each attempt that may reach MyAdmin (see <see cref="ProvisioningSendHooks"/>): one immediately before each such attempt, and one after each attempt MyAdmin rejected before processing it.</param>
        /// <returns>A <see cref="ProvisionDeviceResult"/>. A cancellation is never returned as a failure result: it is thrown. A request that may have reached MyAdmin without an answer coming back is not sent again: its failure result has <see cref="ProvisionDeviceResult.MayHaveBeenProvisioned"/> set. So has the failure result of a MyAdmin error answer that isn't its verdict on the request (see <see cref="MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(string?)"/>), and of a failed result MyAdmin returns, which carries the serial number of the device MyAdmin created: MyAdmin creates the device before it provisions it, and keeps it. MyAdmin's verdict on the promo code, which it gives after it has created the device, is a failure result without it, whose error message still says that MyAdmin may already have provisioned the device.</returns>
        /// <exception cref="MyAdminLoginFailedException">The re-login the call started gave up, or the last login had given up (see <see cref="LoginFailure"/>). MyAdmin checks the session before it carries out a request, so the device was not provisioned. It is never returned as a failure result: the device was not rejected, and stays queued.</exception>
        /// <exception cref="InvalidOperationException">No login has succeeded yet.</exception>
        /// <exception cref="MyGeotabAPIAdapter.Exceptions.MyAdminConnectionException">MyAdmin answered that the session had expired, and the attempt to renew it failed other than by the login giving up. MyAdmin did not process the request.</exception>
        /// <exception cref="MyGeotabAPIAdapter.Exceptions.MyAdminProvisioningRequestNotSentException"><see cref="ProvisioningSendHooks.BeforeSendAsync"/> failed, other than by the cancellation of <paramref name="cancellationToken"/>, so the attempt was not sent; every earlier attempt of the call was rejected by MyAdmin before processing it, so the device was not provisioned. Its inner exception is the failure. It is never retried, and never returned as a failure result.</exception>
        Task<ProvisionDeviceResult> ProvisionDeviceToAccountAsync(DbGdaQProvisionDevice dbGdaQProvisionDevice, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default, ProvisioningSendHooks? sendHooks = null);

        /// <summary>
        /// Test method to verify that the session expiry re-authentication policy works correctly.
        /// </summary>
        /// <param name="requestTimeoutSeconds">The timeout in seconds for the request.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        Task TestSessionExpiryReauthenticationAsync(int requestTimeoutSeconds = 30);
    }
}