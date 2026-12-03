using System;
using System.Collections.Concurrent;
using System.Globalization;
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
    /// DIG's API declares the invalid record set's NextResultKey, CurrentResultKey, TotalNumberOfInvalidRecords and
    /// CurrentNumberOfInvalidRecords as 64-bit integers (OpenAPI <c>integer</c>, <c>format: int64</c>). These tests check that
    /// <see cref="DIGAPIHelper.GetInvalidRecordsAsync"/> reads an answer whose values are beyond the 32-bit range, as DIG may
    /// send them, rather than failing it: a failed read would leave the cursor where it is, so every later call would get
    /// the same answer and fail again, and invalid records would stop being retrieved.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class DIGAPIHelperInvalidRecordsCursorTests
    {
        const string Endpoint = "https://dig.test.local";

        // How long a call may take to end. A successful call makes one request.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(8);

        static string Iso(DateTime dateTime) => dateTime.ToString("o", CultureInfo.InvariantCulture);

        static readonly string LongLivedAuthJson =
            "{\"data\":{\"authenticated\":true," +
            "\"bearerToken\":{\"tokenString\":\"bearer-1\",\"expires\":\"" + Iso(DateTime.UtcNow.AddHours(10)) + "\"}," +
            "\"refreshToken\":{\"tokenString\":\"refresh-1\",\"expires\":\"" + Iso(DateTime.UtcNow.AddHours(20)) + "\"}}}";

        /// <summary>
        /// DIG's example answer from its API description, with the four values replaced. Written with DIG's own property
        /// names and letter case.
        /// </summary>
        static string InvalidRecordsAnswer(string nextResultKey, string currentResultKey, string totalNumberOfInvalidRecords, string currentNumberOfInvalidRecords) =>
            "{\"Error\":[],\"Data\":{" +
            "\"NextResultKey\":" + nextResultKey + "," +
            "\"CurrentResultKey\":" + currentResultKey + "," +
            "\"TotalNumberOfInvalidRecords\":" + totalNumberOfInvalidRecords + "," +
            "\"CurrentNumberOfInvalidRecords\":" + currentNumberOfInvalidRecords + "," +
            "\"InvalidRecords\":[{\"BaseRecord\":{\"SerialNo\":\"2396122106100\",\"Type\":\"GenericStatusRecord\",\"DateTime\":\"2021-02-10T01:00:00.500Z\",\"Code\":7,\"Value\":0}," +
            "\"Cause\":\"Reason message was rejected\",\"TimeStamp\":\"2021-02-10T02:00:00Z\",\"UserId\":\"dig@geo.tab\"}]}}";

        public static TheoryData<string, string, string, string> ValuesBeyondInt32()
        {
            return new TheoryData<string, string, string, string>
            {
                // NextResultKey, CurrentResultKey, TotalNumberOfInvalidRecords, CurrentNumberOfInvalidRecords
                { "2147483648", "2147483647", "16545", "1" },                              // the first key past int.MaxValue
                { "4294967296", "4294967295", "3000000000", "1" },                         // past uint.MaxValue, and a total past int.MaxValue
                { "4294967296", "4294967295", "3000000000", "2147483648" },                // a page count past int.MaxValue, which no request can ask for, but the spec allows
                { "9223372036854775807", "9223372036854775806", "9223372036854775807", "1" }, // long.MaxValue, the most DIG can send
            };
        }

        [Theory(Timeout = 30000)]
        [MemberData(nameof(ValuesBeyondInt32))]
        public async Task GetInvalidRecordsAsync_ReadsValuesBeyondTheInt32Range(string nextResultKey, string currentResultKey, string totalNumberOfInvalidRecords, string currentNumberOfInvalidRecords)
        {
            var handler = new InvalidRecordsDigHandler(LongLivedAuthJson, InvalidRecordsAnswer(nextResultKey, currentResultKey, totalNumberOfInvalidRecords, currentNumberOfInvalidRecords));
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            var result = await helper.GetInvalidRecordsAsync(cancellationToken: TestContext.Current.CancellationToken)
                .WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, $"GetInvalidRecordsAsync failed: {result.ErrorSource}: {result.ErrorMessage}");
            Assert.Equal(nextResultKey, result.NextResultKey?.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(currentResultKey, result.CurrentResultKey?.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(totalNumberOfInvalidRecords, result.TotalNumberOfInvalidRecords.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(currentNumberOfInvalidRecords, result.CurrentNumberOfInvalidRecords.ToString(CultureInfo.InvariantCulture));
            Assert.Single(result.InvalidRecords);
            Assert.Equal(1, handler.DataCount);
        }

        /// <summary>
        /// A cursor beyond the 32-bit range, as the adapter stored it from DIG's last answer, is sent back as it is: the
        /// request that resumes retrieval carries the whole key.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData(2147483648L)]
        [InlineData(4294967296L)]
        [InlineData(long.MaxValue)]
        public async Task GetInvalidRecordsAsync_SendsAKeyBeyondTheInt32RangeInFull(long nextResultKey)
        {
            var handler = new InvalidRecordsDigHandler(LongLivedAuthJson, InvalidRecordsAnswer("null", "null", "0", "0"));
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: new HttpClient(handler));
            await helper.AuthenticateDIGAPIAsync(Endpoint, "user", "pass", cancellationToken: TestContext.Current.CancellationToken);

            var result = await helper.GetInvalidRecordsAsync(nextResultKey, cancellationToken: TestContext.Current.CancellationToken)
                .WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, $"GetInvalidRecordsAsync failed: {result.ErrorSource}: {result.ErrorMessage}");
            var requestUri = Assert.Single(handler.DataRequestUris);
            Assert.Contains("NextResultKey=" + nextResultKey.ToString(CultureInfo.InvariantCulture), requestUri.Query);
        }

        /// <summary>
        /// Answers authentication with <c>authJson</c> and every invalid record retrieval with <c>invalidRecordsJson</c>,
        /// recording each retrieval's request URI.
        /// </summary>
        sealed class InvalidRecordsDigHandler : HttpMessageHandler
        {
            readonly string authJson;
            readonly string invalidRecordsJson;
            int dataCount;

            public InvalidRecordsDigHandler(string authJson, string invalidRecordsJson)
            {
                this.authJson = authJson;
                this.invalidRecordsJson = invalidRecordsJson;
            }

            public int DataCount => Volatile.Read(ref dataCount);

            public ConcurrentQueue<Uri> DataRequestUris { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.Contains("refresh-token"))
                {
                    return Task.FromResult(Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"no refresh expected\"]}"));
                }
                if (path.Contains("authenticate"))
                {
                    return Task.FromResult(Json(HttpStatusCode.OK, authJson));
                }
                if (path.Contains("/invalidrecords"))
                {
                    Interlocked.Increment(ref dataCount);
                    DataRequestUris.Enqueue(request.RequestUri);
                    return Task.FromResult(Json(HttpStatusCode.OK, invalidRecordsJson));
                }
                return Task.FromResult(Json(HttpStatusCode.InternalServerError, "{\"Error\":[\"unexpected path\"]}"));
            }

            static HttpResponseMessage Json(HttpStatusCode status, string body)
            {
                var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
                content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                return new HttpResponseMessage(status) { Content = content };
            }
        }
    }
}
