using Geotab.Checkmate.ObjectModel;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests covering the warning lines the MyGeotab retry policies log when the <see cref="MyGeotabAPIHelper"/> retries a
    /// MyGeotab call. Each retry line names the timeout of the call being retried ("Geotab API call timeout was ..."), which
    /// is the call's own timeout, whichever method made the call and whatever timeout an earlier call on the same helper had.
    /// A call that its caller has cancelled logs no retry lines: the cancellation ends it. A call whose own timeout expires
    /// while its caller's token is still live is retried and logged as usual. The calls go through the real MyGeotab API
    /// client to a <see cref="FakeMyGeotabServer"/>. The class shares its collection with
    /// <see cref="MyGeotabAPIHelperTimeoutRetryTests"/>, which runs on its own, because the lines are captured through the
    /// helper's logger, which other test classes use too.
    /// </summary>
    [Collection(nameof(MyGeotabAPIHelperTimeoutRetryTestCollection))]
    public class MyGeotabAPIHelperRetryLogTests
    {
        const string ResilienceHelperMarker = "MyGeotabAPIResilienceHelper";
        const string RetryLineMarker = "MyGeotabAPIResilienceHelper caught exception of type";
        const string OverLimitErrorType = "OverLimitException";
        const string OverLimitErrorMessage = "API calls quota exceeded. Maximum admitted 10 per 1m.";

        [Theory(Timeout = 30000)]
        // Each method family with a timeout of its own, none of them the 30-second minimum.
        [InlineData("Get", "Get", "[]", 31)]
        [InlineData("GetFeedFromVersion", "GetFeed", "{\"data\":[],\"toVersion\":\"0000000000000001\"}", 32)]
        [InlineData("GetFeedFromDate", "GetFeed", "{\"data\":[],\"toVersion\":\"0000000000000001\"}", 33)]
        [InlineData("Add", "Add", "\"b1\"", 34)]
        [InlineData("Set", "Set", "null", 35)]
        [InlineData("GetVersionInformation", "GetVersionInformation", "{}", 36)]
        public async Task Call_RetriedOnce_RetryLineLogsTheCallsTimeout(string methodFamily, string requestMethod, string resultJson, int timeoutSeconds)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply(requestMethod, FakeMyGeotabServer.Error(OverLimitErrorType, OverLimitErrorMessage), FakeMyGeotabServer.Result(resultJson));
            var helper = server.CreateHelper();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            await CallAsync(helper, methodFamily, timeoutSeconds).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.Equal(2, server.RequestCountFor(requestMethod));
            var retryLine = Assert.Single(retryLines);
            Assert.Contains($"Geotab API call timeout was {TimeSpan.FromSeconds(timeoutSeconds)}.", retryLine);
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLine);
        }

        [Fact(Timeout = 30000)]
        public async Task AuthenticateMyGeotabApiAsync_RetriedOnce_RetryLineLogsTheCallsTimeout()
        {
            // Every login attempt fails (the host closes each connection). Once the first retry line is logged, the caller
            // cancels the login.
            var cancellationToken = TestContext.Current.CancellationToken;
            const int RequestTimeoutSeconds = 37;
            using var myGeotabHost = new MyGeotabAPIHelperCancellationTests.ClosingHost();
            var helper = new MyGeotabAPIHelper(new ExceptionHelper());
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            var authentication = helper.AuthenticateMyGeotabApiAsync("user", "password", "database", myGeotabHost.Server, RequestTimeoutSeconds, cancellationTokenSource.Token);
            var retryLine = await WaitForFirstRetryLineAsync(capture, authentication, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => authentication.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.Contains($"Geotab API call timeout was {TimeSpan.FromSeconds(RequestTimeoutSeconds)}.", retryLine);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
        }

        [Fact(Timeout = 30000)]
        public async Task TwoCallsWithDifferentTimeoutsOnOneHelper_EachRetryLineLogsItsOwnCallsTimeout()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var overLimit = FakeMyGeotabServer.Error(OverLimitErrorType, OverLimitErrorMessage);
            var result = FakeMyGeotabServer.Result("[]");
            var server = new FakeMyGeotabServer().Reply("Get", overLimit, result, overLimit, result);
            var helper = server.CreateHelper();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            await helper.GetAsync<Device>(new DeviceSearch(), 31, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await helper.GetAsync<Device>(new DeviceSearch(), 45, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.Equal(4, server.RequestCountFor("Get"));
            Assert.Equal(2, retryLines.Count);
            Assert.Contains($"Geotab API call timeout was {TimeSpan.FromSeconds(31)}.", retryLines[0]);
            Assert.Contains($"Geotab API call timeout was {TimeSpan.FromSeconds(45)}.", retryLines[1]);
        }

        [Fact(Timeout = 30000)]
        public async Task GetVersionInformationAsync_CancelledByItsCallerDuringAHungAttempt_ThrowsOperationCanceledAndLogsNoRetry()
        {
            // As when the adapter stops while a version check is waiting for MyGeotab. The client's own request timeout is
            // longer than the test, so only the caller's cancellation ends the attempt.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("GetVersionInformation", FakeMyGeotabServer.Hang);
            var helper = server.CreateHelper(clientTimeoutMilliseconds: 300000);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            var versionInformation = helper.GetVersionInformationAsync(MyGeotabAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token);
            await WaitForRequestAsync(server, "GetVersionInformation", versionInformation, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => versionInformation.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(1, server.RequestCountFor("GetVersionInformation"));
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        [Theory(Timeout = 30000)]
        [InlineData("Get")]
        [InlineData("GetFeedFromDate")]
        [InlineData("GetFeedFromVersion")]
        public async Task Read_CancelledByItsCallerDuringAHungAttempt_ThrowsOperationCanceledAndLogsNoRetry(string call)
        {
            // As when the adapter stops while a data feed, a cache update or a look-up is waiting for MyGeotab. The client's own
            // request timeout is longer than the test, so only the caller's cancellation ends the attempt.
            var cancellationToken = TestContext.Current.CancellationToken;
            var method = call == "Get" ? "Get" : "GetFeed";
            var server = new FakeMyGeotabServer().Reply(method, FakeMyGeotabServer.Hang);
            var helper = server.CreateHelper(clientTimeoutMilliseconds: 300000);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            Task read = call switch
            {
                "Get" => helper.GetAsync<Device>(new DeviceSearch(), MyGeotabAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token),
                "GetFeedFromDate" => helper.GetFeedAsync<Device>(DateTime.UtcNow, 10, MyGeotabAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token),
                _ => helper.GetFeedAsync<Device>(1L, 10, MyGeotabAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token),
            };
            await WaitForRequestAsync(server, method, read, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => read.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(1, server.RequestCountFor(method));
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        [Fact(Timeout = 90000)]
        public async Task GetVersionInformationAsync_CallTimesOutWhileItsCallersTokenIsLive_IsRetriedAndLogged()
        {
            // The call's own timeout (30 seconds, the minimum) ends the first, unanswered attempt; the caller's token is
            // never cancelled. The client's own request timeout is longer than the call's.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("GetVersionInformation", FakeMyGeotabServer.Hang, FakeMyGeotabServer.Result("{}"));
            var helper = server.CreateHelper(clientTimeoutMilliseconds: 300000);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            var versionInformation = await helper.GetVersionInformationAsync(MyGeotabAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token).WaitAsync(TimeSpan.FromSeconds(75), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.NotNull(versionInformation);
            Assert.Equal(2, server.RequestCountFor("GetVersionInformation"));
            var retryLine = Assert.Single(retryLines);
            Assert.Contains($"Geotab API call timeout was {TimeSpan.FromSeconds(MyGeotabAPIHelper.MinTimeoutSeconds)}.", retryLine);
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLine);
        }

        static Task CallAsync(MyGeotabAPIHelper helper, string methodFamily, int timeoutSeconds) => methodFamily switch
        {
            "Get" => helper.GetAsync<Device>(new DeviceSearch(), timeoutSeconds),
            "GetFeedFromVersion" => helper.GetFeedAsync<Device>((long?)0, MyGeotabAPIHelper.GetFeedResultLimitDeviceConst, timeoutSeconds),
            "GetFeedFromDate" => helper.GetFeedAsync<Device>((DateTime?)DateTime.UtcNow, MyGeotabAPIHelper.GetFeedResultLimitDeviceConst, timeoutSeconds),
            "Add" => helper.AddAsync(Device.FromSerialNumber("G9A000000010"), timeoutSeconds),
            "Set" => helper.SetAsync(new Device { Id = Id.Create("b1"), Name = "Device" }, timeoutSeconds),
            "GetVersionInformation" => helper.GetVersionInformationAsync(timeoutSeconds),
            _ => throw new ArgumentOutOfRangeException(nameof(methodFamily), methodFamily, null)
        };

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

        static async Task<string> WaitForFirstRetryLineAsync(LogLineCapture capture, Task call, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                var retryLine = capture.Lines.FirstOrDefault(line => line.Contains(RetryLineMarker));
                if (retryLine != null)
                {
                    return retryLine;
                }
                Assert.False(call.IsCompleted, $"The call ended before it was retried: {call.Exception?.GetBaseException().Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
            WriteLines(capture);
            throw new Xunit.Sdk.XunitException("No retry line was logged within 20 seconds.");
        }

        static async Task WaitForRequestAsync(FakeMyGeotabServer server, string requestMethod, Task call, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (server.RequestCountFor(requestMethod) == 0)
            {
                Assert.False(call.IsCompleted, $"The call ended before its request reached the server: {call.Exception?.GetBaseException().Message}");
                Assert.True(DateTime.UtcNow < deadline, $"No {requestMethod} request reached the server within 10 seconds.");
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
            // Let the request settle into its wait for the reply.
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }
}
