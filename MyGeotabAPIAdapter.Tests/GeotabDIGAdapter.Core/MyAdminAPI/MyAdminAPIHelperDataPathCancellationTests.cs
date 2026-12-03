using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering how the MyAdmin API helper's data-path calls (<see cref="MyAdminAPIHelper.GetDeviceDatabaseNamesAsync"/>
    /// and <see cref="MyAdminAPIHelper.ProvisionDeviceToAccountAsync"/>) end when their caller cancels them, as the DIG Adapter
    /// does when it stops. Their retry policies allow an effectively unlimited number of attempts, so only the caller's
    /// tokens can end them: <c>cancellationToken</c> ends the waits, any further attempt and a re-login, and
    /// <c>requestCancellationToken</c> ends a request already under way. A cancellation must come out as itself: never as a
    /// failure result, which would record the device as failed, and never as a <see cref="MyGeotabAPIAdapter.Exceptions.MyAdminConnectionException"/>.
    /// The helper builds its own MyAdmin client, so the tests point it at a local plain-HTTP stand-in for MyAdmin.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class MyAdminAPIHelperDataPathCancellationTests
    {
        // How long a cancelled call may take to end. It has nothing to wait for but the cancellation.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the stand-in is about to see.
        static readonly TimeSpan StandInTimeout = TimeSpan.FromSeconds(10);

        // How long to watch for another attempt after a cancellation. Every retry policy involved waits at least 1 second
        // before its first retry, so a call that was abandoned rather than cancelled tries again within this window.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        public enum DataCall
        {
            GetDeviceDatabaseNames,
            ProvisionDeviceToAccount,
        }

        static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static Task CallAsync(MyAdminAPIHelper helper, DataCall dataCall, CancellationToken cancellationToken, CancellationToken requestCancellationToken = default)
        {
            return dataCall == DataCall.GetDeviceDatabaseNames
                ? helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, cancellationToken: cancellationToken, requestCancellationToken: requestCancellationToken)
                : helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = "T41337", ProductId = 1 }, cancellationToken: cancellationToken, requestCancellationToken: requestCancellationToken);
        }

        static async Task AssertEndsWithOperationCanceledAsync(Task call, string what, CancellationToken testCancellationToken)
        {
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, testCancellationToken));
            Assert.True(exception is OperationCanceledException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_CancelledDuringARetryWait_ThrowsOperationCanceled_AndStopsRetrying(DataCall dataCall)
        {
            // A provisioning that may have reached MyAdmin is never retried, so the provisioning waits to retry MyAdmin's
            // rate limiting (HTTP 429), which MyAdmin answers before processing a request.
            using var standIn = dataCall == DataCall.ProvisionDeviceToAccount
                ? new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Status, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody }
                : new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Fail };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            int attemptsAtCancellation = standIn.DataCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(attemptsAtCancellation, standIn.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_CancelledBeforeTheFirstAttempt_ThrowsOperationCanceled_WithoutARequest(DataCall dataCall)
        {
            using var standIn = new MyAdminStandIn();
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            await AssertEndsWithOperationCanceledAsync(CallAsync(helper, dataCall, new CancellationToken(canceled: true)), dataCall.ToString(), TestContext.Current.CancellationToken);
            Assert.Equal(0, standIn.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_WhoseRequestIsCancelled_EndsTheRequest_AndIsNotRetried(DataCall dataCall)
        {
            // Only the request's token is cancelled. The retry policy observes it too, so the cancelled request is not
            // retried.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var requestCancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, CancellationToken.None, requestCancellationTokenSource.Token);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await requestCancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, standIn.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_CancelledWhileItsRequestIsUnderWay_LetsTheRequestFinish(DataCall dataCall)
        {
            // The adapter's stop cancels cancellationToken at once and the request's token only when its grace period ends,
            // so that a provisioning MyAdmin may already be carrying out is not cut off. The answer then counts.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SucceedAfterDelay, Delay = TimeSpan.FromSeconds(2) };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await call.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            if (call is Task<ProvisionDeviceResult> provisioning)
            {
                var provisioningResult = await provisioning;
                Assert.True(provisioningResult.IsSuccess, provisioningResult.ErrorMessage);
                Assert.Equal(MyAdminStandIn.ProvisionedSerialNumber, provisioningResult.GeotabSerialNumber);
            }
            else
            {
                var databaseNamesResult = await (Task<GetDeviceDatabaseNamesResult>)call;
                Assert.True(databaseNamesResult.ApiDeviceDatabaseOwnerShareds != null, databaseNamesResult.ErrorMessage);
            }
            Assert.Equal(1, standIn.DataCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_OnAnUnauthenticatedHelper_WithACancelledToken_ThrowsOperationCanceled(DataCall dataCall)
        {
            // A data call can find the helper unauthenticated at a stop, for example when the adapter stops before its first
            // login has succeeded. The caller is stopping, so it gets its cancellation rather than an
            // InvalidOperationException, which the services treat as fatal.
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());

            await AssertEndsWithOperationCanceledAsync(CallAsync(helper, dataCall, new CancellationToken(canceled: true)), dataCall.ToString(), TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 30000)]
        public async Task Login_WithACancelledToken_AfterASuccessfulLogin_LeavesTheHelperAuthenticated()
        {
            using var standIn = new MyAdminStandIn();
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            await AssertEndsWithOperationCanceledAsync(helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: new CancellationToken(canceled: true)), "The login", TestContext.Current.CancellationToken);
            Assert.True(helper.MyAdminAPIIsAuthenticated);
            Assert.Equal(1, standIn.AuthCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_CancelledDuringAReLoginAfterASessionExpiry_ThrowsOperationCanceled_WithoutLoggingAFailure(DataCall dataCall)
        {
            // An expired session makes the session-expiry policy log in again, and MyAdmin fails that login, so it retries.
            // The caller's token must end that login too, and the stop must not be logged as a failed re-authentication.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.Fail };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var logCapture = new DIGStopLogCapture("*");

            var call = CallAsync(helper, dataCall, cancellationTokenSource.Token);
            await standIn.SecondAuthRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            await AssertEndsWithOperationCanceledAsync(call, dataCall.ToString(), TestContext.Current.CancellationToken);
            int loginsAtCancellation = standIn.AuthCount;
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(loginsAtCancellation, standIn.AuthCount);
            Assert.DoesNotContain(logCapture.Events, logEvent => logEvent.StartsWith("Error|"));
        }

        /// <summary>
        /// A plain-HTTP stand-in for the MyAdmin API on the loopback address. The first authentication succeeds unless
        /// <see cref="FirstAuth"/> says otherwise; later ones and the data calls do as their <see cref="Behaviour"/> says.
        /// </summary>
        public sealed class MyAdminStandIn : IDisposable
        {
            public const string ProvisionedSerialNumber = "G9T413370001";

            /// <summary>What MyAdmin answers to a call whose session has expired.</summary>
            const string SessionExpiredBody = "{\"error\":{\"name\":\"SessionExpiredException\",\"message\":\"SessionExpiredException: the session has expired.\",\"errors\":[{\"name\":\"SessionExpiredException\",\"message\":\"SessionExpiredException: the session has expired.\"}]}}";

            /// <summary>What MyAdmin answers to a login whose credentials it rejects, as after the account's password has been changed.</summary>
            const string RejectedLoginBody = "{\"error\":{\"name\":\"UserAuthenticationException\",\"message\":\"UserAuthenticationException: incorrect login credentials.\",\"errors\":[{\"name\":\"UserAuthenticationException\",\"message\":\"UserAuthenticationException: incorrect login credentials.\"}]}}";

            public enum Behaviour
            {
                /// <summary>Answers successfully.</summary>
                Succeed,
                /// <summary>Answers HTTP 500, which the general retry policy retries. A provisioning call doesn't retry it.</summary>
                Fail,
                /// <summary>Answers with a MyAdmin error naming an expired session.</summary>
                SessionExpired,
                /// <summary>Accepts the request and never answers.</summary>
                Hold,
                /// <summary>Answers successfully after <see cref="Delay"/>.</summary>
                SucceedAfterDelay,
                /// <summary>Answers with a MyAdmin error naming a UserAuthenticationException, as MyAdmin answers credentials it rejects. The login does not retry it.</summary>
                RejectLogin,
                /// <summary>Answers with a MyAdmin error naming an expired session after <see cref="Delay"/>.</summary>
                SessionExpiredAfterDelay,
                /// <summary>Holds the request until <see cref="LaterAuthGate"/> completes, then answers successfully.</summary>
                SucceedWhenReleased,
                /// <summary>Answers with a MyAdmin error naming an expired session to a request made with the first authentication's session, then completes <see cref="FirstSessionExpiredAnswer"/>; answers any other successfully.</summary>
                SessionExpiredForFirstSession,
                /// <summary>Reads the request and closes the connection without answering.</summary>
                CloseAfterRequest,
                /// <summary>Answers with <see cref="StatusCode"/> and <see cref="StatusBody"/>, as the infrastructure in front of MyAdmin, or MyAdmin's rate limiting, does.</summary>
                Status,
                /// <summary>Answers with a JSON-RPC error in MyAdmin's real shape, naming <see cref="ErrorType"/> with <see cref="ErrorMessage"/>.</summary>
                MyAdminError,
                /// <summary>Answers a ProvisionDeviceToAccount call with a failed result carrying <see cref="ProvisionedSerialNumber"/> and <see cref="ErrorMessage"/>, as MyAdmin does when its gateway reports that provisioning the device it has created failed.</summary>
                FailedResult,
                /// <summary>Answers as <see cref="Status"/> does, after <see cref="Delay"/>.</summary>
                StatusAfterDelay,
            }

            /// <summary>The body of MyAdmin's real HTTP 429 answer.</summary>
            public const string RateLimitBody = "API calls quota exceeded! Maximum admitted 10 per 1m.";

            readonly TcpListener listener = new(IPAddress.Loopback, 0);
            readonly CancellationTokenSource stop = new();
            readonly List<Socket> connections = new();
            int authCount;
            int dataCount;
            string firstSessionId;
            string lastAuthSessionId;
            string lastDataRequestBody;

            public MyAdminStandIn()
            {
                listener.Start();
                _ = AcceptAsync();
            }

            /// <summary>What the first authentication does.</summary>
            public Behaviour FirstAuth { get; init; } = Behaviour.Succeed;

            /// <summary>What authentications after the first do. Settable, so that a test can change it between logins.</summary>
            public Behaviour LaterAuth { get; set; } = Behaviour.Succeed;

            /// <summary>What the data calls do. Settable, so that a test can change it between calls.</summary>
            public Behaviour Data { get; set; } = Behaviour.Succeed;

            /// <summary>What GetDeviceDatabaseNames calls do, when it differs from <see cref="Data"/>. Settable, so that a test can change it between calls.</summary>
            public Behaviour? DeviceDatabaseNames { get; set; }

            /// <summary>
            /// What each GetDeviceDatabaseNames call does in turn, when set: the first call does the first behaviour, and so on,
            /// and every call after the last does the last. It takes precedence over <see cref="DeviceDatabaseNames"/>.
            /// </summary>
            public Behaviour[] DeviceDatabaseNamesSequence { get; init; }

            public TimeSpan Delay { get; init; }

            public string Endpoint => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v2/MyAdminApi.ashx";

            public int AuthCount => Volatile.Read(ref authCount);
            public int DataCount => Volatile.Read(ref dataCount);

            public TaskCompletionSource SecondAuthRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstDataRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource LaterAuthGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource FirstSessionExpiredAnswer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>The session the latest authentication request was given.</summary>
            public string LastAuthSessionId => Volatile.Read(ref lastAuthSessionId);

            /// <summary>The body of the latest data request.</summary>
            public string LastDataRequestBody => Volatile.Read(ref lastDataRequestBody);

            /// <summary>
            /// What the first ProvisionDevicesBulk call does, when it differs from <see cref="Data"/>. Like MyAdmin, the
            /// stand-in carries out every bulk provisioning it receives, whether or not its client is still waiting for the
            /// answer, so <see cref="DataCount"/> counts the batches provisioned.
            /// </summary>
            public Behaviour? FirstBulkProvisioning { get; init; }

            /// <summary>
            /// What the first ProvisionDeviceToAccount call does, when it differs from <see cref="Data"/>.
            /// </summary>
            public Behaviour? FirstProvisioning { get; init; }

            /// <summary>The HTTP status code of a <see cref="Behaviour.Status"/> answer.</summary>
            public int StatusCode { get; init; } = 500;

            /// <summary>The body of a <see cref="Behaviour.Status"/> answer.</summary>
            public string StatusBody { get; init; } = string.Empty;

            /// <summary>The exception type a <see cref="Behaviour.MyAdminError"/> answer names.</summary>
            public string ErrorType { get; init; } = "MyAdminException";

            /// <summary>The message of a <see cref="Behaviour.MyAdminError"/> answer. It must need no JSON escaping.</summary>
            public string ErrorMessage { get; init; } = "Error provisioning devices";

            int provisioningCount;

            int deviceDatabaseNamesCount;

            int bulkSerialNumberCount;

            // One successful result per device the call's quantity asks for, each with a serial number of its own.
            string BuildBulkProvisioningResult(string body)
            {
                var quantity = int.Parse(System.Text.RegularExpressions.Regex.Match(body, "\"quantity\"\\s*:\\s*(\\d+)").Groups[1].Value);
                var results = new List<string>();
                for (int i = 0; i < quantity; i++)
                {
                    results.Add("{\"isSuccess\":true,\"serialNo\":\"G9B" + Interlocked.Increment(ref bulkSerialNumberCount).ToString("D9") + "\",\"error\":null}");
                }
                return "[" + string.Join(",", results) + "]";
            }

            async Task AcceptAsync()
            {
                try
                {
                    while (true)
                    {
                        var socket = await listener.AcceptSocketAsync(stop.Token);
                        lock (connections)
                        {
                            connections.Add(socket);
                        }
                        _ = ServeAsync(socket);
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
            }

            async Task ServeAsync(Socket socket)
            {
                try
                {
                    using var stream = new NetworkStream(socket, ownsSocket: false);
                    while (true)
                    {
                        var body = await ReadRequestBodyAsync(stream);
                        if (body == null)
                        {
                            return;
                        }

                        Behaviour behaviour;
                        string result;
                        if (body.Contains("\"Authenticate\"", StringComparison.Ordinal))
                        {
                            var sessionId = Guid.NewGuid().ToString();
                            if (Interlocked.Increment(ref authCount) == 1)
                            {
                                Volatile.Write(ref firstSessionId, sessionId);
                                behaviour = FirstAuth;
                            }
                            else
                            {
                                SecondAuthRequest.TrySetResult();
                                behaviour = LaterAuth;
                            }
                            Volatile.Write(ref lastAuthSessionId, sessionId);
                            result = "{\"userId\":\"" + Guid.NewGuid() + "\",\"sessionId\":\"" + sessionId + "\"}";
                        }
                        else if (body.Contains("\"ProvisionDevicesBulk\"", StringComparison.Ordinal))
                        {
                            var bulkProvisioningNumber = Interlocked.Increment(ref dataCount);
                            FirstDataRequest.TrySetResult();
                            behaviour = bulkProvisioningNumber == 1 ? FirstBulkProvisioning ?? Data : Data;
                            result = BuildBulkProvisioningResult(body);
                        }
                        else
                        {
                            Volatile.Write(ref lastDataRequestBody, body);
                            Interlocked.Increment(ref dataCount);
                            FirstDataRequest.TrySetResult();
                            var isProvisioning = body.Contains("ProvisionDeviceToAccount", StringComparison.Ordinal);
                            behaviour = isProvisioning ? Data : DeviceDatabaseNames ?? Data;
                            if (!isProvisioning && DeviceDatabaseNamesSequence is { Length: > 0 } sequence)
                            {
                                behaviour = sequence[Math.Min(Interlocked.Increment(ref deviceDatabaseNamesCount), sequence.Length) - 1];
                            }
                            if (body.Contains("\"ProvisionDeviceToAccount\"", StringComparison.Ordinal) && Interlocked.Increment(ref provisioningCount) == 1)
                            {
                                behaviour = FirstProvisioning ?? behaviour;
                            }
                            result = isProvisioning
                                ? "{\"isSuccess\":true,\"serialNo\":\"" + ProvisionedSerialNumber + "\",\"error\":null}"
                                : "[]";
                        }

                        switch (behaviour)
                        {
                            case Behaviour.Hold:
                                await Task.Delay(Timeout.Infinite, stop.Token);
                                return;
                            case Behaviour.SucceedAfterDelay:
                                await Task.Delay(Delay, stop.Token);
                                await WriteResponseAsync(stream, 200, "{\"result\":" + result + "}");
                                break;
                            case Behaviour.Fail:
                                await WriteResponseAsync(stream, 500, "{\"error\":{\"message\":\"Simulated failure\"}}");
                                break;
                            case Behaviour.RejectLogin:
                                await WriteResponseAsync(stream, 200, RejectedLoginBody);
                                break;
                            case Behaviour.SessionExpiredAfterDelay:
                                await Task.Delay(Delay, stop.Token);
                                await WriteResponseAsync(stream, 200, SessionExpiredBody);
                                break;
                            case Behaviour.SessionExpired:
                                await WriteResponseAsync(stream, 200, SessionExpiredBody);
                                break;
                            case Behaviour.SucceedWhenReleased:
                                await LaterAuthGate.Task.WaitAsync(stop.Token);
                                await WriteResponseAsync(stream, 200, "{\"result\":" + result + "}");
                                break;
                            case Behaviour.SessionExpiredForFirstSession when body.Contains(Volatile.Read(ref firstSessionId), StringComparison.OrdinalIgnoreCase):
                                await WriteResponseAsync(stream, 200, SessionExpiredBody);
                                FirstSessionExpiredAnswer.TrySetResult();
                                break;
                            case Behaviour.CloseAfterRequest:
                                socket.Close();
                                return;
                            case Behaviour.Status:
                                await WriteResponseAsync(stream, StatusCode, StatusBody);
                                break;
                            case Behaviour.StatusAfterDelay:
                                await Task.Delay(Delay, stop.Token);
                                await WriteResponseAsync(stream, StatusCode, StatusBody);
                                break;
                            case Behaviour.MyAdminError:
                                await WriteResponseAsync(stream, 200, "{\"error\":{\"name\":\"JSONRPCError\",\"message\":\"" + ErrorType + ": " + ErrorMessage + "\",\"errors\":[{\"name\":\"" + ErrorType + "\",\"message\":\"" + ErrorType + ": " + ErrorMessage + "\"}]}}");
                                break;
                            case Behaviour.FailedResult:
                                await WriteResponseAsync(stream, 200, "{\"result\":{\"isSuccess\":false,\"serialNo\":\"" + ProvisionedSerialNumber + "\",\"error\":\"" + ErrorMessage + "\"}}");
                                break;
                            default:
                                await WriteResponseAsync(stream, 200, "{\"result\":" + result + "}");
                                break;
                        }
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException or System.IO.IOException)
                {
                }
            }

            /// <summary>
            /// Reads one HTTP request and returns its body, or null once the client has closed the connection.
            /// </summary>
            static async Task<string> ReadRequestBodyAsync(NetworkStream stream)
            {
                var buffer = new List<byte>();
                var oneByte = new byte[1];
                while (true)
                {
                    if (await stream.ReadAsync(oneByte) == 0)
                    {
                        return null;
                    }
                    buffer.Add(oneByte[0]);
                    var count = buffer.Count;
                    if (count >= 4 && buffer[count - 4] == '\r' && buffer[count - 3] == '\n' && buffer[count - 2] == '\r' && buffer[count - 1] == '\n')
                    {
                        break;
                    }
                }
                var headers = Encoding.ASCII.GetString(buffer.ToArray());
                var contentLength = 0;
                var chunked = false;
                foreach (var line in headers.Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                    }
                    else if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && line.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        chunked = true;
                    }
                }
                if (!chunked)
                {
                    var body = await ReadBytesAsync(stream, contentLength);
                    return body == null ? null : Encoding.UTF8.GetString(body);
                }

                // The client sends its requests in chunks: each a hexadecimal size line and that many bytes, ending with a
                // chunk of size zero and an empty line.
                var chunkedBody = new List<byte>();
                while (true)
                {
                    var sizeLine = await ReadLineAsync(stream);
                    if (sizeLine == null)
                    {
                        return null;
                    }
                    var size = Convert.ToInt32(sizeLine.Split(';')[0].Trim(), 16);
                    if (size == 0)
                    {
                        // Trailer lines, if any, end with an empty line.
                        string trailerLine;
                        do
                        {
                            trailerLine = await ReadLineAsync(stream);
                        }
                        while (!string.IsNullOrEmpty(trailerLine));
                        return Encoding.UTF8.GetString(chunkedBody.ToArray());
                    }
                    var chunk = await ReadBytesAsync(stream, size);
                    if (chunk == null || await ReadLineAsync(stream) == null)
                    {
                        return null;
                    }
                    chunkedBody.AddRange(chunk);
                }
            }

            static async Task<byte[]> ReadBytesAsync(NetworkStream stream, int count)
            {
                var bytes = new byte[count];
                var read = 0;
                while (read < count)
                {
                    var n = await stream.ReadAsync(bytes.AsMemory(read));
                    if (n == 0)
                    {
                        return null;
                    }
                    read += n;
                }
                return bytes;
            }

            /// <summary>
            /// Reads one line ending with CRLF and returns it without the line ending, or null once the client has closed the
            /// connection.
            /// </summary>
            static async Task<string> ReadLineAsync(NetworkStream stream)
            {
                var line = new List<byte>();
                var oneByte = new byte[1];
                while (true)
                {
                    if (await stream.ReadAsync(oneByte) == 0)
                    {
                        return null;
                    }
                    if (oneByte[0] == '\n' && line.Count > 0 && line[^1] == '\r')
                    {
                        line.RemoveAt(line.Count - 1);
                        return Encoding.ASCII.GetString(line.ToArray());
                    }
                    line.Add(oneByte[0]);
                }
            }

            static async Task WriteResponseAsync(NetworkStream stream, int status, string json)
            {
                var body = Encoding.UTF8.GetBytes(json);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Internal Server Error")}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(body);
                await stream.FlushAsync();
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
                lock (connections)
                {
                    foreach (var socket in connections)
                    {
                        socket.Dispose();
                    }
                }
                stop.Dispose();
            }
        }
    }
}
