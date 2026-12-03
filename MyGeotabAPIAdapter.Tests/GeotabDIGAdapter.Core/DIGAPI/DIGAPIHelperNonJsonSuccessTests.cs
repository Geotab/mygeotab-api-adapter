using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
    /// Tests covering a successful (2xx) answer to a data call (<see cref="DIGAPIHelper.PostRecordsAsync"/> or
    /// <see cref="DIGAPIHelper.GetInvalidRecordsAsync"/>) whose body is not DIG's answer: not JSON, or JSON without what the
    /// call asked for (a tracking id, or invalid record data). Such an answer comes from something between the adapter and
    /// DIG, a proxy or gateway page, so the records almost certainly did not reach DIG: the call must retry it, as it retries
    /// a timeout, and neither report the records as failed, which moves them to the fail tables, nor as sent, which takes
    /// them off the queue. How the content type counts:
    /// <list type="bullet">
    /// <item>A JSON content type (<c>application/json</c>, <c>text/json</c> or <c>*/*+json</c>, in any letter case): if the
    /// body won't parse, the call fails, as before. If it parses but is not DIG's answer (<c>{}</c>, <c>null</c>, other
    /// JSON), it is retried.</item>
    /// <item>Any other content type, none, or one that can't be read: the body decides. DIG's answer, carrying what the
    /// call asked for (a tracking id, or invalid record data), is used; anything else (a page, an empty body, other JSON) is
    /// retried.</item>
    /// </list>
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperNonJsonSuccessTests
    {
        const string Endpoint = "https://dig.test.local";

        // How long a call may take to end. A call here waits at most the general retry policy's first back-off (1 second).
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(8);

        // How long to wait for something the handler is about to do.
        static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

        // How long to watch for another attempt. The general retry policy waits 1 second before its first retry.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        const string HtmlPage = "<html><body><h1>Gateway</h1><p>Request accepted.</p></body></html>";

        public enum DataCall
        {
            PostRecords,
            GetInvalidRecords,
        }

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        static readonly string LongLivedAuthJson =
            "{\"data\":{\"authenticated\":true," +
            "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(DateTime.UtcNow.AddHours(10)) + "\"}," +
            "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(DateTime.UtcNow.AddHours(20)) + "\"}}}";

        static async Task<DIGAPIHelper> CreateAuthenticatedHelperAsync(NonJsonDigHandler handler)
        {
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        /// <summary>
        /// What a data call ended with: whether it succeeded, its error source and message, and, for a post, its tracking id.
        /// </summary>
        sealed record Outcome(bool IsSuccess, string ErrorSource, string ErrorMessage, Guid? TrackingId);

        static async Task<Outcome> CallAsync(DIGAPIHelper helper, DataCall dataCall, CancellationToken cancellationToken)
        {
            if (dataCall == DataCall.PostRecords)
            {
                var result = await helper.PostRecordsAsync(new List<object> { new { placeholder = "record" } }, cancellationToken: cancellationToken)
                    .WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken);
                return new Outcome(result.IsSuccess, result.ErrorSource.ToString(), result.ErrorMessage, result.TrackingId);
            }
            var invalidRecords = await helper.GetInvalidRecordsAsync(cancellationToken: cancellationToken)
                .WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken);
            return new Outcome(invalidRecords.IsSuccess, invalidRecords.ErrorSource.ToString(), invalidRecords.ErrorMessage, null);
        }

        static void AssertSucceeded(Outcome outcome, DataCall dataCall)
        {
            Assert.True(outcome.IsSuccess, $"{dataCall} failed: {outcome.ErrorSource}: {outcome.ErrorMessage}");
            if (dataCall == DataCall.PostRecords)
            {
                Assert.Equal(NonJsonDigHandler.TrackingId, outcome.TrackingId);
            }
        }

        public static TheoryData<DataCall, string> NotFromDigAnswers()
        {
            var data = new TheoryData<DataCall, string>();
            foreach (var dataCall in new[] { DataCall.PostRecords, DataCall.GetInvalidRecords })
            {
                foreach (var answer in new[] { "html", "plain-text", "xml", "unlabelled-html", "unlabelled-empty", "no-content", "malformed-type-html", "unlabelled-empty-object", "unlabelled-other-json", "plain-text-envelope-without-data" })
                {
                    data.Add(dataCall, answer);
                }
            }
            return data;
        }

        static Func<string, HttpResponseMessage> NotFromDig(string answer) => answer switch
        {
            "html" => _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, HtmlPage, "text/html"),
            "plain-text" => _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, "OK", "text/plain"),
            "xml" => _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, "<result>ok</result>", "application/xml"),
            "unlabelled-html" => _ => NonJsonDigHandler.Unlabelled(HttpStatusCode.OK, HtmlPage),
            "unlabelled-empty" => _ => NonJsonDigHandler.Unlabelled(HttpStatusCode.OK, ""),
            "no-content" => _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            "malformed-type-html" => _ => NonJsonDigHandler.WithRawContentType(HttpStatusCode.OK, HtmlPage, MalformedContentType),
            "unlabelled-empty-object" => _ => NonJsonDigHandler.Unlabelled(HttpStatusCode.OK, "{}"),
            "unlabelled-other-json" => _ => NonJsonDigHandler.Unlabelled(HttpStatusCode.OK, "{\"message\":\"ok\"}"),
            // DIG's envelope, but without what the call asked for: an empty tracking id, or no invalid record data.
            "plain-text-envelope-without-data" => successBody => NonJsonDigHandler.Labelled(HttpStatusCode.OK,
                successBody.Contains("invalidRecords") ? "{\"data\":null,\"error\":[]}" : "{\"data\":\"" + Guid.Empty + "\",\"error\":[]}", "text/plain"),
            _ => throw new ArgumentOutOfRangeException(nameof(answer)),
        };

        // A Content-Type header the typed accessor can't parse, so it reads as none.
        const string MalformedContentType = "text/html; ;; charset";

        [Theory(Timeout = 30000)]
        [MemberData(nameof(NotFromDigAnswers))]
        public async Task DataCall_AnsweredWithASuccessThatIsNotFromDig_IsRetried_AndSucceedsOnTheNextAnswer(DataCall dataCall, string answer)
        {
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, NotFromDig(answer), NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            AssertSucceeded(outcome, dataCall);
            Assert.Equal(2, handler.DataCount);
            Assert.Equal(1, handler.AuthCount);
        }

        public static TheoryData<DataCall, string, string> JsonLabelledAnswersThatAreNotDigsAnswer()
        {
            var data = new TheoryData<DataCall, string, string>();
            foreach (var dataCall in new[] { DataCall.PostRecords, DataCall.GetInvalidRecords })
            {
                foreach (var answer in new[] { "empty-object", "other-json", "null", "envelope-without-data", "error-only-envelope" })
                {
                    data.Add(dataCall, answer, "application/json; charset=utf-8");
                }
                data.Add(dataCall, "empty-object", "text/json");
                data.Add(dataCall, "empty-object", "application/problem+json");
                data.Add(dataCall, "null", "APPLICATION/JSON");
            }
            return data;
        }

        /// <summary>
        /// JSON bodies that parse but are not DIG's answer to the call: they carry no tracking id, or no invalid record data.
        /// </summary>
        static string JsonThatIsNotDigsAnswer(string answer, string successBody) => answer switch
        {
            "empty-object" => "{}",
            "other-json" => "{\"message\":\"ok\"}",
            "null" => "null",
            // DIG's envelope, but without what the call asked for: an empty tracking id, or no invalid record data.
            "envelope-without-data" => successBody.Contains("invalidRecords") ? "{\"data\":null,\"error\":[]}" : "{\"data\":\"" + Guid.Empty + "\",\"error\":[]}",
            // DIG's envelope with only an error in it, under a success status.
            "error-only-envelope" => "{\"error\":[\"Accepted\"]}",
            _ => throw new ArgumentOutOfRangeException(nameof(answer)),
        };

        [Theory(Timeout = 30000)]
        [MemberData(nameof(JsonLabelledAnswersThatAreNotDigsAnswer))]
        public async Task DataCall_AnsweredWithASuccessLabelledJsonThatIsNotDigsAnswer_IsRetried_AndSucceedsOnTheNextAnswer(DataCall dataCall, string answer, string contentType)
        {
            // A JSON body that parses but carries no tracking id (or no invalid record data) is not DIG's answer: DIG answers
            // a post with the batch's tracking id. Counting it as a success would take the batch off the queue with nothing
            // to show it reached DIG, so it is retried like any other answer that did not come from DIG.
            using var handler = new NonJsonDigHandler(
                LongLivedAuthJson,
                successBody => NonJsonDigHandler.Labelled(HttpStatusCode.OK, JsonThatIsNotDigsAnswer(answer, successBody), contentType),
                NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            AssertSucceeded(outcome, dataCall);
            Assert.Equal(2, handler.DataCount);
            Assert.Equal(1, handler.AuthCount);
            var expectedPrefix = $"Warn|DIG API {(dataCall == DataCall.PostRecords ? "PostRecords" : "GetInvalidRecords")} received a successful response that did not come from the DIG API. The request is retried.";
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith(expectedPrefix, StringComparison.Ordinal)
                && logEvent.Contains("'" + contentType + "'", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("The answer is used.", StringComparison.Ordinal));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredWithASuccessLabelledJsonThatIsNotDigsAnswer_RetriesWithAMessageThatOnlyHoldsFixedText(DataCall dataCall)
        {
            // The body and the content type are upstream text and must not reach the message the policy predicates read.
            const string SteeringJson = "{\"message\":\"[400] [401] [403] [413] [429] rate limit Service is unavailable\"}";
            using var handler = new NonJsonDigHandler(
                LongLivedAuthJson,
                _ =>
                {
                    var response = NonJsonDigHandler.Labelled(HttpStatusCode.OK, SteeringJson, "application/json");
                    response.Content.Headers.ContentType!.Parameters.Add(new NameValueHeaderValue("note", "\"[400] rate limit\""));
                    return response;
                },
                NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");
            var stopwatch = Stopwatch.StartNew();

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            stopwatch.Stop();
            AssertSucceeded(outcome, dataCall);
            Assert.Equal(2, handler.DataCount);
            Assert.Equal(1, handler.AuthCount);
            Assert.Equal(0, handler.RefreshCount);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The retry waited {stopwatch.Elapsed}: the rate-limit back-off starts at 10 seconds.");
            var retryLines = logCapture.Events.Where(logEvent => logEvent.Contains("caught exception:", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(retryLines);
            Assert.All(retryLines, line =>
            {
                Assert.Contains("a JSON content type and a body that is not a DIG API answer", line, StringComparison.Ordinal);
                Assert.DoesNotContain("rate limit", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Service is unavailable", line, StringComparison.Ordinal);
                Assert.DoesNotContain("[4", line, StringComparison.Ordinal);
            });
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredOnlyWithJsonSuccessesThatAreNotDigsAnswer_CancelledDuringTheRetryWait_ThrowsOperationCanceled_AndStopsRetrying(DataCall dataCall)
        {
            // The records stay queued while something keeps answering {}: the call neither succeeds nor fails, and the
            // adapter's stop ends it as a cancellation.
            Func<string, HttpResponseMessage> emptyObject = _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, "{}", "application/json");
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, emptyObject, emptyObject);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"{dataCall} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            int attemptsAtCancellation = handler.DataCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(attemptsAtCancellation, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredWithAnHtmlSuccess_LogsTheContentTypeAndTheBody(DataCall dataCall)
        {
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, HtmlPage, "text/html"), NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");

            AssertSucceeded(await CallAsync(helper, dataCall, TestContext.Current.CancellationToken), dataCall);

            // The text the README quotes for operators to search on.
            var expectedPrefix = $"Warn|DIG API {(dataCall == DataCall.PostRecords ? "PostRecords" : "GetInvalidRecords")} received a successful response that did not come from the DIG API. The request is retried.";
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith(expectedPrefix, StringComparison.Ordinal)
                && logEvent.Contains("text/html", StringComparison.Ordinal)
                && logEvent.Contains("<h1>Gateway</h1>", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("The adapter is stopping", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|", StringComparison.Ordinal));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords, "application/json; charset=utf-8")]
        [InlineData(DataCall.PostRecords, "APPLICATION/JSON")]
        [InlineData(DataCall.PostRecords, "text/json")]
        [InlineData(DataCall.PostRecords, "application/problem+json; charset=utf-8")]
        [InlineData(DataCall.PostRecords, null)]
        [InlineData(DataCall.GetInvalidRecords, "application/json; charset=utf-8")]
        [InlineData(DataCall.GetInvalidRecords, "APPLICATION/JSON")]
        [InlineData(DataCall.GetInvalidRecords, null)]
        public async Task DataCall_AnsweredWithJson_LabelledAsJsonOrNotLabelled_SucceedsAtOnce(DataCall dataCall, string contentType)
        {
            Func<string, HttpResponseMessage> answer = successBody => contentType == null
                ? NonJsonDigHandler.Unlabelled(HttpStatusCode.OK, successBody)
                : NonJsonDigHandler.Labelled(HttpStatusCode.OK, successBody, contentType);
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, answer, answer);
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            AssertSucceeded(outcome, dataCall);
            Assert.Equal(1, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords, "text/plain; charset=utf-8")]
        [InlineData(DataCall.PostRecords, "application/octet-stream")]
        [InlineData(DataCall.PostRecords, MalformedContentType)]
        [InlineData(DataCall.GetInvalidRecords, "text/plain; charset=utf-8")]
        [InlineData(DataCall.GetInvalidRecords, MalformedContentType)]
        public async Task DataCall_AnsweredWithDigsAnswerUnderAContentTypeThatIsNotJson_UsesIt_WithAWarning_WithoutARetry(DataCall dataCall, string contentType)
        {
            // If DIG, or something on the way, ever labelled DIG's own answer differently, retrying it would post records
            // DIG has already accepted, again and again. The answer carries what the call asked for, so it is used.
            Func<string, HttpResponseMessage> answer = successBody => NonJsonDigHandler.WithRawContentType(HttpStatusCode.OK, successBody, contentType);
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, answer, answer);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            AssertSucceeded(outcome, dataCall);
            Assert.Equal(1, handler.DataCount);
            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal)
                && logEvent.Contains("The answer is used.", StringComparison.Ordinal)
                && logEvent.Contains(contentType, StringComparison.Ordinal));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredWithAMalformedContentTypeAndAPage_LogsTheHeaderAsSent(DataCall dataCall)
        {
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, _ => NonJsonDigHandler.WithRawContentType(HttpStatusCode.OK, HtmlPage, MalformedContentType), NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");

            AssertSucceeded(await CallAsync(helper, dataCall, TestContext.Current.CancellationToken), dataCall);

            Assert.Contains(logCapture.Events, logEvent => logEvent.StartsWith("Warn|", StringComparison.Ordinal)
                && logEvent.Contains("did not come from the DIG API", StringComparison.Ordinal)
                && logEvent.Contains("'" + MalformedContentType + "'", StringComparison.Ordinal));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords, "application/json", "{\"data\": <oops>")]
        [InlineData(DataCall.PostRecords, "application/problem+json", "{\"data\": <oops>")]
        [InlineData(DataCall.PostRecords, "application/json", "")]
        [InlineData(DataCall.PostRecords, "application/json", "{\"data\":null}")]
        [InlineData(DataCall.PostRecords, "application/json", "{\"data\":\"not-a-guid\"}")]
        [InlineData(DataCall.PostRecords, "application/json", "[]")]
        [InlineData(DataCall.GetInvalidRecords, "application/json", "{\"data\": <oops>")]
        [InlineData(DataCall.GetInvalidRecords, "application/json", "")]
        [InlineData(DataCall.GetInvalidRecords, "application/json", "{\"data\":\"text\"}")]
        public async Task DataCall_AnsweredWithASuccessLabelledJsonThatWontParse_FailsWithoutARetry(DataCall dataCall, string contentType, string body)
        {
            // A body labelled JSON that won't parse into DIG's answer (not JSON, empty, or a value of the wrong type) is taken
            // as a malformed DIG answer, which a retry would only repeat: the call fails, as before.
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, body, contentType), NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            Assert.False(outcome.IsSuccess);
            Assert.Equal(nameof(ErrorSource.Middleware), outcome.ErrorSource);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.DataCount);
        }

        /// <summary>
        /// An invalid-records page whose record at <paramref name="badIndex"/> has a time stamp that won't convert, so the
        /// <see cref="System.Text.Json.JsonException"/>'s path names that index (for example <c>InvalidRecords[401]</c>).
        /// </summary>
        static string InvalidRecordsPageWithABadRecordAt(int badIndex)
        {
            var records = new StringBuilder();
            for (int i = 0; i < badIndex; i++)
            {
                records.Append("{\"baseRecord\":{},\"cause\":\"c\",\"timeStamp\":\"2026-11-13T00:00:00Z\",\"userId\":\"u\"},");
            }
            records.Append("{\"baseRecord\":{},\"cause\":\"c\",\"timeStamp\":null,\"userId\":\"u\"}");
            return "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":" + (badIndex + 1)
                + ",\"currentNumberOfInvalidRecords\":" + (badIndex + 1) + ",\"invalidRecords\":[" + records + "]}}";
        }

        public static TheoryData<DataCall, string> JsonLabelledBodiesThatWontParseWithAPathThatLooksLikeAStatus()
        {
            var data = new TheoryData<DataCall, string>();
            foreach (var answer in new[] { "index-401", "index-403", "index-429" })
            {
                data.Add(DataCall.GetInvalidRecords, answer);
            }
            foreach (var dataCall in new[] { DataCall.PostRecords, DataCall.GetInvalidRecords })
            {
                foreach (var answer in new[] { "property-service-unavailable", "property-rate-limit", "property-401" })
                {
                    data.Add(dataCall, answer);
                }
            }
            return data;
        }

        static string JsonThatWontParseWithAPathThatLooksLikeAStatus(string answer) => answer switch
        {
            "index-401" => InvalidRecordsPageWithABadRecordAt(401),
            "index-403" => InvalidRecordsPageWithABadRecordAt(403),
            "index-429" => InvalidRecordsPageWithABadRecordAt(429),
            "property-service-unavailable" => "{\"Service is unavailable\": <oops>}",
            "property-rate-limit" => "{\"rate limit\": <oops>}",
            "property-401" => "{\"[401]\": <oops>}",
            _ => throw new ArgumentOutOfRangeException(nameof(answer)),
        };

        [Theory(Timeout = 30000)]
        [MemberData(nameof(JsonLabelledBodiesThatWontParseWithAPathThatLooksLikeAStatus))]
        public async Task DataCall_AnsweredWithASuccessLabelledJsonThatWontParse_WhosePathLooksLikeAStatus_FailsWithoutARetry_NotSteeredByThePath(DataCall dataCall, string answer)
        {
            // The JsonException's message carries the JSON path, which is built from the body: an array index ("[401]") or a
            // property name ("rate limit"). It must not reach the retry policies that read the message: "[401]" or "[403]"
            // would start a re-login and a retry, "[429]" or "rate limit" a rate-limit back-off, and "Service is
            // unavailable" a retry every second, of an answer that a retry would only repeat. The call fails, as for any
            // other body labelled JSON that won't parse.
            using var handler = new NonJsonDigHandler(
                LongLivedAuthJson,
                _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, JsonThatWontParseWithAPathThatLooksLikeAStatus(answer), "application/json"),
                NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");
            var stopwatch = Stopwatch.StartNew();

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            stopwatch.Stop();
            Assert.False(outcome.IsSuccess, $"{dataCall} succeeded: the answer was retried.");
            Assert.Equal(nameof(ErrorSource.Middleware), outcome.ErrorSource);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The call took {stopwatch.Elapsed}.");
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.DataCount);
            Assert.Equal(1, handler.AuthCount);
            Assert.Equal(0, handler.RefreshCount);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("detected DIG token expiry", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("caught rate limit", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("caught exception:", StringComparison.Ordinal));
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredWithAnHtmlSuccessCarryingStatusTokens_IsRetriedByTheGeneralPolicy_NotSteeredByTheBody(DataCall dataCall)
        {
            // The body and the content type are upstream text and must not reach the message the policy predicates read:
            // "[401]" would start a re-login, "[429]" or "rate limit" a 10-second rate-limit back-off, and "[400]" would stop
            // every retry and dead-letter the records.
            const string SteeringPage = "<html><body>[400] [401] [403] [413] [429] rate limit Service is unavailable</body></html>";
            using var handler = new NonJsonDigHandler(
                LongLivedAuthJson,
                _ =>
                {
                    var response = NonJsonDigHandler.Labelled(HttpStatusCode.OK, SteeringPage, "text/html");
                    response.Content.Headers.ContentType!.Parameters.Add(new NameValueHeaderValue("note", "\"[400] rate limit\""));
                    return response;
                },
                NonJsonDigHandler.Success);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var logCapture = new DIGStopLogCapture("*");
            var stopwatch = Stopwatch.StartNew();

            var outcome = await CallAsync(helper, dataCall, TestContext.Current.CancellationToken);

            stopwatch.Stop();
            AssertSucceeded(outcome, dataCall);
            Assert.Equal(2, handler.DataCount);
            Assert.Equal(1, handler.AuthCount);
            Assert.Equal(0, handler.RefreshCount);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"The retry waited {stopwatch.Elapsed}: the rate-limit back-off starts at 10 seconds.");
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("caught rate limit", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("token expiry", StringComparison.Ordinal));
            var retryLines = logCapture.Events.Where(logEvent => logEvent.Contains("caught exception:", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(retryLines);
            Assert.All(retryLines, line =>
            {
                Assert.DoesNotContain("rate limit", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Service is unavailable", line, StringComparison.Ordinal);
                Assert.DoesNotContain("[4", line, StringComparison.Ordinal);
            });
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_AnsweredOnlyWithHtmlSuccesses_CancelledDuringTheRetryWait_ThrowsOperationCanceled_AndStopsRetrying(DataCall dataCall)
        {
            // The records stay queued while the gateway keeps answering: the call neither succeeds nor fails, and the
            // adapter's stop ends it as a cancellation.
            Func<string, HttpResponseMessage> html = _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, HtmlPage, "text/html");
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, html, html);
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"{dataCall} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            int attemptsAtCancellation = handler.DataCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(attemptsAtCancellation, handler.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.PostRecords)]
        [InlineData(DataCall.GetInvalidRecords)]
        public async Task DataCall_StoppedWhileItsRequestIsUnderWay_AnsweredWithAPage_ThrowsOperationCanceled_AndDoesNotLogARetry(DataCall dataCall)
        {
            // The adapter's stop cancels the caller's token while the request is on the wire; the page arrives after. The
            // call ends as a cancellation, so the records stay queued, and the warning says that the request is not retried.
            using var handler = new NonJsonDigHandler(LongLivedAuthJson, _ => NonJsonDigHandler.Labelled(HttpStatusCode.OK, HtmlPage, "text/html"), NonJsonDigHandler.Success) { HoldFirstDataRequest = true };
            var helper = await CreateAuthenticatedHelperAsync(handler);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await handler.FirstDataRequest.Task.WaitAsync(HandlerTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();
            handler.ReleaseFirstDataRequest.TrySetResult();

            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"{dataCall} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            Assert.Contains(logCapture.Events, logEvent => logEvent.Contains("The adapter is stopping, so the request is not retried.", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("The request is retried.", StringComparison.Ordinal));
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.Contains("Retrying in", StringComparison.Ordinal));
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.DataCount);
        }

        /// <summary>
        /// Test double for the DIG API. Authentication always succeeds with <c>authJson</c>. The first data request (a record
        /// post or an invalid record retrieval) gets <c>firstAnswer</c> and every later one <c>laterAnswer</c>; each is passed
        /// the body DIG answers that request with.
        /// </summary>
        sealed class NonJsonDigHandler : HttpMessageHandler
        {
            public static readonly Guid TrackingId = new("11111111-1111-1111-1111-111111111111");

            public static readonly Func<string, HttpResponseMessage> Success = successBody => Labelled(HttpStatusCode.OK, successBody, "application/json");

            readonly string authJson;
            readonly Func<string, HttpResponseMessage> firstAnswer;
            readonly Func<string, HttpResponseMessage> laterAnswer;
            int authCount;
            int refreshCount;
            int dataCount;

            public NonJsonDigHandler(string authJson, Func<string, HttpResponseMessage> firstAnswer, Func<string, HttpResponseMessage> laterAnswer)
            {
                this.authJson = authJson;
                this.firstAnswer = firstAnswer;
                this.laterAnswer = laterAnswer;
            }

            public int AuthCount => Volatile.Read(ref authCount);
            public int RefreshCount => Volatile.Read(ref refreshCount);
            public int DataCount => Volatile.Read(ref dataCount);

            public TaskCompletionSource FirstDataRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>When set, the first data request is answered only once <see cref="ReleaseFirstDataRequest"/> completes.</summary>
            public bool HoldFirstDataRequest { get; init; }

            public TaskCompletionSource ReleaseFirstDataRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    Interlocked.Increment(ref refreshCount);
                    return Labelled(HttpStatusCode.InternalServerError, "{\"Error\":[\"no refresh expected\"]}", "application/json");
                }
                if (path.Contains("authenticate"))
                {
                    Interlocked.Increment(ref authCount);
                    return Labelled(HttpStatusCode.OK, authJson, "application/json");
                }
                if (path.Contains("/records") || path.Contains("/invalidrecords"))
                {
                    int attempt = Interlocked.Increment(ref dataCount);
                    FirstDataRequest.TrySetResult();
                    var successBody = path.Contains("/invalidrecords")
                        ? "{\"data\":{\"nextResultKey\":null,\"currentResultKey\":null,\"totalNumberOfInvalidRecords\":0,\"currentNumberOfInvalidRecords\":0,\"invalidRecords\":[]}}"
                        : "{\"data\":\"" + TrackingId + "\"}";
                    if (attempt == 1 && HoldFirstDataRequest)
                    {
                        await ReleaseFirstDataRequest.Task.WaitAsync(cancellationToken);
                    }
                    return attempt == 1 ? firstAnswer(successBody) : laterAnswer(successBody);
                }
                return Labelled(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}", "application/json");
            }

            /// <summary>A response whose Content-Type header is <paramref name="contentType"/>, kept as written.</summary>
            public static HttpResponseMessage Labelled(HttpStatusCode status, string body, string contentType)
            {
                var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                return new HttpResponseMessage(status) { Content = content };
            }

            /// <summary>
            /// A response whose Content-Type header is <paramref name="contentType"/> exactly as written, valid or not, as a
            /// server or proxy may send it.
            /// </summary>
            public static HttpResponseMessage WithRawContentType(HttpStatusCode status, string body, string contentType)
            {
                var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                if (!content.Headers.TryAddWithoutValidation("Content-Type", contentType))
                {
                    throw new InvalidOperationException($"Could not set the Content-Type header to '{contentType}'.");
                }
                return new HttpResponseMessage(status) { Content = content };
            }

            /// <summary>A response without a Content-Type header.</summary>
            public static HttpResponseMessage Unlabelled(HttpStatusCode status, string body) =>
                new(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) };
        }
    }
}
