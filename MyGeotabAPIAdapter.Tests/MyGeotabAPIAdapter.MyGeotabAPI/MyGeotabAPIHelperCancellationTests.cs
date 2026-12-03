using Geotab.Checkmate;
using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using ExceptionEvent = Geotab.Checkmate.ObjectModel.Exceptions.ExceptionEvent;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering how the <see cref="MyGeotabAPIHelper"/>'s MyGeotab calls end when their caller
    /// cancels them, as the MyGeotab API Adapter does when it stops. The MyGeotab retry policies allow an effectively
    /// unlimited number of attempts, so only the caller's token can end them, and the cancellation must come out as itself
    /// rather than wrapped as a loss of connectivity.
    /// </summary>
    public class MyGeotabAPIHelperCancellationTests
    {
        [Fact(Timeout = 60000)]
        public async Task AuthenticateMyGeotabApiAsync_CancelledWhileRetrying_ThrowsOperationCanceledAndStopsRetrying()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var myGeotabHost = new ClosingHost();
            var helper = new MyGeotabAPIHelper(new ExceptionHelper());
            using var cancellationTokenSource = new CancellationTokenSource();

            var authentication = helper.AuthenticateMyGeotabApiAsync("user", "password", "database", myGeotabHost.Server, cancellationToken: cancellationTokenSource.Token);

            // Cancel once the first attempt has failed, so that the cancellation lands in the retry's wait (1 second before the
            // first retry).
            await myGeotabHost.FirstConnection.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
            Assert.False(authentication.IsCompleted, $"The login ended before it was cancelled, instead of retrying: {authentication.Exception?.GetBaseException().Message}");
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => authentication.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);

            // No attempt after the cancellation.
            int connectionsAtCancellation = myGeotabHost.ConnectionCount;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            Assert.Equal(connectionsAtCancellation, myGeotabHost.ConnectionCount);
        }

        [Fact(Timeout = 30000)]
        public async Task GetVersionInformationAsync_CancelledDuringTheCall_ThrowsOperationCanceled()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var callStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var myGeotabAPI = new Mock<IApi>();
            myGeotabAPI.Setup(api => api.CallAsync<VersionInformation>("GetVersionInformation", It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, object _, CancellationToken token) =>
                {
                    // A MyGeotab call that never returns.
                    callStarted.TrySetResult(token);
                    await Task.Delay(Timeout.Infinite, token);
                    return new VersionInformation();
                });
            var helper = new MyGeotabAPIHelper(new ExceptionHelper()) { MyGeotabAPI = myGeotabAPI.Object };
            using var cancellationTokenSource = new CancellationTokenSource();

            var versionInformation = helper.GetVersionInformationAsync(cancellationToken: cancellationTokenSource.Token);
            var callToken = await callStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => versionInformation.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.True(callToken.IsCancellationRequested, "The MyGeotab call was not cancelled with its caller.");
        }

        // A timeout reported by the MyGeotab server: retried on the staggered schedule, 1 second before the first retry and
        // 10 seconds before the second.
        static readonly string ServerTimeout = FakeMyGeotabServer.Error("TimeoutException", "Operation timed out on the server.");

        /// <summary>
        /// The helper's reads that take their caller's token, for the theories below: Get, and each GetFeed overload for each
        /// entity type the helper sends its own search for (DutyStatusLog, ExceptionEvent, Trip) and for any other (Device),
        /// since each of those is a call of its own in the helper.
        /// </summary>
        public static TheoryData<string> CancellableReads => new(ReadCalls);

        /// <summary>
        /// Every call of the helper that takes its caller's token: the reads above, Add and Set.
        /// </summary>
        public static TheoryData<string> CancellableCalls => new([.. ReadCalls, "Add", "Set"]);

        static readonly string[] ReadCalls =
        [
            "Get",
            "GetFeedFromDate:DutyStatusLog", "GetFeedFromDate:ExceptionEvent", "GetFeedFromDate:Trip", "GetFeedFromDate:Device",
            "GetFeedFromVersion:DutyStatusLog", "GetFeedFromVersion:ExceptionEvent", "GetFeedFromVersion:Trip", "GetFeedFromVersion:Device",
        ];

        static string MethodOf(string call) => call.StartsWith("GetFeed", StringComparison.Ordinal) ? "GetFeed" : call;

        static Task StartCallAsync(MyGeotabAPIHelper helper, string call, CancellationToken cancellationToken)
        {
            const int Timeout = MyGeotabAPIHelper.MinTimeoutSeconds;
            if (call.StartsWith("GetFeed", StringComparison.Ordinal))
            {
                var parts = call.Split(':');
                var fromDate = parts[0] == "GetFeedFromDate";
                return parts[1] switch
                {
                    nameof(DutyStatusLog) => fromDate ? helper.GetFeedAsync<DutyStatusLog>(DateTime.UtcNow, 10, Timeout, cancellationToken) : helper.GetFeedAsync<DutyStatusLog>(1L, 10, Timeout, cancellationToken),
                    nameof(ExceptionEvent) => fromDate ? helper.GetFeedAsync<ExceptionEvent>(DateTime.UtcNow, 10, Timeout, cancellationToken) : helper.GetFeedAsync<ExceptionEvent>(1L, 10, Timeout, cancellationToken),
                    nameof(Trip) => fromDate ? helper.GetFeedAsync<Trip>(DateTime.UtcNow, 10, Timeout, cancellationToken) : helper.GetFeedAsync<Trip>(1L, 10, Timeout, cancellationToken),
                    nameof(Device) => fromDate ? helper.GetFeedAsync<Device>(DateTime.UtcNow, 10, Timeout, cancellationToken) : helper.GetFeedAsync<Device>(1L, 10, Timeout, cancellationToken),
                    _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
                };
            }
            return call switch
            {
                "Get" => helper.GetAsync<Device>(new DeviceSearch(), Timeout, cancellationToken),
                "Add" => helper.AddAsync(new Device { Name = "device" }, Timeout, cancellationToken),
                "Set" => helper.SetAsync(new Device { Id = Id.Create("b1"), Name = "device" }, Timeout, cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
            };
        }

        /// <summary>
        /// Each call, retrying while MyGeotab times out, cancelled by its caller in the 10-second wait before its third attempt:
        /// the wait must end at once with an <see cref="OperationCanceledException"/>, not one wrapped as a loss of connectivity,
        /// and no attempt may follow. Before, the calls gave the retry policy no token, so the wait ran to its end and the
        /// retries went on.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(CancellableCalls))]
        public async Task Call_CancelledWhileWaitingToRetry_ThrowsOperationCanceledAtOnceAndStopsRetrying(string call)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var method = MethodOf(call);
            var server = new FakeMyGeotabServer().Reply(method, ServerTimeout);
            var helper = server.CreateHelper();
            using var cancellationTokenSource = new CancellationTokenSource();

            var running = StartCallAsync(helper, call, cancellationTokenSource.Token);
            await MyGeotabRetryWaitStopTests.WaitForRequestCountAsync(server, method, 2, TimeSpan.FromSeconds(20), cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            Assert.False(running.IsCompleted, $"The call ended before it was cancelled, instead of retrying: {running.Exception?.GetBaseException().Message}");
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.False(exception is TimeoutException, "The call was still running 2 seconds after its caller cancelled it: the wait before the retry went on.");
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(2, server.RequestCountFor(method));
        }

        /// <summary>
        /// A call whose caller's token is already cancelled makes no request.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(CancellableCalls))]
        public async Task Call_AlreadyCancelled_ThrowsOperationCanceledWithoutARequest(string call)
        {
            var server = new FakeMyGeotabServer().Reply(MethodOf(call), ServerTimeout);
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => StartCallAsync(helper, call, new CancellationToken(true)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(0, server.RequestCount);
        }

        /// <summary>
        /// A read (Get, GetFeed) cancelled by its caller while its request is in flight: the request is cancelled with it, and
        /// the call ends at once with an <see cref="OperationCanceledException"/>, with no further attempt.
        /// </summary>
        [Theory(Timeout = 30000)]
        [MemberData(nameof(CancellableReads))]
        public async Task Read_CancelledDuringItsRequest_CancelsTheRequest(string call)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var method = MethodOf(call);
            var server = new FakeMyGeotabServer().Reply(method, FakeMyGeotabServer.Hang);
            var helper = server.CreateHelper();
            using var cancellationTokenSource = new CancellationTokenSource();

            var running = StartCallAsync(helper, call, cancellationTokenSource.Token);
            await MyGeotabRetryWaitStopTests.WaitForRequestCountAsync(server, method, 1, TimeSpan.FromSeconds(10), cancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.False(exception is TimeoutException, "The read was still running 2 seconds after its caller cancelled it: its request was not cancelled.");
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken);
            Assert.Equal(1, server.RequestCountFor(method));
        }

        /// <summary>
        /// A write (Add, Set) cancelled by its caller while its request is in flight: the request is not cancelled, since
        /// MyGeotab may already have applied it, and the call completes when the request succeeds.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData("Add")]
        [InlineData("Set")]
        public async Task Write_CancelledDuringItsRequest_LeavesTheRequestToFinish(string call)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (helper, requestStarted, reply, requestCount) = CreateHelperWithHeldWrite();
            using var cancellationTokenSource = new CancellationTokenSource();

            var running = StartCallAsync(helper, call, cancellationTokenSource.Token);
            var requestToken = await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await cancellationTokenSource.CancelAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);

            Assert.False(requestToken.IsCancellationRequested, "The write's request was cancelled with its caller.");
            Assert.False(running.IsCompleted, "The write ended before its request did.");
            reply.SetResult(null);
            await running.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.Equal(1, requestCount());
        }

        /// <summary>
        /// A write (Add, Set) cancelled by its caller while its request is in flight, whose request then fails as one the
        /// helper retries: the call ends with an <see cref="OperationCanceledException"/>, with no retry.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData("Add")]
        [InlineData("Set")]
        public async Task Write_CancelledDuringItsRequest_ThatThenFails_ThrowsOperationCanceledWithoutARetry(string call)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var (helper, requestStarted, reply, requestCount) = CreateHelperWithHeldWrite();
            using var cancellationTokenSource = new CancellationTokenSource();

            var running = StartCallAsync(helper, call, cancellationTokenSource.Token);
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await cancellationTokenSource.CancelAsync();
            reply.SetResult(new TimeoutException("The operation has timed out."));

            var exception = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken);
            Assert.Equal(1, requestCount());
        }

        /// <summary>
        /// A helper whose MyGeotab API client holds each Add or Set request of a <see cref="Device"/> until the test completes
        /// <c>Reply</c>: with <c>null</c> for success, or with an exception for the request to throw. <c>RequestStarted</c>
        /// gives the request's token.
        /// </summary>
        static (MyGeotabAPIHelper Helper, TaskCompletionSource<CancellationToken> RequestStarted, TaskCompletionSource<Exception> Reply, Func<int> RequestCount) CreateHelperWithHeldWrite()
        {
            var requestStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestCount = 0;
            async Task HoldAsync(CancellationToken token)
            {
                Interlocked.Increment(ref requestCount);
                requestStarted.TrySetResult(token);
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the test's own completion source, which the test completes.
                var failure = await reply.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
                if (failure != null)
                {
                    throw failure;
                }
            }
            var myGeotabAPI = new Mock<IApi>();
            myGeotabAPI.Setup(api => api.CallAsync<Id>("Add", typeof(Device), It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, Type _, object _, CancellationToken token) => { await HoldAsync(token); return Id.Create("b1"); });
            myGeotabAPI.Setup(api => api.CallAsync<Device>("Set", typeof(Device), It.IsAny<object>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, Type _, object _, CancellationToken token) => { await HoldAsync(token); return null; });
            var helper = new MyGeotabAPIHelper(new ExceptionHelper()) { MyGeotabAPI = myGeotabAPI.Object };
            return (helper, requestStarted, reply, () => Volatile.Read(ref requestCount));
        }

        /// <summary>
        /// A loopback host that the MyGeotab API is pointed at. It closes every connection at once, so each login attempt
        /// fails, and counts the connections.
        /// </summary>
        internal sealed class ClosingHost : IDisposable
        {
            readonly TcpListener listener = new(IPAddress.Loopback, 0);
            readonly CancellationTokenSource stop = new();
            int connectionCount;

            public ClosingHost()
            {
                listener.Start();
                _ = AcceptAsync();
            }

            public string Server => $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

            public int ConnectionCount => Volatile.Read(ref connectionCount);

            public TaskCompletionSource FirstConnection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task AcceptAsync()
            {
                try
                {
                    while (true)
                    {
                        var socket = await listener.AcceptSocketAsync(stop.Token);
                        Interlocked.Increment(ref connectionCount);
                        socket.Dispose();
                        FirstConnection.TrySetResult();
                    }
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
                stop.Dispose();
            }
        }
    }
}
