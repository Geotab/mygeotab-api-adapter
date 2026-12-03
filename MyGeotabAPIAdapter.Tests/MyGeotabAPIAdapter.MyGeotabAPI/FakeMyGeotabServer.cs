using Geotab.Checkmate;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A fake MyGeotab server behind the real MyGeotab API client: an <see cref="HttpMessageHandler"/> that answers each
    /// JSON-RPC request by its method (for example "Add" or "Get") with the replies set for that method, in order, repeating
    /// the last one. Replies are built with <see cref="Result"/> and <see cref="Error"/>, in the format the MyGeotab server
    /// uses, so the exception a caller sees is the one the client really throws; <see cref="HttpError"/> gives a reply an HTTP
    /// error status instead. Requests are counted per method.
    /// </summary>
    internal sealed class FakeMyGeotabServer : HttpMessageHandler
    {
        readonly object sync = new();
        readonly Dictionary<string, Queue<string>> repliesByMethod = new();
        readonly Dictionary<string, int> requestCountByMethod = new();
        readonly Dictionary<string, List<string>> requestBodiesByMethod = new();

        /// <summary>
        /// Sets the replies to requests for the given method: one reply per request, in order, the last one repeating.
        /// </summary>
        public FakeMyGeotabServer Reply(string method, params string[] replies)
        {
            lock (sync)
            {
                repliesByMethod[method] = new Queue<string>(replies);
            }
            return this;
        }

        /// <summary>
        /// A reply that never comes: the request waits until the client cancels it (its own timeout, or its caller's).
        /// </summary>
        public const string Hang = "<hang>";

        /// <summary>
        /// A successful JSON-RPC reply whose result is the given JSON (for example "\"b1\"" for an Id).
        /// </summary>
        public static string Result(string resultJson) => "{\"result\":" + resultJson + ",\"jsonrpc\":\"2.0\"}";

        /// <summary>
        /// A JSON-RPC error reply of the given server error type (for example "DuplicateException") and message.
        /// </summary>
        public static string Error(string errorType, string errorMessage) =>
            "{\"error\":{\"message\":\"" + errorMessage + "\",\"code\":-32000,\"data\":{\"id\":\"00000000-0000-0000-0000-000000000000\",\"type\":\"" + errorType + "\",\"requestIndex\":0},"
            + "\"name\":\"JSONRPCError\",\"errors\":[{\"message\":\"" + errorMessage + "\",\"name\":\"" + errorType + "\"}]},\"jsonrpc\":\"2.0\",\"requestIndex\":\"0\"}";

        // Marks a reply built with HttpError; every other reply is sent with HTTP status 200 as a JSON body.
        const string HttpErrorPrefix = "<http-status:";

        /// <summary>
        /// A reply with the given HTTP status (for example 502 Bad Gateway) and the given text/html body, such as an error page
        /// from the infrastructure in front of the MyGeotab server.
        /// </summary>
        public static string HttpError(HttpStatusCode statusCode, string htmlBody) => HttpErrorPrefix + (int)statusCode + ">" + htmlBody;

        public int RequestCount
        {
            get
            {
                lock (sync)
                {
                    int count = 0;
                    foreach (var methodCount in requestCountByMethod.Values)
                    {
                        count += methodCount;
                    }
                    return count;
                }
            }
        }

        public int RequestCountFor(string method)
        {
            lock (sync)
            {
                return requestCountByMethod.TryGetValue(method, out var count) ? count : 0;
            }
        }

        /// <summary>
        /// The JSON bodies of the requests received for the given method, in order.
        /// </summary>
        public IReadOnlyList<string> RequestBodiesFor(string method)
        {
            lock (sync)
            {
                return requestBodiesByMethod.TryGetValue(method, out var bodies) ? bodies.ToArray() : Array.Empty<string>();
            }
        }

        /// <summary>
        /// Creates a <see cref="MyGeotabAPIHelper"/> whose MyGeotab API client sends its requests to this server. A session id
        /// is supplied, so the client makes each call directly, without authenticating first. The client's own request
        /// timeout is <paramref name="clientTimeoutMilliseconds"/>.
        /// </summary>
        public MyGeotabAPIHelper CreateHelper(int clientTimeoutMilliseconds = 30000)
        {
            var myGeotabAPI = new API("user@example.com", null, "session-id", "database", "localhost", clientTimeoutMilliseconds, this, null);
            return new MyGeotabAPIHelper(new ExceptionHelper()) { MyGeotabAPI = myGeotabAPI };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            string method;
            using (var requestJson = JsonDocument.Parse(requestBody))
            {
                method = requestJson.RootElement.GetProperty("method").GetString()!;
            }

            string reply;
            lock (sync)
            {
                requestCountByMethod[method] = RequestCountFor(method) + 1;
                if (!requestBodiesByMethod.TryGetValue(method, out var bodies))
                {
                    requestBodiesByMethod[method] = bodies = new List<string>();
                }
                bodies.Add(requestBody);
                if (!repliesByMethod.TryGetValue(method, out var replies) || replies.Count == 0)
                {
                    throw new InvalidOperationException($"The fake MyGeotab server has no reply set for method '{method}'.");
                }
                reply = replies.Count > 1 ? replies.Dequeue() : replies.Peek();
            }
            if (reply == Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (reply.StartsWith(HttpErrorPrefix, StringComparison.Ordinal))
            {
                int statusEnd = reply.IndexOf('>');
                var statusCode = (HttpStatusCode)int.Parse(reply.Substring(HttpErrorPrefix.Length, statusEnd - HttpErrorPrefix.Length));
                return new HttpResponseMessage(statusCode) { Content = new StringContent(reply.Substring(statusEnd + 1), Encoding.UTF8, "text/html") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}
