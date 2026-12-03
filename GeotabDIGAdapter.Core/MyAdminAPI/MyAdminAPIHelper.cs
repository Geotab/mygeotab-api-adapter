using Geotab.Checkmate.ObjectModel;
using Geotab.Internal.MyAdmin.APILib.Geotab.MyAdmin.MyAdminApi.ObjectModel;
using MyAdminApiLib.Geotab.MyAdmin.MyAdminApi.ObjectModel;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly.Wrap;

namespace MyGeotabAPIAdapter.MyAdminAPI
{
    /// <summary>
    /// A helper class to assist in working with the MyAdmin API.
    /// </summary>
    public class MyAdminAPIHelper : IMyAdminAPIHelper
    {
        public const int DefaultTimeoutSeconds = 30;
        public const int MinTimeoutSeconds = 30;

        /// <summary>
        /// The time, in seconds, a bulk provisioning request is given before the time it is given for each device (see <see cref="GetBulkProvisioningTimeoutSeconds(int, int)"/>).
        /// </summary>
        public const int BulkProvisioningBaseTimeoutSeconds = 30;

        /// <summary>
        /// The time, in seconds, a bulk provisioning request is given for each device it asks for (see <see cref="GetBulkProvisioningTimeoutSeconds(int, int)"/>).
        /// </summary>
        public const int BulkProvisioningTimeoutSecondsPerDevice = 1;

        /// <summary>
        /// The longest time, in seconds, a bulk provisioning request is given for its devices (see <see cref="GetBulkProvisioningTimeoutSeconds(int, int)"/>).
        /// </summary>
        public const int BulkProvisioningMaxTimeoutSeconds = 1200;

        // How much longer than the request's own timeout a bulk provisioning batch's MyAdmin client waits, so that the
        // request's timeout, not the client's, ends a request.
        const int BulkProvisioningInvokerTimeoutMarginSeconds = 60;

        // How much longer than the request's own timeout a GetDeviceDatabaseNames request's MyAdmin client waits, so that the
        // request's timeout, not the client's, ends a request.
        internal const int DeviceDatabaseNamesInvokerTimeoutMarginSeconds = 60;

        /// <summary>
        /// Creates the MyAdmin API client of a GetDeviceDatabaseNames call from the endpoint and the client's timeout, in milliseconds. The call disposes it. Tests replace it to see the timeout the client is given.
        /// </summary>
        internal Func<string, int, MyAdminInvoker> CreateDeviceDatabaseNamesInvoker { get; set; } = (endpoint, timeoutMilliseconds) => new MyAdminInvoker(endpoint, timeoutMilliseconds);

        // Polly-related items:
        AsyncPolicyWrap? asyncMyAdminAPICallTimeoutAndRetryPolicyWrap;
        AsyncPolicyWrap? asyncMyAdminAPICallWithReauthPolicyWrap;
        AsyncPolicyWrap? asyncMyAdminAPIProvisioningPolicyWrap;

        readonly IMyAdminExceptionHelper exceptionHelper;
        readonly IMyAdminAPIRateLimiter rateLimiter;
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        // MyAdmin API client
        string myAdminAPIEndpoint = string.Empty;
        string myAdminAPIUsername = string.Empty;
        string myAdminAPIPassword = string.Empty;
        MyAdminInvoker? myAdminApi;
        Guid? myAdminAPIKey;
        Guid? myAdminSessionId;

        // Lock object for thread-safe re-authentication
        readonly SemaphoreSlim reauthenticationLock = new(1, 1);

        // Keeps track of the current session generation for re-authentication so that only one re-authentication occurs when multiple threads detect session expiry.
        long myAdminSessionGeneration = 0;

        // The last login that gave up, or null once a login has succeeded since. While it is set, every call fails at once
        // with a MyAdminLoginFailedException, and only a direct login (the Orchestrator's) may try again: see
        // AuthenticateMyAdminAPIAsync and EnsureCredentials. Volatile, because the services read it on their own threads.
        volatile LoginFailureInfo? loginFailure;

        // Whether a login has ever succeeded. After one has, a helper without a usable session has lost its login, which is a
        // MyAdminLoginFailedException (the services wait for the Orchestrator's next login), not the
        // InvalidOperationException of a helper that was never logged in, which the services treat as fatal.
        volatile bool hasLoggedIn;

        /// <inheritdoc/>
        public bool MyAdminAPIIsAuthenticated { get; private set; }

        /// <inheritdoc/>
        public LoginFailureInfo? LoginFailure => loginFailure;

        /// <summary>
        /// Initializes a new instance of the <see cref="MyAdminAPIHelper"/> class.
        /// </summary>
        /// <param name="exceptionHelper">The <see cref="IMyAdminExceptionHelper"/> to use for exception handling.</param>
        /// <param name="rateLimiter">The <see cref="IMyAdminAPIRateLimiter"/> to use for rate limiting. If null, a default rate limiter is created.</param>
        public MyAdminAPIHelper(IMyAdminExceptionHelper exceptionHelper, IMyAdminAPIRateLimiter? rateLimiter = null)
        {
            this.exceptionHelper = exceptionHelper;
            this.rateLimiter = rateLimiter ?? new MyAdminAPIRateLimiter();
        }

        /// <inheritdoc/>
        public async Task AuthenticateMyAdminAPIAsync(string myAdminApiEndpoint, string username, string password, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default)
        {
            // A caller of the public method is the Orchestrator (or a tool), whose login is the one that may try again after
            // a login has given up.
            cancellationToken.ThrowIfCancellationRequested();

            // Taken, as the re-authentication of a data call takes it, so that two logins never run at once. The login state
            // is several fields: a login that succeeds and one that gives up, interleaved, could leave the helper with no
            // session and no recorded failure.
            await reauthenticationLock.WaitAsync(cancellationToken);
            try
            {
                await AuthenticateMyAdminAPIAsync(myAdminApiEndpoint, username, password, requestTimeoutSeconds, isDirectLogin: true, cancellationToken);

                // A data call that was waiting for the lock to log in again finds that this login has done so.
                Interlocked.Increment(ref myAdminSessionGeneration);
            }
            finally
            {
                reauthenticationLock.Release();
            }
        }

