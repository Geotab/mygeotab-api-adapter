using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Logging;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    /// <summary>
    /// Tests covering what the DIG API helper's other callers see while one caller's login is under way. The helper is
    /// shared by every service of the DIG Adapter, and its login retries an effectively unlimited number of times, so a
    /// login that keeps failing can last as long as an outage. Until a new login succeeds, the other callers must keep
    /// the last good login: an unauthenticated helper throws an <see cref="InvalidOperationException"/>, which the
    /// services treat as fatal and which ends the adapter's process.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperReloginTests
    {
        const string Endpoint = "https://dig.test.local";
        const string FirstBearer = "bearer-1";
        const string LaterBearer = "bearer-2";

        // How long a call with an answer to get may take.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the handler is about to do.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// What the handler does with a login after the first, which always succeeds with <see cref="FirstBearer"/>.
        /// </summary>
        public enum LaterLogin
        {
            /// <summary>Fails it as an unresolvable host does, which the login's retry policy retries.</summary>
            Unreachable,
            /// <summary>Holds it until its token is cancelled.</summary>
            Hold,
            /// <summary>Holds it until <see cref="ReloginDigHandler.LaterLoginGate"/> completes, then succeeds with <see cref="LaterBearer"/>.</summary>
            SucceedWhenReleased,
            /// <summary>Answers that the login succeeded, but without a bearer token.</summary>
            SucceedWithoutBearerToken,
            /// <summary>Answers HTTP 200 with a body that is not JSON (a proxy's page, for example), which the login does not retry.</summary>
            SucceedWithoutJson,
        }

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>
        /// An authentication result with a long-lived bearer token and an expired refresh token, so that a 401 leads to a
        /// full login rather than a token refresh.
        /// </summary>
        static string AuthJson(string bearer)
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"authenticated\":true," +
                   "\"bearerToken\":{\"tokenString\":\"" + bearer + "\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-" + bearer + "\",\"expires\":\"" + Iso(now.AddHours(-1)) + "\"}}}";
        }

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(ReloginDigHandler handler)
        {
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static Task<PostRecordsResult> PostAsync(DIGAPIHelper helper, CancellationToken cancellationToken) =>
            helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: cancellationToken);

        static async Task<GetInvalidRecordsResult> RetrieveAsync(DIGAPIHelper helper, string what)
        {
            GetInvalidRecordsResult retrieval = null;
            var exception = await Record.ExceptionAsync(async () => retrieval = await helper.GetInvalidRecordsAsync(cancellationToken: TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception == null, $"{what} ended with {exception?.GetType().Name} ({exception?.Message}).");
            Assert.True(retrieval.IsSuccess, retrieval.ErrorMessage);
            return retrieval;
        }

        static async Task AssertEndsWithOperationCanceledAsync(Task call, string what)
        {
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
        }

        static void AssertKeepsTheFirstLogin(DIGAPIHelper helper, string when)
        {
            Assert.True(helper.DIGAPIIsAuthenticated, $"The helper was reset {when}.");
            Assert.Equal(FirstBearer, helper.CurrentBearerToken?.TokenString);
            Assert.Equal("refresh-" + FirstBearer, helper.CurrentRefreshToken?.TokenString);
        }

        [Theory(Timeout = 30000)]
        [InlineData(LaterLogin.Unreachable)]
        [InlineData(LaterLogin.Hold)]
        public async Task DataCall_WhileAnotherCallsReLoginIsUnderWay_UsesTheLastGoodLogin(LaterLogin laterLogin)
        {
            // A record post gets a 401, so the token-expiry policy logs in again. The refresh token has expired, so it is a
            // full login, and DIG either can't be reached, so the login retries, or holds it. Meanwhile another service
            // retrieves invalid records. It must find the helper still authenticated with the last good login, not reset.
            // When the post is cancelled (the adapter stopping) in the login's retry wait or during its request, the last
            // good login is still kept.
            using var handler = new ReloginDigHandler { LaterLogin = laterLogin, PostsRejectFirstBearer = true };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var reLoginCancellationTokenSource = new CancellationTokenSource();

            var post = PostAsync(helper, reLoginCancellationTokenSource.Token);
            await handler.SecondLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);

            try
            {
                await RetrieveAsync(helper, "The invalid record retrieval");
                AssertKeepsTheFirstLogin(helper, "while its re-login was under way");
                Assert.False(post.IsCompleted, "The record post ended although its re-login has not succeeded.");
            }
            finally
            {
                await reLoginCancellationTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => post.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            }

            await AssertEndsWithOperationCanceledAsync(post, "The record post");
            AssertKeepsTheFirstLogin(helper, "by its cancelled re-login");
            await RetrieveAsync(helper, "An invalid record retrieval after the cancelled re-login");
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_ThatGetsA401DuringAnotherCallsReLogin_UsesItsNewToken_WhenItSucceeds()
        {
            // DIG rejects the first bearer token on every call. A record post starts a re-login, which DIG holds. An invalid
            // record retrieval made meanwhile must not find the helper unauthenticated: it gets its own 401, waits for the
            // re-login under way rather than starting another, and then succeeds with the new token, as does the post.
            using var handler = new ReloginDigHandler { LaterLogin = LaterLogin.SucceedWhenReleased, PostsRejectFirstBearer = true, RetrievalsRejectFirstBearer = true };
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var post = PostAsync(helper, TestContext.Current.CancellationToken);
            await handler.SecondLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            var retrieval = helper.GetInvalidRecordsAsync(cancellationToken: TestContext.Current.CancellationToken);
            await Task.WhenAny(handler.FirstRetrievalRequest.Task, retrieval).WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);

            if (retrieval.IsFaulted)
            {
                var exception = retrieval.Exception!.InnerException;
                Assert.Fail($"The invalid record retrieval ended with {exception?.GetType().Name} ({exception?.Message}).");
            }

            handler.LaterLoginGate.TrySetResult();

            var retrievalResult = await retrieval.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            var postResult = await post.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            Assert.True(retrievalResult.IsSuccess, retrievalResult.ErrorMessage);
            Assert.True(postResult.IsSuccess, postResult.ErrorMessage);
            Assert.Equal(LaterBearer, handler.LastRetrievalBearer);
            Assert.Equal(LaterBearer, handler.LastPostBearer);
            Assert.Equal(LaterBearer, helper.CurrentBearerToken?.TokenString);
            Assert.Equal(2, handler.LoginCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_DuringADirectLogin_UsesTheLastGoodLogin()
        {
            // The Orchestrator logs in directly to check that DIG can be reached again, while the services go on running.
            // A data call made while that login is held must find the helper still authenticated.
            using var handler = new ReloginDigHandler { LaterLogin = LaterLogin.Hold };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var loginCancellationTokenSource = new CancellationTokenSource();

            var login = helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: loginCancellationTokenSource.Token);
            await handler.SecondLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);

            try
            {
                await RetrieveAsync(helper, "The invalid record retrieval");
                AssertKeepsTheFirstLogin(helper, "while a direct login was under way");
            }
            finally
            {
                await loginCancellationTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => login.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            }

            await AssertEndsWithOperationCanceledAsync(login, "The login");
            AssertKeepsTheFirstLogin(helper, "by the cancelled direct login");
        }

        [Fact(Timeout = 30000)]
        public async Task Login_AnsweredWithoutABearerToken_IsRetried_AndKeepsTheLastGoodLogin()
        {
            // A login that DIG reports as successful but whose response carries no bearer token is not a usable login: it is
            // retried as a failed one, and the last good tokens stay in place for the other callers.
            using var handler = new ReloginDigHandler { LaterLogin = LaterLogin.SucceedWithoutBearerToken };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var loginCancellationTokenSource = new CancellationTokenSource();

            var login = helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: loginCancellationTokenSource.Token);

            try
            {
                // A third login request is the retry of the second, so the second's answer has been handled by then.
                var retried = await Record.ExceptionAsync(() => handler.ThirdLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken));
                Assert.True(retried == null, $"The login answered without a bearer token was not retried (login task status: {login.Status}).");
                AssertKeepsTheFirstLogin(helper, "by a login answered without a bearer token");
                await RetrieveAsync(helper, "The invalid record retrieval");
            }
            finally
            {
                await loginCancellationTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => login.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            }
        }

        [Fact(Timeout = 30000)]
        public async Task Login_ThatGivesUp_ResetsTheAuthentication()
        {
            // A failure the login does not retry ends it. Then, as before, the helper is reset, so that the next data call
            // fails at once rather than trying tokens that the failed login was meant to replace.
            using var handler = new ReloginDigHandler { LaterLogin = LaterLogin.SucceedWithoutJson };
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var exception = await Record.ExceptionAsync(() => helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

            Assert.NotNull(exception);
            Assert.False(exception is TimeoutException, "The login did not give up.");
            Assert.False(helper.DIGAPIIsAuthenticated);
            Assert.Null(helper.CurrentBearerToken);
        }

        /// <summary>
        /// Test double for the DIG API. The first login succeeds with <see cref="FirstBearer"/>; later ones do as
        /// <see cref="LaterLogin"/> says. Record posts and invalid record retrievals succeed, except that those set to
        /// reject the first bearer token answer HTTP 401 to it.
        /// </summary>
        public sealed class ReloginDigHandler : HttpMessageHandler
        {
            int loginCount;
            string lastPostBearer;
            string lastRetrievalBearer;

            public LaterLogin LaterLogin { get; init; } = LaterLogin.Hold;
            public bool PostsRejectFirstBearer { get; init; }
            public bool RetrievalsRejectFirstBearer { get; init; }

            public TaskCompletionSource LaterLoginGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource SecondLoginRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource ThirdLoginRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstRetrievalRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int LoginCount => Volatile.Read(ref loginCount);
            public string LastPostBearer => Volatile.Read(ref lastPostBearer);
            public string LastRetrievalBearer => Volatile.Read(ref lastRetrievalBearer);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("authenticate"))
                {
                    var login = Interlocked.Increment(ref loginCount);
                    if (login == 1)
                    {
                        return Json(HttpStatusCode.OK, AuthJson(FirstBearer));
                    }
                    (login == 2 ? SecondLoginRequest : ThirdLoginRequest).TrySetResult();
                    switch (LaterLogin)
                    {
                        case LaterLogin.Unreachable:
                            throw new HttpRequestException("No such host is known. (dig.test.local:443)");
                        case LaterLogin.Hold:
                            await Task.Delay(Timeout.Infinite, cancellationToken);
                            throw new InvalidOperationException("Unreachable.");
                        case LaterLogin.SucceedWhenReleased:
                            await LaterLoginGate.Task.WaitAsync(cancellationToken);
                            return Json(HttpStatusCode.OK, AuthJson(LaterBearer));
                        case LaterLogin.SucceedWithoutBearerToken:
                            return Json(HttpStatusCode.OK, "{\"data\":{\"authenticated\":true}}");
                        case LaterLogin.SucceedWithoutJson:
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>Down for maintenance</body></html>", Encoding.UTF8, "text/html") };
                        default:
                            throw new ArgumentOutOfRangeException(nameof(LaterLogin));
                    }
                }

                var bearer = request.Headers.Authorization?.Parameter;
                if (path.Contains("/invalidrecords"))
                {
                    Volatile.Write(ref lastRetrievalBearer, bearer);
                    FirstRetrievalRequest.TrySetResult();
                    return RetrievalsRejectFirstBearer && bearer == FirstBearer
                        ? Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Token expired\"]}")
                        : Json(HttpStatusCode.OK, "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}");
                }
                if (path.Contains("/records"))
                {
                    Volatile.Write(ref lastPostBearer, bearer);
                    return PostsRejectFirstBearer && bearer == FirstBearer
                        ? Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Token expired\"]}")
                        : Json(HttpStatusCode.OK, "{\"data\":\"" + Guid.NewGuid() + "\"}");
                }
                return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}");
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
