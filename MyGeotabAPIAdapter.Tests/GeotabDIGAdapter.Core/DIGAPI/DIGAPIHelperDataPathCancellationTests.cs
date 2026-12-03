using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    /// <summary>
    /// Tests covering how the DIG API helper's data-path calls (<see cref="DIGAPIHelper.PostRecordsAsync"/> and
    /// <see cref="DIGAPIHelper.GetInvalidRecordsAsync"/>) end when their caller cancels them, as the DIG Adapter does when it
    /// stops. Their retry policies allow an effectively unlimited number of attempts, so only the caller's tokens can end
    /// them: <c>cancellationToken</c> ends the waits, any further attempt and a re-login, and <c>requestCancellationToken</c>
    /// ends a request already under way. A cancellation must come out as itself: never as a failure result, which would
    /// move the records to the fail tables, and never as a <see cref="DIGConnectionException"/>.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperDataPathCancellationTests
    {
        const string Endpoint = "https://dig.test.local";

        // How long a cancelled call may take to end. It has nothing to wait for but the cancellation.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the handler is about to do.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        // How long to watch for another attempt after a cancellation. Every retry policy involved waits at least 1 second
        // before its first retry, so a call that was abandoned rather than cancelled tries again within this window.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        public enum DataCall
        {
            PostRecords,
            GetInvalidRecords,
        }

        /// <summary>
        /// What the handler does with a request to an endpoint.
        /// </summary>
        public enum Behaviour
        {
            /// <summary>Answers it successfully.</summary>
            Succeed,
            /// <summary>Answers HTTP 500, which the general retry policy retries.</summary>
            Fail,
            /// <summary>Answers HTTP 401, which the token-expiry policy answers with a re-login.</summary>
            Unauthorized,
            /// <summary>Fails it as an unresolvable host does, which the retry policy retries.</summary>
            Unreachable,
            /// <summary>Holds it until its token is cancelled.</summary>
            Hold,
            /// <summary>Answers it successfully after <see cref="ScriptedDigHandler.Delay"/>, unless its token is cancelled first.</summary>
            SucceedAfterDelay,
        }

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>
        /// An authentication result whose bearer token expires after <paramref name="bearerLifetime"/> and whose refresh
        /// token expires after <paramref name="refreshLifetime"/>.
        /// </summary>
        static string AuthJson(TimeSpan bearerLifetime, TimeSpan refreshLifetime)
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"authenticated\":true," +
                   "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(now + bearerLifetime) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(now + refreshLifetime) + "\"}}}";
        }

        static readonly string LongLivedAuthJson = AuthJson(TimeSpan.FromHours(10), TimeSpan.FromHours(20));

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(ScriptedDigHandler handler)
        {
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static Task CallAsync(DIGAPIHelper helper, DataCall dataCall, CancellationToken cancellationToken, CancellationToken requestCancellationToken = default)
        {
            return dataCall == DataCall.PostRecords
                ? helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: cancellationToken, requestCancellationToken: requestCancellationToken)
                : helper.GetInvalidRecordsAsync(cancellationToken: cancellationToken, requestCancellationToken: requestCancellationToken);
        }

        static async Task AssertEndsWithOperationCanceledAsync(Task call, string what, CancellationToken testCancellationToken)
        {
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, testCancellationToken));
            Assert.True(exception is OperationCanceledException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_CancelledDuringARetryWait_ThrowsOperationCanceled_AndStopsRetrying(DataCall dataCall)
        {
            using var handler = new ScriptedDigHandler(LongLivedAuthJson) { Data = Behaviour.Fail };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            int attemptsAtCancellation = handler.DataCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(attemptsAtCancellation, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_CancelledBeforeTheFirstAttempt_ThrowsOperationCanceled_WithoutARequest(DataCall dataCall)
        {
            using var handler = new ScriptedDigHandler(LongLivedAuthJson) { Data = Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(handler);

            await AssertEndsWithOperationCanceledAsync(CallAsync(helper, dataCall, new CancellationToken(canceled: true)), dataCall.ToString(), TestContext.Current.CancellationToken);
            Assert.Equal(0, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_WhoseRequestIsCancelled_EndsTheRequest_AndIsNotRetried(DataCall dataCall)
        {
            // Only the request's token is cancelled. The retry policy observes it too, so the cancelled request is not
            // retried as a timeout would be.
            using var handler = new ScriptedDigHandler(LongLivedAuthJson) { Data = Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var requestCancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, CancellationToken.None, requestCancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await requestCancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_CancelledWhileItsRequestIsUnderWay_LetsTheRequestFinish(DataCall dataCall)
        {
            // The adapter's stop cancels cancellationToken at once and the request's token only when its grace period ends,
            // so that a post DIG may already be taking is not cut off. The answer then counts.
            using var handler = new ScriptedDigHandler(LongLivedAuthJson) { Data = Behaviour.SucceedAfterDelay, Delay = TimeSpan.FromSeconds(2) };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();

            Task call = dataCall == DataCall.PostRecords
                ? helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: cancellationTokenSource.Token)
                : helper.GetInvalidRecordsAsync(cancellationToken: cancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await call.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            if (call is Task<PostRecordsResult> post)
            {
                var postResult = await post;
                Assert.True(postResult.IsSuccess, postResult.ErrorMessage);
                Assert.Equal(ScriptedDigHandler.TrackingId, postResult.TrackingId);
            }
            else
            {
                var retrievalResult = await (Task<GetInvalidRecordsResult>)call;
                Assert.True(retrievalResult.IsSuccess, retrievalResult.ErrorMessage);
            }
            Assert.Equal(1, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_OnAnUnauthenticatedHelper_WithACancelledToken_ThrowsOperationCanceled(DataCall dataCall)
        {
            // A data call can find the helper unauthenticated at a stop, for example when the adapter stops before its first
            // login has succeeded. The caller is stopping, so it gets its cancellation rather than an
            // InvalidOperationException, which the services treat as fatal.
            using var handler = new ScriptedDigHandler(LongLivedAuthJson);
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));

            await AssertEndsWithOperationCanceledAsync(CallAsync(helper, dataCall, new CancellationToken(canceled: true)), dataCall.ToString(), TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 30000)]
        public async Task Login_WithACancelledToken_AfterASuccessfulLogin_LeavesTheHelperAuthenticated()
        {
            using var handler = new ScriptedDigHandler(LongLivedAuthJson);
            var helper = await CreateAuthenticatedHelperAsync(handler);

            await AssertEndsWithOperationCanceledAsync(helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: new CancellationToken(canceled: true)), "The login", TestContext.Current.CancellationToken);
            Assert.True(helper.DIGAPIIsAuthenticated);
            Assert.NotNull(helper.CurrentBearerToken);
            Assert.Equal(1, handler.AuthCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_CancelledDuringAReLoginAfterA401_ThrowsOperationCanceled_WithoutLoggingAFailure(DataCall dataCall)
        {
            // A 401 makes the token-expiry policy log in again. The refresh token has expired, so it is a full login, and DIG
            // can't be reached, so the login retries. The caller's token must end that login too, and the stop must not be
            // logged as a failed re-authentication.
            using var handler = new ScriptedDigHandler(AuthJson(TimeSpan.FromHours(10), TimeSpan.FromHours(-1))) { Data = Behaviour.Unauthorized, LaterAuth = Behaviour.Unreachable };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.SecondAuthRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            int loginsAtCancellation = handler.AuthCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(loginsAtCancellation, handler.AuthCount);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|"));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_CancelledDuringAProactiveTokenRefresh_ThrowsOperationCanceled_AndKeepsTheRefreshToken(DataCall dataCall)
        {
            // The bearer token is about to expire, so the call refreshes it first. DIG holds the refresh. A cancelled refresh
            // is not a failed one: it must neither fall back to a full login, which throws away a refresh token that may still
            // be good, nor be logged as a failed proactive refresh and go on to make the call.
            using var handler = new ScriptedDigHandler(AuthJson(TimeSpan.FromMinutes(2), TimeSpan.FromHours(1))) { Data = Behaviour.Succeed, Refresh = Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.FirstRefreshRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.AuthCount);
            Assert.Equal(1, handler.RefreshCount);
            Assert.Equal(0, handler.DataCount);
            Assert.Equal("refresh-1", helper.CurrentRefreshToken?.TokenString);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("falling back to full re-authentication", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("Proactive DIG token refresh failed", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|"));
        }

        /// <summary>
        /// Test double for the DIG API. The first authentication always succeeds with <c>authJson</c>; later ones, token
        /// refreshes and data requests (record posts and invalid record retrievals) do as their <see cref="Behaviour"/> says.
        /// </summary>
        sealed class ScriptedDigHandler : HttpMessageHandler
        {
            public static readonly Guid TrackingId = new("11111111-1111-1111-1111-111111111111");

            readonly string authJson;
            int authCount;
            int refreshCount;
            int dataCount;

            public ScriptedDigHandler(string authJson)
            {
                this.authJson = authJson;
            }

            public Behaviour LaterAuth { get; init; } = Behaviour.Succeed;
            public Behaviour Refresh { get; init; } = Behaviour.Succeed;
            public Behaviour Data { get; init; } = Behaviour.Succeed;
            public TimeSpan Delay { get; init; }

            public int AuthCount => Volatile.Read(ref authCount);
            public int RefreshCount => Volatile.Read(ref refreshCount);
            public int DataCount => Volatile.Read(ref dataCount);

            public TaskCompletionSource SecondAuthRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstRefreshRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstDataRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    Interlocked.Increment(ref refreshCount);
                    FirstRefreshRequest.TrySetResult();
                    return await RespondAsync(Refresh, "{\"data\":{\"bearerToken\":{\"tokenString\":\"bearer-2\"},\"refreshToken\":{\"tokenString\":\"refresh-2\"}}}", cancellationToken);
                }
                if (path.Contains("authenticate"))
                {
                    if (Interlocked.Increment(ref authCount) == 1)
                    {
                        return Json(HttpStatusCode.OK, authJson);
                    }
                    SecondAuthRequest.TrySetResult();
                    return await RespondAsync(LaterAuth, authJson, cancellationToken);
                }
                if (path.Contains("/records") || path.Contains("/invalidrecords"))
                {
                    Interlocked.Increment(ref dataCount);
                    FirstDataRequest.TrySetResult();
                    var successBody = path.Contains("/invalidrecords")
                        ? "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}"
                        : "{\"data\":\"" + TrackingId + "\"}";
                    return await RespondAsync(Data, successBody, cancellationToken);
                }
                return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}");
            }

            async Task<HttpResponseMessage> RespondAsync(Behaviour behaviour, string successBody, CancellationToken cancellationToken)
            {
                switch (behaviour)
                {
                    case Behaviour.Succeed:
                        return Json(HttpStatusCode.OK, successBody);
                    case Behaviour.Fail:
                        return Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"Simulated failure\"]}");
                    case Behaviour.Unauthorized:
                        return Json(HttpStatusCode.Unauthorized, "{\"Error\":[\"Token expired\"]}");
                    case Behaviour.Unreachable:
                        throw new HttpRequestException("No such host is known. (dig.test.local:443)");
                    case Behaviour.Hold:
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        throw new InvalidOperationException("Unreachable.");
                    case Behaviour.SucceedAfterDelay:
                        await Task.Delay(Delay, cancellationToken);
                        return Json(HttpStatusCode.OK, successBody);
                    default:
                        throw new ArgumentOutOfRangeException(nameof(behaviour));
                }
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
