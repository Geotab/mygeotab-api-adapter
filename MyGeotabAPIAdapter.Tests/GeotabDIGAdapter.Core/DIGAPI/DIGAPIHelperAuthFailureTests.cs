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
    /// Tests covering what a DIG API helper's data call does when the re-login it starts fails for good: the bearer token is
    /// rejected or close to expiry, the refresh token has expired, and the full login gets an answer it doesn't retry (a
    /// successful status with a body that isn't JSON). The records being posted were fine, so the call must not report them
    /// as failed, which moves them to the fail tables: it must throw a <see cref="DIGLoginFailedException"/>, promptly, which
    /// keeps them queued. Nor may the next call throw an <see cref="InvalidOperationException"/>, which the services treat as
    /// fatal.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperAuthFailureTests
    {
        const string Endpoint = "https://dig.test.local";

        // How long a call may take to end. Nothing it waits for takes longer.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        public enum DataCall
        {
            PostRecords,
            GetInvalidRecords,
        }

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>
        /// An authentication result whose bearer token expires after <paramref name="bearerLifetime"/> and whose refresh
        /// token has already expired, so that a re-login skips the refresh and logs in again in full.
        /// </summary>
        static string AuthJsonWithExpiredRefreshToken(TimeSpan bearerLifetime)
        {
            var now = DateTime.UtcNow;
            return "{\"data\":{\"authenticated\":true," +
                   "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(now + bearerLifetime) + "\"}," +
                   "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(now - TimeSpan.FromMinutes(1)) + "\"}}}";
        }

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(AuthFailureDigHandler handler)
        {
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        /// <summary>
        /// Makes the call and returns what it ended with: its failure result, its exception, or a <see cref="TimeoutException"/>
        /// if it had not ended within <see cref="PromptEndLimit"/>.
        /// </summary>
        static async Task<(bool? IsSuccess, string ErrorSource, string ErrorMessage, Exception Exception)> CallAsync(DIGAPIHelper helper, DataCall dataCall, CancellationToken testCancellationToken)
        {
            try
            {
                if (dataCall == DataCall.PostRecords)
                {
                    var result = await helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: testCancellationToken).WaitAsync(PromptEndLimit, testCancellationToken);
                    return (result.IsSuccess, result.ErrorSource.ToString(), result.ErrorMessage, null);
                }
                var invalidRecords = await helper.GetInvalidRecordsAsync(cancellationToken: testCancellationToken).WaitAsync(PromptEndLimit, testCancellationToken);
                return (invalidRecords.IsSuccess, invalidRecords.ErrorSource.ToString(), invalidRecords.ErrorMessage, null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !testCancellationToken.IsCancellationRequested)
            {
                return (null, null, null, exception);
            }
        }

        static string Describe((bool? IsSuccess, string ErrorSource, string ErrorMessage, Exception Exception) outcome) =>
            outcome.Exception != null
                ? $"{outcome.Exception.GetType().Name} ({outcome.Exception.Message})"
                : $"IsSuccess = {outcome.IsSuccess}, ErrorSource = {outcome.ErrorSource}, ErrorMessage = '{outcome.ErrorMessage}'";

        /// <summary>
        /// Asserts that the call ended, within <see cref="PromptEndLimit"/>, with a <see cref="DIGLoginFailedException"/>:
        /// not a result, a <see cref="TimeoutException"/> (the call kept retrying), or a <see cref="NullReferenceException"/>
        /// (it went on without a bearer token).
        /// </summary>
        static void AssertEndsWithLoginFailed((bool? IsSuccess, string ErrorSource, string ErrorMessage, Exception Exception) outcome, string what)
        {
            Assert.True(outcome.Exception is DIGLoginFailedException, $"{what} ended with {Describe(outcome)}, not a {nameof(DIGLoginFailedException)}.");
        }

        /// <summary>
        /// DIG rejects the bearer token (401), so the token-expiry policy logs in again. The refresh token has expired, so
        /// that is a full login, and DIG answers it with a successful status and a body that isn't JSON, which the login
        /// doesn't retry.
        /// </summary>
        static AuthFailureDigHandler CreateHandlerWhoseReLoginAfterARejectedTokenFailsForGood() =>
            new(AuthJsonWithExpiredRefreshToken(TimeSpan.FromHours(10)))
            {
                Data = AuthFailureDigHandler.Behaviour.Unauthorized,
                LaterAuth = AuthFailureDigHandler.Behaviour.SucceedWithoutJson,
            };

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_WhoseReLoginAfterARejectedTokenFailsForGood_IsNotReportedAsFailed(DataCall dataCall)
        {
            // A failed post moves its records to the fail tables.
            using var handler = CreateHandlerWhoseReLoginAfterARejectedTokenFailsForGood();
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            Assert.True(handler.AuthCount >= 2, $"No re-login was attempted (logins: {handler.AuthCount}); the test's premise does not hold.");
            Assert.False(outcome.IsSuccess == false, $"The {dataCall} call whose re-login failed was reported as failed: {Describe(outcome)}.");
            AssertEndsWithLoginFailed(outcome, $"The {dataCall} call whose re-login failed");
            Assert.Equal(LoginFailureCause.Other, helper.LoginFailure?.Cause);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AfterAReLoginThatFailedForGood_IsNotFatal_NorReportedAsFailed(DataCall dataCall)
        {
            // The services treat an InvalidOperationException as fatal, and end the adapter's process.
            using var handler = CreateHandlerWhoseReLoginAfterARejectedTokenFailsForGood();
            var helper = await CreateAuthenticatedHelperAsync(handler);
            await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);
            Assert.True(handler.AuthCount >= 2, $"No re-login was attempted (logins: {handler.AuthCount}); the test's premise does not hold.");
            int loginsBefore = handler.AuthCount;
            int requestsBefore = handler.DataCount;

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            Assert.False(outcome.Exception is InvalidOperationException, $"The next {dataCall} call threw {Describe(outcome)}.");
            Assert.False(outcome.IsSuccess == false, $"The next {dataCall} call was reported as failed: {Describe(outcome)}.");
            AssertEndsWithLoginFailed(outcome, $"The next {dataCall} call");
            Assert.Equal(loginsBefore, handler.AuthCount);
            Assert.Equal(requestsBefore, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_WhoseProactiveReLoginFailsForGood_DoesNotRetryWithoutABearerToken(DataCall dataCall)
        {
            // The bearer token is within the proactive refresh buffer of expiring, so the call logs in again before its
            // request. The refresh token has expired, so that is a full login, and it fails for good as above. The proactive
            // re-login is best-effort and its failure is logged and swallowed; the call must then neither go on without a
            // bearer token nor report the records as failed.
            using var handler = new AuthFailureDigHandler(AuthJsonWithExpiredRefreshToken(TimeSpan.FromMinutes(30)))
            {
                Data = AuthFailureDigHandler.Behaviour.Succeed,
                LaterAuth = AuthFailureDigHandler.Behaviour.SucceedWithoutJson,
            };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            Assert.True(handler.AuthCount >= 2, $"No proactive re-login was attempted (logins: {handler.AuthCount}); the test's premise does not hold.");
            var nullReferenceRetries = logCapture.Events.Count(logEvent => logEvent.Contains(nameof(NullReferenceException)) || logEvent.Contains("Object reference not set"));
            Assert.True(nullReferenceRetries == 0, $"The {dataCall} call went on without a bearer token and retried a NullReferenceException ({nullReferenceRetries} log event(s); outcome: {Describe(outcome)}).");
            Assert.False(outcome.IsSuccess == false, $"The {dataCall} call was reported as failed: {Describe(outcome)}.");
            AssertEndsWithLoginFailed(outcome, $"The {dataCall} call whose proactive re-login failed");
            Assert.Equal(0, handler.DataCount);
        }

        /// <summary>
        /// A scripted DIG API. The first login succeeds with the authentication result it is given; later logins and the data
        /// calls do as their <see cref="Behaviour"/> says.
        /// </summary>
        sealed class AuthFailureDigHandler : HttpMessageHandler
        {
            public enum Behaviour
            {
                /// <summary>Answers successfully.</summary>
                Succeed,
                /// <summary>Answers HTTP 401, which the token-expiry policy answers with a re-login.</summary>
                Unauthorized,
                /// <summary>Answers HTTP 200 with a body that isn't JSON, as a gateway's page can be.</summary>
                SucceedWithoutJson,
            }

            readonly string authJson;
            int authCount;
            int dataCount;

            public AuthFailureDigHandler(string authJson)
            {
                this.authJson = authJson;
            }

            public Behaviour LaterAuth { get; init; } = Behaviour.Succeed;
            public Behaviour Data { get; init; } = Behaviour.Succeed;

            public int AuthCount => Volatile.Read(ref authCount);
            public int DataCount => Volatile.Read(ref dataCount);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    // The refresh token given out has expired, so the helper never asks for a refresh.
                    return Task.FromResult(Respond(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected refresh\"]}"));
                }
                if (path.Contains("authenticate"))
                {
                    if (Interlocked.Increment(ref authCount) == 1)
                    {
                        return Task.FromResult(Respond(HttpStatusCode.OK, authJson));
                    }
                    return Task.FromResult(RespondAs(LaterAuth, authJson));
                }
                if (path.Contains("/records") || path.Contains("/invalidrecords"))
                {
                    Interlocked.Increment(ref dataCount);
                    var successBody = path.Contains("/invalidrecords")
                        ? "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}"
                        : "{\"data\":\"11111111-1111-1111-1111-111111111111\"}";
                    return Task.FromResult(RespondAs(Data, successBody));
                }
                return Task.FromResult(Respond(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}"));
            }

            static HttpResponseMessage RespondAs(Behaviour behaviour, string successBody) => behaviour switch
            {
                Behaviour.Succeed => Respond(HttpStatusCode.OK, successBody),
                Behaviour.Unauthorized => Respond(HttpStatusCode.Unauthorized, "{\"Error\":[\"Token expired\"]}"),
                Behaviour.SucceedWithoutJson => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>OK</body></html>", Encoding.UTF8, "text/html") },
                _ => throw new ArgumentOutOfRangeException(nameof(behaviour)),
            };

            static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
