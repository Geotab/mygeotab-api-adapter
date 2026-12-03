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
using MyGeotabAPIAdapter.Logging;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    [CollectionDefinition(nameof(DIGAPIHelperTimeoutRetryTestCollection), DisableParallelization = true)]
    public class DIGAPIHelperTimeoutRetryTestCollection
    {
    }

    /// <summary>
    /// Tests covering which retry schedule the <see cref="DIGAPIHelper"/> applies to a DIG API request that times out or that the
    /// DIG API answers with an error, and the warning lines the retry policies log. The requests go through a real
    /// <see cref="HttpClient"/> to a scripted handler, so the exceptions the retry policies see are the ones the client really
    /// throws. A request that times out gets the staggered schedule (1 second before the first retry, 10 seconds before the
    /// second, and longer after that); a ServiceUnavailable answer gets a retry every second. Each retry line names the
    /// request's time limit, the HTTP client's timeout. A call its caller has cancelled logs no retry lines. The class runs on
    /// its own because the lines are captured through the helper's logger, which other test classes use too.
    /// </summary>
    [Collection(nameof(DIGAPIHelperTimeoutRetryTestCollection))]
    public class DIGAPIHelperTimeoutRetryTests
    {
        const string Endpoint = "https://dig.test.local";
        const string ResilienceHelperMarker = "DIGAPIResilienceHelper";
        const string RetryLineMarker = "DIGAPIResilienceHelper caught exception:";
        const string StaggeredSecondWait = "00:00:10";
        const string ServiceUnavailableSecondWait = "00:00:01";

        // How long to wait for something the handler is about to see.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        static LogLineCapture CaptureHelperLines() => new(typeof(DIGAPIHelper), typeof(DIGExceptionHelper), typeof(ExceptionHelper));

        static List<string> RetryLines(LogLineCapture capture)
        {
            WriteLines(capture);
            return capture.Lines.Where(line => line.Contains(RetryLineMarker)).ToList();
        }

        static void WriteLines(LogLineCapture capture)
        {
            foreach (var line in capture.Lines)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
        }

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(SequencedDigHandler handler, TimeSpan clientTimeout, CancellationToken cancellationToken)
        {
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler) { Timeout = clientTimeout });
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: cancellationToken);
            return helper;
        }

        static Task<PostRecordsResult> PostAsync(DIGAPIHelper helper, CancellationToken cancellationToken, CancellationToken requestCancellationToken)
        {
            return helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken, requestCancellationToken);
        }

        [Fact(Timeout = 60000)]
        public async Task PostRecordsAsync_RequestTimesOutTwice_RetriesOnTheStaggeredSchedule_AndLogsTheRequestTimeout()
        {
            // The HTTP client's timeout (2 seconds) ends each unanswered request; the client throws a TaskCanceledException.
            var cancellationToken = TestContext.Current.CancellationToken;
            var clientTimeout = TimeSpan.FromSeconds(2);
            using var handler = new SequencedDigHandler(SequencedDigHandler.Behaviour.Hold, SequencedDigHandler.Behaviour.Hold, SequencedDigHandler.Behaviour.Succeed);
            var helper = await CreateAuthenticatedHelperAsync(handler, clientTimeout, cancellationToken);
            using var capture = CaptureHelperLines();

            var result = await PostAsync(helper, cancellationToken, cancellationToken).WaitAsync(TimeSpan.FromSeconds(40), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(3, handler.RecordsCount);
            Assert.Equal(2, retryLines.Count);
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {StaggeredSecondWait} (attempt 2 of", retryLines[1]);
            Assert.All(retryLines, retryLine => Assert.Contains($"DIG API request timeout was {clientTimeout}.", retryLine));
        }

        [Fact(Timeout = 30000)]
        public async Task PostRecordsAsync_ServiceUnavailableTwice_RetriesEverySecond()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var clientTimeout = TimeSpan.FromSeconds(100);
            using var handler = new SequencedDigHandler(SequencedDigHandler.Behaviour.ServiceUnavailable, SequencedDigHandler.Behaviour.ServiceUnavailable, SequencedDigHandler.Behaviour.Succeed);
            var helper = await CreateAuthenticatedHelperAsync(handler, clientTimeout, cancellationToken);
            using var capture = CaptureHelperLines();

            var result = await PostAsync(helper, cancellationToken, cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(3, handler.RecordsCount);
            Assert.Equal(2, retryLines.Count);
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {ServiceUnavailableSecondWait} (attempt 2 of", retryLines[1]);
            Assert.All(retryLines, retryLine => Assert.Contains($"DIG API request timeout was {clientTimeout}.", retryLine));
        }

        [Fact(Timeout = 30000)]
        public async Task PostRecordsAsync_CancelledByItsCallerDuringARequest_ThrowsOperationCanceled_AndLogsNoWarning()
        {
            // As when the adapter stops while a post is waiting for the DIG API and its grace period ends at once.
            var cancellationToken = TestContext.Current.CancellationToken;
            using var handler = new SequencedDigHandler(SequencedDigHandler.Behaviour.Hold);
            var helper = await CreateAuthenticatedHelperAsync(handler, TimeSpan.FromSeconds(100), cancellationToken);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = CaptureHelperLines();

            var post = PostAsync(helper, cancellationTokenSource.Token, cancellationTokenSource.Token);
            await handler.FirstRecordsRequest.Task.WaitAsync(HandlerTimeout, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => post.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(1, handler.RecordsCount);
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        [Fact(Timeout = 30000)]
        public async Task AuthenticateDIGAPIAsync_CancelledByItsCallerDuringARequest_ThrowsOperationCanceled_AndLogsNoWarning()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var handler = new SequencedDigHandler(SequencedDigHandler.Behaviour.Succeed) { HoldLogins = true };
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = CaptureHelperLines();

            var login = helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationTokenSource.Token);
            await handler.FirstLoginRequest.Task.WaitAsync(HandlerTimeout, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => login.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(1, handler.LoginCount);
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        /// <summary>
        /// Test double for the DIG API: answers logins with long-lived tokens (or holds them, with <see cref="HoldLogins"/>), and
        /// does with each record post the next of the behaviours it was given, the last for every post after it.
        /// </summary>
        sealed class SequencedDigHandler : HttpMessageHandler
        {
            public enum Behaviour
            {
                /// <summary>Answers successfully.</summary>
                Succeed,
                /// <summary>Holds the request until its token is cancelled (the client's timeout, or its caller).</summary>
                Hold,
                /// <summary>Answers HTTP 503 with the DIG API's ServiceUnavailable error.</summary>
                ServiceUnavailable,
            }

            readonly Behaviour[] recordsBehaviours;
            int loginCount;
            int recordsCount;

            public SequencedDigHandler(params Behaviour[] recordsBehaviours)
            {
                this.recordsBehaviours = recordsBehaviours;
            }

            public bool HoldLogins { get; init; }

            public int LoginCount => Volatile.Read(ref loginCount);
            public int RecordsCount => Volatile.Read(ref recordsCount);

            public TaskCompletionSource FirstLoginRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstRecordsRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("authenticate"))
                {
                    Interlocked.Increment(ref loginCount);
                    FirstLoginRequest.TrySetResult();
                    if (HoldLogins)
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    return Json(HttpStatusCode.OK, LongLivedAuthJson());
                }
                if (path.Contains("/records"))
                {
                    var post = Interlocked.Increment(ref recordsCount);
                    FirstRecordsRequest.TrySetResult();
                    switch (recordsBehaviours[Math.Min(post, recordsBehaviours.Length) - 1])
                    {
                        case Behaviour.Hold:
                            await Task.Delay(Timeout.Infinite, cancellationToken);
                            break;
                        case Behaviour.ServiceUnavailable:
                            return Json(HttpStatusCode.ServiceUnavailable, "{\"error\":[\"" + DIGAPIResilienceHelper.DIGConnectionExceptionMessage_ServiceUnavailable + "\"]}");
                    }
                    return Json(HttpStatusCode.OK, "{\"data\":\"11111111-1111-1111-1111-111111111111\"}");
                }
                return Json(HttpStatusCode.InternalServerError, "{\"error\":[\"unexpected path\"]}");
            }

            static string LongLivedAuthJson()
            {
                var now = DateTime.UtcNow;
                static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);
                return "{\"data\":{\"authenticated\":true," +
                       "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(now.AddHours(10)) + "\"}," +
                       "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(now.AddHours(20)) + "\"}}}";
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body) =>
                new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
