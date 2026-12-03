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
    /// Tests covering the DIG API helper's token refresh. When DIG rejects an expired bearer token, the helper refreshes its
    /// tokens with the refresh token, if that is still valid, before it would log in again. A refresh that DIG answers as
    /// successful but with neither a usable bearer token nor an error is not a usable refresh: it is not retried, since DIG
    /// may answer every refresh that way, and the helper logs in again, as it does when DIG rejects the refresh token,
    /// keeping the last good tokens until the login succeeds. Before, the helper installed an empty bearer token, counted
    /// the refresh as done, and the data calls after it failed.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperRefreshTests
    {
        const string Endpoint = "https://dig.test.local";
        const string FirstBearer = "bearer-1";
        const string LaterLoginBearer = "bearer-2";

        // How long to wait for something the handler is about to do, or for a call whose answers are all given.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>
        /// An authentication result with a long-lived bearer token and a valid refresh token, so that a 401 leads to a token
        /// refresh rather than a full login.
        /// </summary>
        static string AuthJson(string bearer)
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"authenticated\":true," +
                   "\"bearerToken\":{\"tokenString\":\"" + bearer + "\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-" + bearer + "\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}}}";
        }

        /// <summary>
        /// The refresh answers, given HTTP 200, that report a success with neither a usable bearer token nor an error.
        /// </summary>
        public static TheoryData<string> UnusableRefreshAnswers => new()
        {
            "{\"data\":{\"bearerToken\":{}}}",
            "{\"data\":{\"bearerToken\":{\"tokenString\":\"\",\"expires\":\"" + Iso(DateTime.UtcNow.AddHours(10)) + "\"}}}",
            "{\"data\":{\"bearerToken\":{\"tokenString\":null}}}",
            "{\"data\":{}}",
            "{\"data\":null}",
        };

        [Theory(Timeout = 30000)]
        [MemberData(nameof(UnusableRefreshAnswers))]
        public async Task Refresh_AnsweredWithoutAUsableBearerToken_IsNotRetried_AndFallsBackToALogin_AndTheDataCallSucceeds(string refreshAnswer)
        {
            // DIG rejects the first bearer token, so a record post refreshes the tokens. DIG answers every refresh as a
            // success with no usable bearer token. The refresh must not be retried: the helper logs in again, and the post
            // succeeds with the login's token. Until that login succeeds, the helper keeps the last good tokens: it is
            // never left with an empty token, nor with none.
            using var handler = new RefreshDigHandler { RefreshAnswer = refreshAnswer };
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            var post = helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: TestContext.Current.CancellationToken);
            await handler.SecondLoginRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);

            // The handler holds the login until released: the last good tokens must still be in place.
            Assert.True(helper.DIGAPIIsAuthenticated, "The helper was reset while its fallback login was under way.");
            Assert.Equal(FirstBearer, helper.CurrentBearerToken?.TokenString);
            Assert.Equal("refresh-" + FirstBearer, helper.CurrentRefreshToken?.TokenString);
            handler.SecondLoginGate.TrySetResult();

            PostRecordsResult result = null;
            var exception = await Record.ExceptionAsync(async () => result = await post.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken));

            Assert.True(exception == null, $"The record post ended with {exception?.GetType().Name} ({exception?.Message}).");
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(LaterLoginBearer, handler.LastPostBearer);
            Assert.Equal(LaterLoginBearer, helper.CurrentBearerToken?.TokenString);
            Assert.True(helper.DIGAPIIsAuthenticated);
            Assert.Equal(1, handler.RefreshCount);
            Assert.Equal(2, handler.LoginCount);
        }

        /// <summary>
        /// Refresh answers, given HTTP 200, that report an error and carry no bearer token. One text says "Service is
        /// unavailable", which another retry policy retries (every second), and which must neither change how the answers are
        /// counted nor be taken for a loss of connectivity. (That error text naming a status token can't steer the retry is
        /// pinned in DIGAPIHelperTests.)
        /// </summary>
        public static TheoryData<string> ErrorRefreshAnswers => new()
        {
            "{\"data\":null,\"error\":[\"Refresh token not found\"]}",
            "{\"data\":null,\"error\":[\"Service is unavailable\"]}",
        };

        static string ErrorAnswer(string text) => "{\"data\":null,\"error\":[\"" + text + "\"]}";

        // A bearer token DIG gives in a good refresh answer.
        const string RefreshedBearer = "bearer-refreshed";

        static string GoodRefreshAnswer()
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"bearerToken\":{\"tokenString\":\"" + RefreshedBearer + "\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-" + RefreshedBearer + "\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}}}";
        }

        // How long a call may take whose refreshes are retried before the fallback: the general retry policy waits 1 second,
        // then 10 seconds.
        static readonly TimeSpan BoundedRefreshLimit = TimeSpan.FromSeconds(40);

        [Theory(Timeout = 60000)]
        [MemberData(nameof(ErrorRefreshAnswers))]
        public async Task Refresh_AnsweredWithAnErrorEveryTime_FallsBackToALoginAfterThreeAnswers_AndTheDataCallSucceeds(string refreshAnswer)
        {
            // DIG rejects the first bearer token, so a record post refreshes the tokens, and DIG answers every refresh as a
            // success that reports an error. The refresh is retried, in case the error passes, but not without end: the
            // re-authentication lock is held meanwhile, so every DIG call and the Orchestrator's login would wait for it. After
            // three such answers the helper logs in again, and the post succeeds with the login's token.
            using var handler = new RefreshDigHandler { RefreshAnswer = refreshAnswer };
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            using var logCapture = new DIGStopLogCapture("*");

            var post = helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: TestContext.Current.CancellationToken);
            var loginStarted = await Record.ExceptionAsync(() => handler.SecondLoginRequest.Task.WaitAsync(BoundedRefreshLimit, TestContext.Current.CancellationToken));
            Assert.True(loginStarted == null, $"No fallback login started after {handler.RefreshCount} refreshes.");

            // The handler holds the login until released: the last good tokens must still be in place.
            Assert.True(helper.DIGAPIIsAuthenticated, "The helper was reset while its fallback login was under way.");
            Assert.Equal(FirstBearer, helper.CurrentBearerToken?.TokenString);
            Assert.Equal("refresh-" + FirstBearer, helper.CurrentRefreshToken?.TokenString);
            handler.SecondLoginGate.TrySetResult();

            PostRecordsResult result = null;
            var exception = await Record.ExceptionAsync(async () => result = await post.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken));

            Assert.True(exception == null, $"The record post ended with {exception?.GetType().Name} ({exception?.Message}) after {handler.RefreshCount} refreshes and {handler.LoginCount} logins.");
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(3, handler.RefreshCount);
            Assert.Equal(2, handler.LoginCount);
            Assert.Equal(LaterLoginBearer, handler.LastPostBearer);
            Assert.Equal(LaterLoginBearer, helper.CurrentBearerToken?.TokenString);

            // The warning that announces the fallback keeps its reason, whatever DIG's error text says.
            Assert.Contains(logCapture.Events, logEvent => logEvent.Contains("falling back to full re-authentication", StringComparison.Ordinal)
                && logEvent.Contains("DIG answered 3 refresh attempts as successful but reported an error", StringComparison.Ordinal));
        }

        [Fact(Timeout = 60000)]
        public async Task Refresh_ErrorAnswersAreCountedPerRefresh_NotAcrossRefreshes()
        {
            // Two refreshes on one helper, each answered with two errors and then tokens. Each stays within the bound on its
            // own, so neither falls back to a login. ("Service is unavailable" is retried every second, which keeps it short.)
            using var handler = new RefreshDigHandler
            {
                RefreshAnswers = new[]
                {
                    ErrorAnswer("Service is unavailable"), ErrorAnswer("Service is unavailable"), GoodRefreshAnswer(),
                    ErrorAnswer("Service is unavailable"), ErrorAnswer("Service is unavailable"), GoodRefreshAnswer(),
                },
            };
            // The DIG rate limiter allows only a few authentication requests a minute; these tests make more.
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: new UnlimitedRateLimiter(), httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            await helper.RefreshTokensAsync(TestContext.Current.CancellationToken).WaitAsync(BoundedRefreshLimit, TestContext.Current.CancellationToken);
            await helper.RefreshTokensAsync(TestContext.Current.CancellationToken).WaitAsync(BoundedRefreshLimit, TestContext.Current.CancellationToken);

            Assert.Equal(6, handler.RefreshCount);
            Assert.Equal(1, handler.LoginCount);
            Assert.Equal(RefreshedBearer, helper.CurrentBearerToken?.TokenString);
        }

        [Fact(Timeout = 60000)]
        public async Task Refresh_FailuresOtherThanErrorAnswers_AreNotCounted()
        {
            // Error answers mixed with a 503: only the two error answers count, so the fourth refresh, answered with tokens,
            // is a refresh, and no login follows.
            using var handler = new RefreshDigHandler
            {
                RefreshAnswers = new[] { ErrorAnswer("Service is unavailable"), RefreshDigHandler.ServiceUnavailableAnswer, ErrorAnswer("Service is unavailable"), GoodRefreshAnswer() },
            };
            // The DIG rate limiter allows only a few authentication requests a minute; these tests make more.
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: new UnlimitedRateLimiter(), httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            await helper.RefreshTokensAsync(TestContext.Current.CancellationToken).WaitAsync(BoundedRefreshLimit, TestContext.Current.CancellationToken);

            Assert.Equal(4, handler.RefreshCount);
            Assert.Equal(1, handler.LoginCount);
            Assert.Equal(RefreshedBearer, helper.CurrentBearerToken?.TokenString);
        }

        [Fact(Timeout = 60000)]
        public async Task Refresh_AnsweredWithAnErrorTwice_ThenWithTokens_IsARefresh_WithoutALogin()
        {
            // Two answers that report an error stay within the bound: the third refresh answers with tokens, and no login
            // follows.
            using var handler = new RefreshDigHandler
            {
                RefreshAnswers = new[] { "{\"data\":null,\"error\":[\"Try again\"]}", "{\"data\":null,\"error\":[\"Try again\"]}", GoodRefreshAnswer() },
            };
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            var result = await helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: TestContext.Current.CancellationToken)
                .WaitAsync(BoundedRefreshLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(3, handler.RefreshCount);
            Assert.Equal(1, handler.LoginCount);
            Assert.Equal(RefreshedBearer, handler.LastPostBearer);
        }

        /// <summary>
        /// Test double for the DIG rate limiter that grants every permit at once.
        /// </summary>
        sealed class UnlimitedRateLimiter : IDIGAPIRateLimiter
        {
            public DIGAPIRateLimiterStatistics GetStatistics() => throw new NotSupportedException();

            public DIGAPIRateLimiterMethodStatistics GetStatistics(string methodName) => throw new NotSupportedException();

            public void RecordRateLimitResponse(string methodName) { }

            public void RecordRateLimitResponse(string methodName, int retryAfterSeconds) { }

            public Task WaitForPermitAsync(string methodName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        /// <summary>
        /// Test double for the DIG API. The first login succeeds with <see cref="FirstBearer"/> and a valid refresh token; later
        /// ones with <see cref="LaterLoginBearer"/>, the second once <see cref="SecondLoginGate"/> completes. Every refresh is
        /// answered with <see cref="RefreshAnswer"/>, or, if <see cref="RefreshAnswers"/> is set, the nth refresh with its nth
        /// answer (its last one from then on). Record posts answer HTTP 401 to the first bearer token and succeed with any other.
        /// </summary>
        public sealed class RefreshDigHandler : HttpMessageHandler
        {
            int loginCount;
            int refreshCount;
            string lastPostBearer;

            public string RefreshAnswer { get; init; }
            public IReadOnlyList<string> RefreshAnswers { get; init; }

            /// <summary>A refresh answer that stands for HTTP 503 with a DIG error body.</summary>
            public const string ServiceUnavailableAnswer = "HTTP 503";

            public TaskCompletionSource SecondLoginRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource SecondLoginGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int LoginCount => Volatile.Read(ref loginCount);
            public int RefreshCount => Volatile.Read(ref refreshCount);
            public string LastPostBearer => Volatile.Read(ref lastPostBearer);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/authentication/refresh-token", StringComparison.Ordinal))
                {
                    var refresh = Interlocked.Increment(ref refreshCount);
                    var answer = RefreshAnswers == null ? RefreshAnswer : RefreshAnswers[Math.Min(refresh, RefreshAnswers.Count) - 1];
                    return answer == ServiceUnavailableAnswer
                        ? Json(HttpStatusCode.ServiceUnavailable, "{\"Error\":[\"Upstream unavailable\"]}")
                        : Json(HttpStatusCode.OK, answer);
                }
                if (path.EndsWith("/authentication/authenticate", StringComparison.Ordinal))
                {
                    var login = Interlocked.Increment(ref loginCount);
                    if (login == 1)
                    {
                        return Json(HttpStatusCode.OK, AuthJson(FirstBearer));
                    }
                    SecondLoginRequest.TrySetResult();
                    await SecondLoginGate.Task.WaitAsync(cancellationToken);
                    return Json(HttpStatusCode.OK, AuthJson(LaterLoginBearer));
                }
                if (path.Contains("/records"))
                {
                    var bearer = request.Headers.Authorization?.Parameter;
                    Volatile.Write(ref lastPostBearer, bearer);
                    return bearer == FirstBearer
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