        /// <summary>
        /// Authenticates with the MyAdmin API.
        /// </summary>
        /// <param name="myAdminApiEndpoint">The MyAdmin API endpoint.</param>
        /// <param name="username">The MyAdmin username.</param>
        /// <param name="password">The MyAdmin password.</param>
        /// <param name="requestTimeoutSeconds">The timeout, in seconds, for API requests.</param>
        /// <param name="isDirectLogin"><c>false</c> for a re-login started by a data call's session expiry (see <see cref="ReauthenticateAsync"/>). Such a login is refused while <see cref="LoginFailure"/> is set, so that only the Orchestrator logs in again after a login has given up, at the pace of its back-off: logging in again and again with a password MyAdmin has rejected risks locking the account.</param>
        /// <param name="cancellationToken">Ends the authentication, including its retries and the waits between them.</param>
        async Task AuthenticateMyAdminAPIAsync(string myAdminApiEndpoint, string username, string password, int requestTimeoutSeconds, bool isDirectLogin, CancellationToken cancellationToken)
        {
            const string MethodName = "Authenticate";

            // A caller that has already been cancelled (the adapter is stopping) gets its cancellation before any attempt.
            cancellationToken.ThrowIfCancellationRequested();

            // Refused here, not only in ReauthenticateAsync, so that every non-direct path is covered. A refusal is not a new
            // failure: it neither counts nor resets anything.
            var lastLoginFailure = loginFailure;
            if (!isDirectLogin && lastLoginFailure != null)
            {
                throw new MyAdminLoginFailedException(lastLoginFailure.Cause);
            }

            logger.Info($"Authenticating MyAdmin API (URL: '{myAdminApiEndpoint}', username: '{username}').");

            // The client and session of the last successful login, if any, are kept while this login is retried or if it is
            // cancelled, replaced when it succeeds, and the session is cleared only if it gives up (see the general catch
            // below). The helper is shared by the MyAdmin-dependent services, and this login may be retried for as long as an
            // outage lasts: the other callers go on using the last good session meanwhile, rather than finding the helper
            // unauthenticated.

            // Store connection parameters for re-authentication.
            myAdminAPIEndpoint = myAdminApiEndpoint;
            myAdminAPIUsername = username;
            myAdminAPIPassword = password;

            ValidateTimeoutSeconds(requestTimeoutSeconds);
            SetAsyncPolicyWrapForMyAdminAPICalls();

            try
            {
                var pollyContext = MyAdminAPIResilienceHelper.CreateContextForMyAdminAPICall(MethodName, requestTimeoutSeconds, cancellationToken);

                // The caller's token reaches the retry policy, which stops retrying and ends its wait between attempts
                // when it is cancelled, and the request itself, alongside the request's own timeout. The Polly context
                // carries it too, so that the retry policies log nothing once the caller has cancelled the login.
                await asyncMyAdminAPICallTimeoutAndRetryPolicyWrap.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MethodName, cancellationToken);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(requestTimeoutSeconds));

                    // Create a MyAdmin API client and authenticate with it. It replaces the current client only if the login
                    // succeeds; until then, other callers keep using the current one.
                    var invoker = new MyAdminInvoker(myAdminAPIEndpoint);
                    Dictionary<string, object> parameters = new Dictionary<string, object> { { "username", myAdminAPIUsername }, { "password", myAdminAPIPassword } };
                    ApiUser apiUser = await invoker.InvokeAsync<ApiUser>("Authenticate", parameters, cts.Token);

