using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    /// <summary>
    /// Tests covering the DIG API helper's login-failed state. A login that gives up - DIG rejected the credentials, or
    /// answered in a way the login doesn't retry - records the failure in <see cref="DIGAPIHelper.LoginFailure"/>, and from
    /// then on every call throws a <see cref="DIGLoginFailedException"/> without a request: at entry, and on every attempt of
    /// a call already retrying. A re-login that a call would start is refused, so that only a direct login (the
    /// Orchestrator's) logs in again, and its success clears the state. The login-failed exception is retried by no policy.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperLoginFailedTests
    {
        const string Endpoint = "https://dig.test.local";

        // How long a call may take to end. Nothing it waits for takes longer.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the handler is about to see.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        // How long to watch for another attempt. Every retry policy involved waits at least 1 second before its first retry.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        // How long a call that has just been answered 401 is given to reach the re-login's lock. It has no request to make
        // and nothing else to wait for on the way.
        static readonly TimeSpan ReachTheLockWindow = TimeSpan.FromSeconds(1);

        public enum DataCall
        {
            PostRecords,
            GetInvalidRecords,
        }

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>
        /// An authentication result with a long-lived bearer token and an expired refresh token, so that a 401 leads to a
        /// full login rather than a token refresh, and no call refreshes its token ahead of expiry.
        /// </summary>
        static string AuthJson()
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"authenticated\":true," +
                   "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(now.AddHours(-1)) + "\"}}}";
        }

        static DIGAPIHelper CreateHelper(LoginFailedDigHandler handler) =>
            new(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(LoginFailedDigHandler handler)
        {
            var helper = CreateHelper(handler);
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static Task CallAsync(DIGAPIHelper helper, DataCall dataCall, CancellationToken cancellationToken) =>
            dataCall == DataCall.PostRecords
                ? helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: cancellationToken)
                : helper.GetInvalidRecordsAsync(cancellationToken: cancellationToken);

        /// <summary>
        /// Waits for <paramref name="call"/> to end, within <see cref="PromptEndLimit"/>, and returns its exception.
        /// </summary>
        static async Task<Exception> EndOfAsync(Task call) =>
            await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

        static void AssertIsLoginFailed(Exception exception, string what, LoginFailureCause? expectedCause = null)
        {
            Assert.True(exception is DIGLoginFailedException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not a {nameof(DIGLoginFailedException)}.");
            if (expectedCause.HasValue)
            {
                Assert.Equal(expectedCause.Value, ((DIGLoginFailedException)exception).Cause);
            }
        }

        [Theory(Timeout = 30000)]
        [InlineData(LoginFailedDigHandler.Login.Unauthorized)]
        [InlineData(LoginFailedDigHandler.Login.Forbidden)]
        [InlineData(LoginFailedDigHandler.Login.NotAuthenticated)]
        public async Task Login_WhoseCredentialsAreRejected_IsNotRetried_AndRecordsCredentialsRejected(LoginFailedDigHandler.Login rejection)
        {
            // DIG answers credentials it can't authenticate with a 401. A 403, and a success that reports the login as not
            // authenticated, are taken the same way. Logging in again with the same credentials would not help, and risks
            // locking the account.
            using var handler = new LoginFailedDigHandler { FirstLogin = rejection };
            var helper = CreateHelper(handler);

            var exception = await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, "The login", LoginFailureCause.CredentialsRejected);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.LoginCount);
            Assert.NotNull(helper.LoginFailure);
            Assert.Equal(LoginFailureCause.CredentialsRejected, helper.LoginFailure.Cause);
            Assert.Equal(1, helper.LoginFailure.ConsecutiveFailures);
            Assert.False(helper.DIGAPIIsAuthenticated);
        }

        [Fact(Timeout = 30000)]
        public async Task Login_AnsweredWithoutJson_GivesUp_WithCauseOther()
        {
            // A successful status with a body that isn't JSON is not retried (a malformed success is not worth retrying), but
            // nothing says the credentials were rejected.
            using var handler = new LoginFailedDigHandler { FirstLogin = LoginFailedDigHandler.Login.SucceedWithoutJson };
            var helper = CreateHelper(handler);

            var exception = await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, "The login", LoginFailureCause.Other);
            Assert.IsAssignableFrom<System.Text.Json.JsonException>(exception.InnerException);
            Assert.Equal(1, handler.LoginCount);
            Assert.Equal(LoginFailureCause.Other, helper.LoginFailure?.Cause);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_BeforeAnyLogin_ThrowsInvalidOperation(DataCall dataCall)
        {
            // Before any login has been attempted, a data call is a programming error, as it always was.
            using var handler = new LoginFailedDigHandler();
            var helper = CreateHelper(handler);

            var exception = await EndOfAsync(CallAsync(helper, dataCall, TestContext.Current.CancellationToken));

            Assert.IsType<InvalidOperationException>(exception);
            Assert.Equal(0, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AfterALoginSucceeded_ButItsTokensWereLost_ThrowsLoginFailed_NotInvalidOperation(DataCall dataCall)
        {
            // Once a login has succeeded, a helper without a usable token has lost its login: the services wait for the next
            // login, rather than treating it as the programming error of a helper that was never logged in, which is fatal.
            // A revocation is the plainest way to lose the tokens.
            using var handler = new LoginFailedDigHandler();
            var helper = CreateHelper(handler);
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            await helper.RevokeTokensAsync();

            var exception = await EndOfAsync(CallAsync(helper, dataCall, TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, dataCall.ToString(), LoginFailureCause.Other);
            Assert.Equal(0, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords, LoginFailedDigHandler.Login.Unauthorized, LoginFailureCause.CredentialsRejected)]
        [InlineData(DataCall.GetInvalidRecords, LoginFailedDigHandler.Login.Unauthorized, LoginFailureCause.CredentialsRejected)]
        [InlineData(DataCall.PostRecords, LoginFailedDigHandler.Login.SucceedWithoutJson, LoginFailureCause.Other)]
        [InlineData(DataCall.GetInvalidRecords, LoginFailedDigHandler.Login.SucceedWithoutJson, LoginFailureCause.Other)]
        public async Task DataCall_AfterADirectLoginGaveUp_ThrowsLoginFailed_WithoutARequest(DataCall dataCall, LoginFailedDigHandler.Login laterLogin, LoginFailureCause expectedCause)
        {
            // The Orchestrator's own login gives up while the services go on running: their next calls fail at once.
            using var handler = new LoginFailedDigHandler { LaterLogin = laterLogin };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));
            Assert.NotNull(helper.LoginFailure);

            var exception = await EndOfAsync(CallAsync(helper, dataCall, TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, $"The {dataCall} call", expectedCause);
            Assert.Equal(0, handler.DataCount);
            Assert.Equal(2, handler.LoginCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_RetryingWhileAnotherCallsReLoginGivesUp_EndsWithLoginFailed_AndSendsNoFurtherRequest()
        {
            // An invalid record retrieval is answered 503, which is retried after a second. Meanwhile a record post gets a
            // 401 and its re-login is rejected. The retrieval's next attempt must find the helper logged out and end, not
            // send a request without a bearer token or retry for good.
            using var handler = new LoginFailedDigHandler
            {
                LaterLogin = LoginFailedDigHandler.Login.Unauthorized,
                Posts = LoginFailedDigHandler.Data.Unauthorized,
                Retrievals = LoginFailedDigHandler.Data.ServiceUnavailableWhenReleased,
            };
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var retrieval = helper.GetInvalidRecordsAsync(cancellationToken: TestContext.Current.CancellationToken);
            await handler.FirstRetrievalRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            var postException = await EndOfAsync(CallAsync(helper, DataCall.PostRecords, TestContext.Current.CancellationToken));
            AssertIsLoginFailed(postException, "The record post", LoginFailureCause.CredentialsRejected);
            handler.RetrievalGate.TrySetResult();

            var retrievalException = await EndOfAsync(retrieval);

            AssertIsLoginFailed(retrievalException, "The retrieval that was retrying");
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.RetrievalCount);
            Assert.Equal(2, handler.LoginCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_AnsweredWithALate401AfterAnotherCallsReLoginGaveUp_DoesNotLogInAgain()
        {
            // An invalid record retrieval's request was sent before the failure, and DIG answers it 401 after a record post's
            // re-login has been rejected. The token-expiry policy would log in again: the helper refuses, so that only the
            // Orchestrator logs in again, at the pace of its back-off.
            using var handler = new LoginFailedDigHandler
            {
                LaterLogin = LoginFailedDigHandler.Login.Unauthorized,
                Posts = LoginFailedDigHandler.Data.Unauthorized,
                Retrievals = LoginFailedDigHandler.Data.UnauthorizedWhenReleased,
            };
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var retrieval = helper.GetInvalidRecordsAsync(cancellationToken: TestContext.Current.CancellationToken);
            await handler.FirstRetrievalRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await EndOfAsync(CallAsync(helper, DataCall.PostRecords, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.LoginCount);
            handler.RetrievalGate.TrySetResult();

            var retrievalException = await EndOfAsync(retrieval);

            AssertIsLoginFailed(retrievalException, "The retrieval answered with a late 401", LoginFailureCause.CredentialsRejected);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(2, handler.LoginCount);
            Assert.Equal(1, handler.RetrievalCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DirectLogin_AfterLoginsGaveUp_ClearsTheLoginFailure_AndCallsResume_AndTheCountStartsAgain()
        {
            // Consecutive failures are counted, for the back-off. A direct login that succeeds clears the record, and the
            // next failure is counted from one again.
            using var handler = new LoginFailedDigHandler { FirstLogin = LoginFailedDigHandler.Login.Unauthorized, LaterLogin = LoginFailedDigHandler.Login.Unauthorized };
            var helper = CreateHelper(handler);
            await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));
            var firstFailure = helper.LoginFailure;
            await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(2, helper.LoginFailure?.ConsecutiveFailures);
            Assert.True(helper.LoginFailure.LastFailureUtc >= firstFailure.LastFailureUtc);

            handler.LaterLogin = LoginFailedDigHandler.Login.Succeed;
            var loginException = await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));

            Assert.Null(loginException);
            Assert.Null(helper.LoginFailure);
            Assert.True(helper.DIGAPIIsAuthenticated);
            var postException = await EndOfAsync(CallAsync(helper, DataCall.PostRecords, TestContext.Current.CancellationToken));
            Assert.Null(postException);
            Assert.Equal(1, handler.PostCount);

            handler.LaterLogin = LoginFailedDigHandler.Login.Unauthorized;
            await EndOfAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(1, helper.LoginFailure?.ConsecutiveFailures);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_ThatGetsA401DuringADirectLogin_WaitsForIt_AndUsesItsToken_WithoutALoginOfItsOwn()
        {
            // The Orchestrator logs in directly, and DIG holds that login. Meanwhile a record post is answered 401 with the
            // first token, so its token-expiry policy would log in again. The direct login takes the lock a re-login takes,
            // and its success counts as a new session: the post waits for it, finds that it has logged in again, and retries
            // with its token, rather than running a login of its own alongside it or after it.
            using var handler = new DIGAPIHelperReloginTests.ReloginDigHandler { LaterLogin = DIGAPIHelperReloginTests.LaterLogin.SucceedWhenReleased, PostsRejectFirstBearer = true };
            using var signals = new RequestSignalHandler { InnerHandler = handler };
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(signals));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            var firstBearer = helper.CurrentBearerToken?.TokenString;

            var login = helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            await handler.SecondLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            var post = helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: TestContext.Current.CancellationToken);
            await signals.FirstRejectedPost.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await Task.Delay(ReachTheLockWindow, TestContext.Current.CancellationToken);
            Assert.Equal(2, handler.LoginCount);
            Assert.False(post.IsCompleted, "The record post ended before the direct login it should wait for.");

            handler.LaterLoginGate.TrySetResult();

            var loginException = await EndOfAsync(login);
            var postResult = await post.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            Assert.Null(loginException);
            Assert.True(postResult.IsSuccess, postResult.ErrorMessage);
            var directLoginBearer = helper.CurrentBearerToken?.TokenString;
            Assert.NotEqual(firstBearer, directLoginBearer);
            Assert.Equal(directLoginBearer, handler.LastPostBearer);
            Assert.Equal(2, handler.LoginCount);
            Assert.Equal(0, signals.RefreshCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData("Plain failure")]
        [InlineData("rate limit exceeded")]
        [InlineData("DIG API returned [429] (TooManyRequests): slow down")]
        [InlineData("Service is unavailable")]
        [InlineData("DIG API returned [401] (Unauthorized): Token expired")]
        public async Task LoginFailedException_IsRetriedByNoPolicy_WhateverItsMessage(string message)
        {
            // The policies match message text, and only the exception's own message. The login-failed exception's message is
            // fixed, so to show that every policy excludes it by type, whatever text it carried, the test throws one whose
            // message carries each policy's marker in turn.
            var exceptionHelper = new DIGExceptionHelper();
            var logger = LogManager.GetCurrentClassLogger();
            int reauthenticationCount = 0;
            var policyWraps = new[]
            {
                DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication<Exception>(exceptionHelper, logger, _ => { reauthenticationCount++; return Task.CompletedTask; }),
                DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICalls<Exception>(exceptionHelper, logger),
            };

            foreach (var policyWrap in policyWraps)
            {
                int attempts = 0;
                var exception = await Record.ExceptionAsync(() => policyWrap.ExecuteAsync((_, _) =>
                {
                    attempts++;
                    throw new MarkedDIGLoginFailedException(message);
                }, DIGAPIResilienceHelper.CreateContextWithMethodName("TestMethod", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

                Assert.IsType<MarkedDIGLoginFailedException>(exception);
                Assert.Equal(1, attempts);
            }
            Assert.Equal(0, reauthenticationCount);
        }

        /// <summary>
        /// A login-failed exception whose message is the given text, as if the text had reached the message the policies
        /// read.
        /// </summary>
        sealed class MarkedDIGLoginFailedException : DIGLoginFailedException
        {
            readonly string message;

            public MarkedDIGLoginFailedException(string message) : base(LoginFailureCause.Other)
            {
                this.message = message;
            }

            public override string Message => message;
        }

        /// <summary>
        /// Passes every request on to its inner handler, signals the first record post answered HTTP 401, and counts token
        /// refreshes.
        /// </summary>
        sealed class RequestSignalHandler : DelegatingHandler
        {
            int refreshCount;

            public TaskCompletionSource FirstRejectedPost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int RefreshCount => Volatile.Read(ref refreshCount);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    Interlocked.Increment(ref refreshCount);
                }
                var response = await base.SendAsync(request, cancellationToken);
                if (path.Contains("/records") && response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    FirstRejectedPost.TrySetResult();
                }
                return response;
            }
        }

        /// <summary>
        /// A scripted DIG API. Logins, record posts and invalid record retrievals do as their properties say.
        /// </summary>
        public sealed class LoginFailedDigHandler : HttpMessageHandler
        {
            public enum Login
            {
                /// <summary>Succeeds with a long-lived bearer token and an expired refresh token.</summary>
                Succeed,
                /// <summary>Answers HTTP 401, as DIG answers credentials it can't authenticate.</summary>
                Unauthorized,
                /// <summary>Answers HTTP 403.</summary>
                Forbidden,
                /// <summary>Answers HTTP 200 with a response that reports the login as not authenticated.</summary>
                NotAuthenticated,
                /// <summary>Answers HTTP 200 with a body that isn't JSON, which the login does not retry.</summary>
                SucceedWithoutJson,
            }

            public enum Data
            {
                /// <summary>Answers successfully.</summary>
                Succeed,
                /// <summary>Answers HTTP 401, which the token-expiry policy answers with a re-login.</summary>
                Unauthorized,
                /// <summary>Holds the first request until <see cref="RetrievalGate"/> completes, then answers HTTP 503, which the general retry policy retries. Later requests are answered 503 at once.</summary>
                ServiceUnavailableWhenReleased,
                /// <summary>Holds the first request until <see cref="RetrievalGate"/> completes, then answers HTTP 401. Later requests are answered 401 at once.</summary>
                UnauthorizedWhenReleased,
            }

            int loginCount;
            int postCount;
            int retrievalCount;

            public Login FirstLogin { get; init; } = Login.Succeed;

            /// <summary>What logins after the first do. Settable, so that a test can let a later login succeed.</summary>
            public Login LaterLogin { get; set; } = Login.Succeed;

            public Data Posts { get; init; } = Data.Succeed;
            public Data Retrievals { get; init; } = Data.Succeed;

            public TaskCompletionSource RetrievalGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstRetrievalRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int LoginCount => Volatile.Read(ref loginCount);
            public int PostCount => Volatile.Read(ref postCount);
            public int RetrievalCount => Volatile.Read(ref retrievalCount);
            public int DataCount => PostCount + RetrievalCount;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("revoke-token"))
                {
                    return Json(HttpStatusCode.OK, "{\"data\":null}");
                }
                if (path.Contains("refresh-token"))
                {
                    // The refresh token given out has expired, so the helper never asks for a refresh.
                    return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected refresh\"]}");
                }
                if (path.Contains("authenticate"))
                {
                    var login = Interlocked.Increment(ref loginCount) == 1 ? FirstLogin : LaterLogin;
                    return login switch
                    {
                        Login.Succeed => Json(HttpStatusCode.OK, AuthJson()),
                        Login.Unauthorized => Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Invalid username or password\"]}"),
                        Login.Forbidden => Json(HttpStatusCode.Forbidden, "{\"Error\":[\"Forbidden\"]}"),
                        Login.NotAuthenticated => Json(HttpStatusCode.OK, "{\"data\":{\"authenticated\":false}}"),
                        Login.SucceedWithoutJson => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>OK</body></html>", Encoding.UTF8, "text/html") },
                        _ => throw new ArgumentOutOfRangeException(nameof(LaterLogin)),
                    };
                }
                if (path.Contains("/invalidrecords"))
                {
                    var retrieval = Interlocked.Increment(ref retrievalCount);
                    FirstRetrievalRequest.TrySetResult();
                    return await RespondAsync(Retrievals, retrieval == 1, "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}", cancellationToken);
                }
                if (path.Contains("/records"))
                {
                    Interlocked.Increment(ref postCount);
                    return await RespondAsync(Posts, false, "{\"data\":\"11111111-1111-1111-1111-111111111111\"}", cancellationToken);
                }
                return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}");
            }

            async Task<HttpResponseMessage> RespondAsync(Data behaviour, bool isFirstRequest, string successBody, CancellationToken cancellationToken)
            {
                if (isFirstRequest && behaviour is Data.ServiceUnavailableWhenReleased or Data.UnauthorizedWhenReleased)
                {
                    await RetrievalGate.Task.WaitAsync(cancellationToken);
                }
                return behaviour switch
                {
                    Data.Succeed => Json(HttpStatusCode.OK, successBody),
                    Data.Unauthorized or Data.UnauthorizedWhenReleased => Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Token expired\"]}"),
                    Data.ServiceUnavailableWhenReleased => Json(HttpStatusCode.ServiceUnavailable, "{\"Error\":[\"Down\"]}"),
                    _ => throw new ArgumentOutOfRangeException(nameof(behaviour)),
                };
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