                    if (apiUser != null)
                    {
                        myAdminApi = invoker;
                        myAdminAPIKey = apiUser.UserId;
                        myAdminSessionId = apiUser.SessionId;
                        MyAdminAPIIsAuthenticated = true;
                        hasLoggedIn = true;

                        // Any successful login ends the login-failed state. In practice that is the Orchestrator's, as the
                        // others are refused while it lasts. Cleared after the session is in place, so that a caller that
                        // finds it cleared also finds the session.
                        loginFailure = null;
                        logger.Info($"MyAdmin API authentication successful. User: '{myAdminAPIUsername}'.");
                    }
                    else
                    {
                        throw new MyAdminConnectionException("MyAdmin API authentication returned an invalid or null result.");
                    }
                }, pollyContext, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller, not a loss of connectivity: let the cancellation through as it is. The last good
                // session is kept, as other callers may still be using it.
                throw;
            }
            catch (Exception exception)
            {
                // The login has given up: its retry policy does not retry this failure. Whatever the cause, the helper is
                // now in the login-failed state: the failure is recorded, for the back-off of the next login to be measured
                // from, and every call fails at once with a MyAdminLoginFailedException until a direct login succeeds. A
                // connectivity loss is retried inside the login, so it can't normally end up here; if it does, it counts as
                // any other failure.
                var cause = ClassifyLoginFailure(exception);
                var previousLoginFailure = loginFailure;

                // Recorded BEFORE the session is cleared, so that a call that finds no session also finds the failure and
                // throws a MyAdminLoginFailedException rather than an InvalidOperationException, which records a device as
                // failed or ends the adapter's process.
                loginFailure = new LoginFailureInfo(cause, (previousLoginFailure?.ConsecutiveFailures ?? 0) + 1, DateTime.UtcNow);

                // Only now is the authentication reset, so that the next data call fails at once instead of trying the last
                // session.
                myAdminAPIKey = null;
                myAdminSessionId = null;
                MyAdminAPIIsAuthenticated = false;

                throw new MyAdminLoginFailedException(cause, exception);
            }
        }

        /// <summary>
        /// Classifies the failure that made a login give up. MyAdmin's answer to credentials it rejects is recognised by the
        /// markers the login's retry policy already treats as not worth retrying: a UserAuthenticationException, a
        /// SecurityException, or an Unauthorized or Forbidden status, by name or number. Anything else (a MyAdminException, a
        /// session expiry answering the login, a rate limit or a bad request) counts as <see cref="LoginFailureCause.Other"/>.
        /// </summary>
        /// <param name="exception">The failure.</param>
        /// <returns>The cause to record.</returns>
        static LoginFailureCause ClassifyLoginFailure(Exception exception)
        {
            if (exception is System.Security.SecurityException)
            {
                return LoginFailureCause.CredentialsRejected;
            }

            var message = exception.Message;
            if (message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_UserAuthenticationException)
                || message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_SecurityException)
                || message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_Unauthorized, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_Forbidden, StringComparison.OrdinalIgnoreCase)
                || message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_StatusCode401)
                || message.Contains(MyAdminAPIResilienceHelper.MyAdminNonRetryableMessage_StatusCode403))
            {
                return LoginFailureCause.CredentialsRejected;
            }
            return LoginFailureCause.Other;
        }

        /// <summary>
        /// Checks that the helper has a usable login before a MyAdmin API call, and on each attempt within one, and returns
        /// what the request needs. Each attempt reads them through this method, right before building its request, so that a
        /// login giving up during the call's retries stops the call rather than letting it send a request without a session.
        /// </summary>
        /// <param name="isWithinAttempt"><c>true</c> when called inside an attempt, once the call has passed its entry check.</param>
        /// <returns>The MyAdmin client, API key and session id to use.</returns>
        /// <exception cref="MyAdminLoginFailedException">The last login gave up; or a login has succeeded, but the session is no longer usable. The policies don't retry it.</exception>
        /// <exception cref="InvalidOperationException">At entry, the helper has never had a usable login: <see cref="AuthenticateMyAdminAPIAsync(string, string, string, int, CancellationToken)"/> has not been called, or has not yet succeeded.</exception>
        (MyAdminInvoker Invoker, Guid ApiKey, Guid SessionId) EnsureCredentials(bool isWithinAttempt = false)
        {
            ThrowIfLoginFailed();

            var invoker = myAdminApi;
            var apiKey = myAdminAPIKey;
            var sessionId = myAdminSessionId;
            if (MyAdminAPIIsAuthenticated && invoker != null && apiKey != null && sessionId != null)
            {
                return (invoker, apiKey.Value, sessionId.Value);
            }

            // A login that gives up records its failure before it clears the session, so a failure recorded since the first
            // check is found here.
            ThrowIfLoginFailed();

            // Once a login has succeeded (always so within an attempt: the call got past its entry check), a session that is
            // no longer usable means the login has been lost. That is not retried, and the services wait for the next login
            // rather than treating it as fatal.
            if (isWithinAttempt || hasLoggedIn)
            {
                throw new MyAdminLoginFailedException(LoginFailureCause.Other);
            }
            throw new InvalidOperationException($"MyAdmin API is not authenticated. Authenticate using the {nameof(AuthenticateMyAdminAPIAsync)} method first.");
        }

        /// <summary>
        /// Throws a <see cref="MyAdminLoginFailedException"/> if the last login gave up.
        /// </summary>
        void ThrowIfLoginFailed()
        {
            var lastLoginFailure = loginFailure;
            if (lastLoginFailure != null)
            {
                throw new MyAdminLoginFailedException(lastLoginFailure.Cause);
            }
        }

        /// <inheritdoc/>
        public async Task<GetDeviceDatabaseNamesResult> GetDeviceDatabaseNamesAsync(IList<string> serialNumbers, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default)
        {
            const string MYAMethodName = "GetDeviceDatabaseNamesAsync";

            ArgumentNullException.ThrowIfNull(serialNumbers);

            // Return early if no serial numbers were provided.
            if (serialNumbers.Count == 0)
            {
                return new GetDeviceDatabaseNamesResult
                {
                    ApiDeviceDatabaseOwnerShareds = []
                };
            }

            logger.Debug($"Getting database names for {serialNumbers.Count} device(s).");

            // A caller that has already been cancelled gets its cancellation, not the exception of a helper without a usable
            // login: an InvalidOperationException before its first login succeeds, or a MyAdminLoginFailedException after a
            // login gave up.
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCredentials();
            ValidateTimeoutSeconds(requestTimeoutSeconds);
            SetAsyncPolicyWrapForMyAdminAPICallsWithReauthentication();

            GetDeviceDatabaseNamesResult? result = null;

            // The retry policy observes both tokens, so that a request cancelled on its own ends the call instead of
            // being retried.
            using var pollyCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestCancellationToken);

            // A client of the call's own, whose timeout is longer than the request's, so that the shared client's fixed
            // 5-minute timeout doesn't cut the request short: a lookup of many devices may need longer, and is given the whole
            // of the request's timeout. Each request carries the session, so the client needs no login.
            using var deviceDatabaseNamesMyAdminApi = CreateDeviceDatabaseNamesInvoker(myAdminAPIEndpoint, (requestTimeoutSeconds + DeviceDatabaseNamesInvokerTimeoutMarginSeconds) * 1000);

            try
            {
                var pollyContext = MyAdminAPIResilienceHelper.CreateContextForMyAdminAPICall(MYAMethodName, requestTimeoutSeconds, cancellationToken);

                // The caller's cancellationToken ends the retry policy's waits, any further attempt, the rate limiter's wait
                // and a re-authentication; the request itself takes only the requestCancellationToken, alongside the
                // request's own timeout, so that a request already on the wire can be let finish.
                await asyncMyAdminAPICallWithReauthPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MYAMethodName, cancellationToken);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(requestTimeoutSeconds));

                    // Read on each attempt, right before the request is built: a login may have given up during an earlier
                    // attempt's retry wait (see EnsureCredentials). The call's own client makes the request.
                    var (_, apiKey, sessionId) = EnsureCredentials(isWithinAttempt: true);

                    // Build parameters for GetDeviceDatabaseNamesAsync method.
                    Dictionary<string, object> parameters = new()
                    {
                        { "apiKey", apiKey },
                        { "sessionId", sessionId },
                        { "serialNumbers", serialNumbers }
                    };

                    var apiResult = await deviceDatabaseNamesMyAdminApi.InvokeAsync<ApiDeviceDatabaseOwnerShared[]>(MYAMethodName, parameters, cts.Token);

                    result = new GetDeviceDatabaseNamesResult
                    {
                        ApiDeviceDatabaseOwnerShareds = apiResult
                    };

                    logger.Debug($"Successfully retrieved database info for {result.ApiDeviceDatabaseOwnerShareds?.Length ?? 0} device(s).");
                }, pollyContext, pollyCancellationTokenSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || requestCancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller (the adapter is stopping): neither a loss of connectivity nor a failed call.
                throw;
            }
            catch (Exception exception)
            {
                // A MyAdminConnectionException - in practice a MyAdminLoginFailedException, when the re-login this call
                // started gave up or the helper has no usable login - is let through as it is, rather than returned as a
                // failure.
                if (exception is MyAdminConnectionException)
                {
                    throw;
                }

                if (exceptionHelper.ExceptionIsRelatedToMyAdminConnectivityLoss(exception))
                {
                    throw new MyAdminConnectionException("An exception occurred while attempting to get device database names.", exception);
                }

                // Return a failure result for other errors.
                result = new GetDeviceDatabaseNamesResult
                {
                    ApiDeviceDatabaseOwnerShareds = null,
                    ErrorMessage = exception.Message,
                    ErrorSource = ErrorSource.Middleware
                };

                logger.Error($"MyAdmin API {MYAMethodName} failed: {exception.Message}");
            }

            return result ?? throw new InvalidOperationException($"{MYAMethodName} failed to return a result.");
        }

        /// <inheritdoc/>
        public MyAdminAPIRateLimiterStatistics GetRateLimiterStatistics()
        {
            return rateLimiter.GetStatistics();
        }

        /// <inheritdoc/>
        public MyAdminAPIRateLimiterMethodStatistics GetRateLimiterStatistics(string methodName)
        {
            return rateLimiter.GetStatistics(methodName);
        }

        /// <summary>
        /// Re-authenticates with the MyAdmin API using stored credentials (myAdminAPIEndpoint, myAdminAPIUsername, myAdminAPIPassword). This method is thread-safe and will only allow one re-authentication at a time.
        /// </summary>
        /// <param name="cancellationToken">Ends the wait for another thread's re-authentication and the login, including its retries; used when the adapter stops.</param>
        async Task ReauthenticateAsync(CancellationToken cancellationToken)
        {
            // Capture the current MyAdmin session generation before waiting for the lock.
            long generationAtEntry = Interlocked.Read(ref myAdminSessionGeneration);

            // After a login has given up, only the Orchestrator logs in again, at the pace of its back-off. A call whose
            // session expires meanwhile, for a request it sent before the failure, gets this instead of a login of its own.
            ThrowIfLoginFailed();

            await reauthenticationLock.WaitAsync(cancellationToken);
            try
            {
                // Checked again: the login another caller ran while this one waited for the lock may have given up.
                ThrowIfLoginFailed();

                // If the MyAdmin session generation has changed since we started waiting, another thread already re-authenticated.
                if (Interlocked.Read(ref myAdminSessionGeneration) != generationAtEntry)
                {
                    logger.Debug("Re-authentication skipped - another thread already re-authenticated.");
                    return;
                }

                // Check if stored credentials are available.
                if (string.IsNullOrEmpty(myAdminAPIEndpoint) || string.IsNullOrEmpty(myAdminAPIUsername) || string.IsNullOrEmpty(myAdminAPIPassword))
                {
                    throw new InvalidOperationException("Cannot re-authenticate: credentials or API endpoint not available. Call AuthenticateMyAdminAPIAsync first.");
                }

                logger.Info("Re-authenticating with MyAdmin API due to session expiry.");
                await AuthenticateMyAdminAPIAsync(myAdminAPIEndpoint, myAdminAPIUsername, myAdminAPIPassword, DefaultTimeoutSeconds, isDirectLogin: false, cancellationToken);

                // Increment generation to signal that a new session was established.
                Interlocked.Increment(ref myAdminSessionGeneration);
            }
            finally
            {
                reauthenticationLock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<IList<ProvisionDeviceResult>> ProvisionDevicesBulkAsync(int productId, int quantity, string? erpNo = null, int? hardwareId = null, string? promoCode = null, string? subPlan = null, int requestTimeoutSeconds = DefaultTimeoutSeconds)
        {
            const string MYAMethodName = "ProvisionDevicesBulk";
            const int MaxQuantityPerCall = 1000;

            if (quantity < 1)
                throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be at least 1.");

            logger.Debug($"Bulk provisioning {quantity} device(s) with ProductId '{productId}'.");

            EnsureCredentials();
            ValidateTimeoutSeconds(requestTimeoutSeconds);
            SetAsyncPolicyWrapForMyAdminProvisioningCalls();

            var allResults = new List<ProvisionDeviceResult>();
            var remainingQuantity = quantity;

            while (remainingQuantity > 0)
            {
                var batchQuantity = Math.Min(remainingQuantity, MaxQuantityPerCall);
                var timeoutSeconds = GetBulkProvisioningTimeoutSeconds(requestTimeoutSeconds, batchQuantity);
                var requestStartedUtc = DateTime.UtcNow;

                // MyAdmin carries a batch through to the end whether or not this call is still waiting for the answer, and
                // the batch's serial numbers are only in that answer. So the batch is never sent again once it may have
                // reached MyAdmin: the policy retries only a request MyAdmin provably rejected before processing it.
                try
                {
                    var pollyContext = MyAdminAPIResilienceHelper.CreateContextWithMethodName(MYAMethodName);

                    ProvisionResult[]? batchProvisionResults = null;

                    // A client of the batch's own, whose timeout is longer than the request's, so that the shared client's
                    // fixed timeout doesn't cut the request short. Each call carries the session, so it needs no login.
                    using var batchMyAdminApi = new MyAdminInvoker(myAdminAPIEndpoint, (timeoutSeconds + BulkProvisioningInvokerTimeoutMarginSeconds) * 1000);

                    await asyncMyAdminAPIProvisioningPolicyWrap!.ExecuteAsync(async ctx =>
                    {
                        await rateLimiter.WaitForPermitAsync(MYAMethodName);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

                        // Read on each attempt, as in GetDeviceDatabaseNamesAsync. The batch's own client makes the request.
                        var (_, apiKey, sessionId) = EnsureCredentials(isWithinAttempt: true);

                        Dictionary<string, object> parameters = new()
                        {
                            { "apiKey", apiKey },
                            { "sessionId", sessionId },
                            { "productId", productId },
                            { "quantity", batchQuantity }
                        };

                        if (!string.IsNullOrEmpty(erpNo))
                            parameters.Add("erpNo", erpNo);
                        if (hardwareId.HasValue)
                            parameters.Add("hardwareId", hardwareId.Value);
                        if (!string.IsNullOrEmpty(promoCode))
                            parameters.Add("promoCode", promoCode);
                        if (!string.IsNullOrEmpty(subPlan))
                            parameters.Add("subPlan", subPlan);

                        logger.Info($"Waiting up to {timeoutSeconds} s for MyAdmin to provision {batchQuantity} device(s) with ProductId '{productId}'; stopping now can leave devices provisioned but unrecorded.");
                        try
                        {
                            batchProvisionResults = await batchMyAdminApi.InvokeAsync<ProvisionResult[]>(MYAMethodName, parameters, cts.Token);
                        }
                        catch (OperationCanceledException exception) when (cts.IsCancellationRequested)
                        {
                            throw new TimeoutException($"MyAdmin did not answer {MYAMethodName} within {timeoutSeconds} seconds.", exception);
                        }
                    }, pollyContext);

                    if (batchProvisionResults != null)
                    {
                        foreach (var pr in batchProvisionResults)
                        {
                            allResults.Add(new ProvisionDeviceResult
                            {
                                IsSuccess = pr.IsSuccess,
                                GeotabSerialNumber = pr?.SerialNo ?? string.Empty,
                                ErrorMessage = pr?.Error ?? string.Empty,
                                ErrorSource = pr!.IsSuccess ? ErrorSource.None : ErrorSource.MyAdminAPI
                            });
                        }
                        var successCount = batchProvisionResults.Count(r => r.IsSuccess);
                        logger.Info($"Bulk provisioning batch: {successCount}/{batchQuantity} succeeded.");
                    }
                }
                catch (Exception exception) when (exception is MyAdminReauthenticationFailedException or MyAdminLoginFailedException)
                {
                    // MyAdmin answered that the session had expired, which it checks before processing a request, and the
                    // login to renew it failed; or a login had given up before the batch was sent: nothing was provisioned.
                    // This catch comes before the one for MyAdmin's answers, because a MyAdminLoginFailedException's inner
                    // failure may hold MyAdmin's answer to the login, which is not an answer to the batch.
                    if (allResults.Count == 0)
                    {
                        // A MyAdminLoginFailedException goes through as it is, so that the caller can tell it apart.
                        if (exception is MyAdminLoginFailedException)
                        {
                            throw;
                        }
                        throw new MyAdminConnectionException($"An exception occurred during bulk provisioning (batch of {batchQuantity}): {exception.Message}", exception);
                    }

                    // Earlier batches were answered: return their results, whose serial numbers must not be dropped, with a
                    // failure for each device of this batch and of the rest of the quantity, none of which was sent.
                    var failedLogin = exception is MyAdminLoginFailedException ? "the MyAdmin login" : "the login to renew the expired MyAdmin session";
                    var failureMessage = $"{char.ToUpperInvariant(failedLogin[0])}{failedLogin[1..]} failed, so the request for this device was not sent and nothing was provisioned for it: {exception.Message}";
                    for (int i = 0; i < remainingQuantity; i++)
                    {
                        allResults.Add(new ProvisionDeviceResult
                        {
                            IsSuccess = false,
                            GeotabSerialNumber = string.Empty,
                            ErrorMessage = failureMessage,
                            ErrorSource = ErrorSource.Middleware
                        });
                    }
                    logger.Error($"MyAdmin API {MYAMethodName}: {failedLogin} failed before a batch of {batchQuantity} device(s) was sent, so nothing was sent for the remaining {remainingQuantity} device(s): {exception.Message}. The results of the earlier batches are returned. Total: {allResults.Count(r => r.IsSuccess)}/{quantity} succeeded.");
                    return allResults;
                }
                catch (Exception exception) when (MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception))
                {
                    for (int i = 0; i < batchQuantity; i++)
                    {
                        allResults.Add(new ProvisionDeviceResult
                        {
                            IsSuccess = false,
                            GeotabSerialNumber = string.Empty,
                            ErrorMessage = exception.Message,
                            ErrorSource = ErrorSource.Middleware
                        });
                    }
                    logger.Error($"MyAdmin API {MYAMethodName} failed for batch of {batchQuantity}: {exception.Message}. Unless MyAdmin rejected the request outright, the error may have come after it provisioned some of the batch, whose serial numbers it does not return.");
                }
                catch (Exception exception)
                {
                    // No answer from MyAdmin, after the request may have reached it: MyAdmin may have provisioned some or all
                    // of the batch.
                    var requestEndedUtc = DateTime.UtcNow;
                    var account = string.IsNullOrEmpty(erpNo) ? "no ErpNo given" : $"ErpNo '{erpNo}'";
                    var message = $"The outcome of MyAdmin {MYAMethodName} for a batch of {batchQuantity} device(s) with ProductId '{productId}' ({account}), requested at {requestStartedUtc:yyyy-MM-dd HH:mm:ss} UTC, is unknown: {exception.Message} MyAdmin may have provisioned, and billed, some or all of them, possibly after {requestEndedUtc:yyyy-MM-dd HH:mm:ss} UTC, without returning their serial numbers. The request is not sent again.";
                    logger.Error(message);
                    throw new MyAdminProvisioningOutcomeUnknownException(message, productId, erpNo, batchQuantity, requestStartedUtc, requestEndedUtc, exception.Message, allResults.ToList(), exception);
                }

                remainingQuantity -= batchQuantity;
            }

            logger.Info($"Bulk provisioning complete. Total: {allResults.Count(r => r.IsSuccess)}/{quantity} succeeded.");
            return allResults;
        }

        /// <inheritdoc/>
        public async Task<ProvisionDeviceResult> ProvisionDeviceToAccountAsync(DbGdaQProvisionDevice dbGdaQProvisionDevice, int requestTimeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancellationToken = default, CancellationToken requestCancellationToken = default, ProvisioningSendHooks? sendHooks = null)
        {
            const string MYAMethodName = "ProvisionDeviceToAccount";

            ArgumentNullException.ThrowIfNull(dbGdaQProvisionDevice);

            logger.Debug($"Provisioning device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}', ProductId '{dbGdaQProvisionDevice.ProductId}'.");

            // As in GetDeviceDatabaseNamesAsync: a caller that has already been cancelled gets its cancellation first.
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCredentials();
            ValidateTimeoutSeconds(requestTimeoutSeconds);
            SetAsyncPolicyWrapForMyAdminProvisioningCalls();

            ProvisionDeviceResult result = null;

            // The retry policy observes both tokens, so that a request cancelled on its own ends the call instead of
            // being retried.
            using var pollyCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestCancellationToken);
            var requestStartedUtc = DateTime.UtcNow;

            // The error message of a device MyAdmin may already have provisioned, and billed: what happened, then what to check
            // in MyAdmin before the device is queued again, which would provision, and bill, a second device. MyAdmin creates
            // the device, with a serial number of its own, before it provisions it, and keeps it whatever fails afterwards.
            string DescribeDeviceMyAdminMayHaveProvisioned(string whatHappened, string? serialNumber)
            {
                var account = string.IsNullOrEmpty(dbGdaQProvisionDevice.ErpNo) ? "its account (no ErpNo given)" : $"account '{dbGdaQProvisionDevice.ErpNo}'";
                var deviceToLookFor = string.IsNullOrEmpty(serialNumber)
                    ? $"a device provisioned to {account} under product {dbGdaQProvisionDevice.ProductId} since {requestStartedUtc:yyyy-MM-dd HH:mm:ss} UTC"
                    : $"the device with serial number '{serialNumber}', provisioned to {account} under product {dbGdaQProvisionDevice.ProductId} since {requestStartedUtc:yyyy-MM-dd HH:mm:ss} UTC,";
                return $"{ProvisionDeviceResult.MayHaveBeenProvisionedPhrase}: {whatHappened} Check MyAdmin for {deviceToLookFor} before queueing ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' again.";
            }

            // As in ProvisionDevicesBulkAsync, the request is never sent again once it may have reached MyAdmin.
            try
            {
                var pollyContext = MyAdminAPIResilienceHelper.CreateContextWithMethodName(MYAMethodName, cancellationToken);

                // The tokens are used as in GetDeviceDatabaseNamesAsync.
                await asyncMyAdminAPIProvisioningPolicyWrap!.ExecuteAsync(async (ctx, _) =>
                {
                    await rateLimiter.WaitForPermitAsync(MYAMethodName, cancellationToken);

                    // Read on each attempt, as in GetDeviceDatabaseNamesAsync.
                    var (invoker, apiKey, sessionId) = EnsureCredentials(isWithinAttempt: true);

                    // Build parameters for ProvisionDeviceToAccount method (mandatory parameters only).
                    Dictionary<string, object> parameters = new()
                    {
                        { "apiKey", apiKey },
                        { "sessionId", sessionId },
                        { "productId", dbGdaQProvisionDevice.ProductId }
                    };

                    // Add optional parameters only if they have values.
                    if (!string.IsNullOrEmpty(dbGdaQProvisionDevice.ErpNo))
                    {
                        parameters.Add("erpNo", dbGdaQProvisionDevice.ErpNo);
                    }

                    if (dbGdaQProvisionDevice.HardwareId.HasValue)
                    {
                        parameters.Add("hardwareId", dbGdaQProvisionDevice.HardwareId.Value);
                    }

                    if (!string.IsNullOrEmpty(dbGdaQProvisionDevice.PromoCode))
                    {
                        parameters.Add("promoCode", dbGdaQProvisionDevice.PromoCode);
                    }

                    if (!string.IsNullOrEmpty(dbGdaQProvisionDevice.SubPlan))
                    {
                        parameters.Add("subPlan", dbGdaQProvisionDevice.SubPlan);
                    }

                    // The caller's step before each attempt that may reach MyAdmin: after the rate limiter's wait and the
                    // credentials, so that it runs immediately before the request, and before the request's own timeout
                    // starts, so that a slow step never shortens the request's time. If it fails, nothing is sent: its
                    // failure comes out of the call wrapped, which neither policy retries and which the catches below let
                    // through as it is. The caller's cancellation comes out as it is.
                    if (sendHooks != null)
                    {
                        try
                        {
                            await sendHooks.BeforeSendAsync(cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            throw new MyAdminProvisioningRequestNotSentException(dbGdaQProvisionDevice.ThirdPartyId, exception);
                        }
                    }

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(requestTimeoutSeconds));

                    ProvisionResult provisionResult;
                    try
                    {
                        provisionResult = await invoker.InvokeAsync<ProvisionResult>(MYAMethodName, parameters, cts.Token);
                    }
                    catch (OperationCanceledException exception) when (cts.IsCancellationRequested && !requestCancellationToken.IsCancellationRequested)
                    {
                        // The request's own timeout, not the caller: during a stop too, it must not be taken for the
                        // caller's cancellation.
                        throw new TimeoutException($"MyAdmin did not answer {MYAMethodName} within {requestTimeoutSeconds} seconds.", exception);
                    }
                    catch (Exception exception) when (sendHooks != null
                        && (MyAdminAPIResilienceHelper.IsMyAdminProvisioningRequestRejectedBeforeProcessing(exception) || MyAdminAPIResilienceHelper.IsMyAdminJsonRpcSessionExpiry(exception)))
                    {
                        // MyAdmin provably did not process this attempt: an HTTP 429, a connection that could not be made, or
                        // its answer that the session has expired, which it checks first. The caller is told before the
                        // policies retry it, or end the call, exactly as they would without the hook.
                        await RunAfterRejectedBeforeProcessingHookAsync(sendHooks, dbGdaQProvisionDevice.ThirdPartyId);
                        throw;
                    }

                    if (provisionResult.IsSuccess)
                    {
                        result = new ProvisionDeviceResult
                        {
                            IsSuccess = true,
                            GeotabSerialNumber = provisionResult.SerialNo ?? string.Empty,
                            ErrorMessage = provisionResult.Error ?? string.Empty,
                            ErrorSource = ErrorSource.None
                        };
                        logger.Debug($"Device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' provisioned successfully. SerialNumber: '{result.GeotabSerialNumber}'.");
                    }
                    else
                    {
                        // MyAdmin returns a failed result only once it has created the device, when its gateway reports that
                        // provisioning it failed; every earlier failure it answers with an error. The device, and its serial
                        // number, which the result carries, stay in MyAdmin.
                        var serialNumber = provisionResult.SerialNo ?? string.Empty;
                        result = new ProvisionDeviceResult
                        {
                            IsSuccess = false,
                            GeotabSerialNumber = serialNumber,
                            ErrorMessage = DescribeDeviceMyAdminMayHaveProvisioned($"MyAdmin answered that provisioning it failed, after it had created the device: {provisionResult.Error}", serialNumber),
                            ErrorSource = ErrorSource.MyAdminAPI,
                            MayHaveBeenProvisioned = true
                        };
                        logger.Error($"MyAdmin API {MYAMethodName} for the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' returned a failed result, and is not sent again. {result.ErrorMessage}");
                    }
                }, pollyContext, pollyCancellationTokenSource.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || requestCancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller (the adapter is stopping): neither a loss of connectivity nor a failed provisioning.
                // Let the cancellation through as it is, so that the caller keeps the device queued rather than recording it
                // as failed.
                throw;
            }
            catch (MyAdminProvisioningRequestNotSentException)
            {
                // The caller's step before an attempt failed, so that attempt was not sent, and every earlier one was
                // rejected by MyAdmin before processing it: the device was not provisioned. Let it through as it is: it
                // must never become a result that may have been provisioned, which would fail an unsent device, nor a
                // plain failure result, which would record the device as failed.
                throw;
            }
            catch (MyAdminLoginFailedException)
            {
                // The re-login this call started gave up, or the helper has no usable login: the request was not sent, or
                // MyAdmin answered that the session had expired, which it checks before processing a request. That says
                // nothing about the device. Let it through as it is, so that the caller keeps the device queued, rather than
                // returning a failure, which records it as failed. It must come before the catch for MyAdmin's answers: its
                // inner failure may hold MyAdmin's answer to the login, which is not an answer to this request.
                throw;
            }
            catch (MyAdminReauthenticationFailedException exception)
            {
                // MyAdmin answered that the session had expired, which it checks before processing a request, and the login
                // to renew it failed: the device was not provisioned.
                throw new MyAdminConnectionException($"An exception occurred while attempting to provision device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}': {exception.Message}", exception);
            }
            catch (Exception exception) when (MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception) && MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(exception.Message))
            {
                // MyAdmin's verdict on the request: a failure result. MyAdmin gives each verdict before it creates the device,
                // except its verdict on the promo code, which it gives while setting up billing for the device it has created,
                // and keeps: that failure says so. It is still MyAdmin's verdict on the device.
                result = new ProvisionDeviceResult
                {
                    IsSuccess = false,
                    GeotabSerialNumber = string.Empty,
                    ErrorMessage = MyAdminAPIResilienceHelper.IsMyAdminPromoCodeVerdict(exception.Message)
                        ? DescribeDeviceMyAdminMayHaveProvisioned($"MyAdmin rejected the promo code after it had created the device: {exception.Message}", null)
                        : exception.Message,
                    ErrorSource = ErrorSource.Middleware
                };

                logger.Error($"MyAdmin API ProvisionDeviceToAccount failed: {result.ErrorMessage}");
            }
            catch (Exception exception) when (MyAdminAPIResilienceHelper.IsMyAdminJsonRpcAnswer(exception))
            {
                // MyAdmin answered with an error that isn't its verdict on the request: something behind it failed (its
                // gateway, the OEM registry, billing, its database), which it reports this way after it has created the
                // device as well as before. MyAdmin may have provisioned the device.
                result = new ProvisionDeviceResult
                {
                    IsSuccess = false,
                    GeotabSerialNumber = string.Empty,
                    ErrorMessage = DescribeDeviceMyAdminMayHaveProvisioned($"MyAdmin answered with an error that isn't its verdict on the request, and may have come after it created the device: {exception.Message}", null),
                    ErrorSource = ErrorSource.Middleware,
                    MayHaveBeenProvisioned = true
                };

                logger.Error($"MyAdmin API ProvisionDeviceToAccount for the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' failed with an error from MyAdmin that isn't its verdict on the request, and is not sent again. {result.ErrorMessage}");
            }
            catch (Exception exception)
            {
                // No answer from MyAdmin, after the request may have reached it: MyAdmin may have provisioned the device.
                result = new ProvisionDeviceResult
                {
                    IsSuccess = false,
                    GeotabSerialNumber = string.Empty,
                    ErrorMessage = DescribeDeviceMyAdminMayHaveProvisioned(exception.Message, null),
                    ErrorSource = ErrorSource.Middleware,
                    MayHaveBeenProvisioned = true
                };

                logger.Error($"MyAdmin API ProvisionDeviceToAccount for the device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}' ended without an answer from MyAdmin, and is not sent again. {result.ErrorMessage}");
            }

            return result ?? throw new InvalidOperationException($"{MYAMethodName} failed to return a result for device with ThirdPartyId '{dbGdaQProvisionDevice.ThirdPartyId}'.");
        }

        /// <summary>
        /// Runs <see cref="ProvisioningSendHooks.AfterRejectedBeforeProcessingAsync"/> after MyAdmin rejected a provisioning attempt before processing it. Its failure is logged at Warn and dropped, so that it never changes how the attempt's own failure is classified or retried.
        /// </summary>
        async Task RunAfterRejectedBeforeProcessingHookAsync(ProvisioningSendHooks sendHooks, string thirdPartyId)
        {
            try
            {
                await sendHooks.AfterRejectedBeforeProcessingAsync();
            }
            catch (Exception exception)
            {
                logger.Warn($"MyAdmin rejected the provisioning request for the device with ThirdPartyId '{thirdPartyId}' before processing it, and the step that follows such a rejection failed: {exception.Message} The request is handled as it would be without that step.");
            }
        }

        /// <summary>
        /// Sets the async policy wrap for MyAdmin API calls (without re-authentication).
        /// Used for the initial authentication call. The policies do not limit the duration of an attempt: each attempt is bounded by the call's own timeout, which the call passes to the policies, for logging, in the Polly context created by <see cref="MyAdminAPIResilienceHelper.CreateContextForMyAdminAPICall(string, int, CancellationToken)"/>.
        /// </summary>
        void SetAsyncPolicyWrapForMyAdminAPICalls()
        {
            asyncMyAdminAPICallTimeoutAndRetryPolicyWrap ??= MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICalls<Exception>(
                exceptionHelper,
                logger);
        }

        /// <summary>
        /// Sets the async policy wrap for MyAdmin API calls with automatic re-authentication on session expiry.
        /// Used for all API calls after initial authentication. As for <see cref="SetAsyncPolicyWrapForMyAdminAPICalls"/>, each attempt is bounded by the call's own timeout.
        /// </summary>
        void SetAsyncPolicyWrapForMyAdminAPICallsWithReauthentication()
        {
            asyncMyAdminAPICallWithReauthPolicyWrap ??= MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication<Exception>(
                exceptionHelper,
                logger,
                ReauthenticateAsync,
                rateLimiter);
        }

        /// <summary>
        /// Sets the async policy wrap for MyAdmin calls that provision devices: it retries only a request that MyAdmin provably rejected before processing it, and re-authenticates on session expiry.
        /// </summary>
        void SetAsyncPolicyWrapForMyAdminProvisioningCalls()
        {
            asyncMyAdminAPIProvisioningPolicyWrap ??= MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminProvisioningCalls<Exception>(
                exceptionHelper,
                logger,
                ReauthenticateAsync,
                rateLimiter);
        }

        /// <summary>
        /// Returns the timeout, in seconds, for a bulk provisioning request for <paramref name="batchQuantity"/> devices: <see cref="BulkProvisioningBaseTimeoutSeconds"/> plus <see cref="BulkProvisioningTimeoutSecondsPerDevice"/> for each device, at most <see cref="BulkProvisioningMaxTimeoutSeconds"/>, or <paramref name="requestTimeoutSeconds"/> if that is longer.
        /// </summary>
        /// <param name="requestTimeoutSeconds">The caller's request timeout, in seconds.</param>
        /// <param name="batchQuantity">The number of devices the request asks for.</param>
        /// <returns>The timeout, in seconds.</returns>
        public static int GetBulkProvisioningTimeoutSeconds(int requestTimeoutSeconds, int batchQuantity)
        {
            var scaledTimeoutSeconds = Math.Min(BulkProvisioningBaseTimeoutSeconds + BulkProvisioningTimeoutSecondsPerDevice * batchQuantity, BulkProvisioningMaxTimeoutSeconds);
            return Math.Max(requestTimeoutSeconds, scaledTimeoutSeconds);
        }

        /// <summary>
        /// Validates that the timeout value meets the minimum requirement.
        /// </summary>
        /// <param name="timeoutSeconds">The timeout value to validate.</param>
        static void ValidateTimeoutSeconds(int timeoutSeconds)
        {
            if (timeoutSeconds < MinTimeoutSeconds)
            {
                throw new ArgumentException($"The supplied timeout value of {timeoutSeconds} seconds is lower than the minimum allowed timeout value of {MinTimeoutSeconds} seconds.");
            }
        }

        /// <summary>
        /// Test method to verify that the session expiry re-authentication policy works correctly.
        /// Throws a SessionExpiredException to trigger the Polly re-authentication policy.
        /// </summary>
        /// <param name="requestTimeoutSeconds">The timeout in seconds for the request.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        /// <remarks>
        /// This method is intended for testing purposes only. It will:
        /// 1. Throw an exception containing "SessionExpiredException"
        /// 2. Trigger the Polly session expiry policy
        /// 3. Call ReauthenticateAsync
        /// 4. Retry the operation (which will throw again, causing multiple re-auth attempts)
        /// 
        /// To properly test, set a breakpoint in ReauthenticateAsync or watch the logs.
        /// The method will eventually fail after MaxReauthenticationRetries attempts.
        /// </remarks>
        public async Task TestSessionExpiryReauthenticationAsync(int requestTimeoutSeconds = DefaultTimeoutSeconds)
        {
            const string MethodName = "TestSessionExpiry";

            logger.Info("Testing session expiry re-authentication policy...");

            EnsureCredentials();
            ValidateTimeoutSeconds(requestTimeoutSeconds);
            SetAsyncPolicyWrapForMyAdminAPICallsWithReauthentication();

            int attemptCount = 0;
            const int maxTestAttempts = 2; // Allow 1 re-auth, then succeed on retry

            try
            {
                var pollyContext = MyAdminAPIResilienceHelper.CreateContextForMyAdminAPICall(MethodName, requestTimeoutSeconds);

                await asyncMyAdminAPICallWithReauthPolicyWrap.ExecuteAsync(async ctx =>
                {
                    attemptCount++;
                    logger.Debug($"TestSessionExpiryReauthenticationAsync attempt {attemptCount}");

                    if (attemptCount <= maxTestAttempts - 1)
                    {
                        // Simulate session expiry on first attempt(s)
                        throw new Exception($"Simulated {MyAdminAPIResilienceHelper.MyAdminSessionExpiredExceptionMessage} for testing purposes.");
                    }

                    // On subsequent attempts after re-auth, succeed
                    logger.Info($"TestSessionExpiryReauthenticationAsync succeeded after {attemptCount} attempt(s) (re-authentication was triggered).");
                    await Task.CompletedTask;
                }, pollyContext);
            }
            catch (Exception exception)
            {
                logger.Error($"TestSessionExpiryReauthenticationAsync failed: {exception.Message}");
                throw;
            }
        }
    }
}