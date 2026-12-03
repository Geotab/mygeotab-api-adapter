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
    [CollectionDefinition(nameof(MyGeotabAPIHelperTimeoutRetryTestCollection), DisableParallelization = true)]
    public class MyGeotabAPIHelperTimeoutRetryTestCollection
    {
    }

    /// <summary>
    /// Tests covering which retry schedule the <see cref="MyGeotabAPIHelper"/> applies to a MyGeotab call that times out or
    /// that the MyGeotab server answers with an error. The calls go through the real MyGeotab API client to a
    /// <see cref="FakeMyGeotabServer"/>, so the exceptions the retry policies see are the ones the client really throws.
    /// Every timeout, whether the client's own, the helper's call timeout or one the server reports, gets the staggered
    /// schedule (1 second before the first retry, 10 seconds before the second, and longer after that); a
    /// ServiceUnavailableException gets a retry every second. The policies log one line per retry, naming the exception
    /// and the wait before the retry; that line is how the tests tell the schedules apart. The class runs on its own
    /// because the lines are captured through the helper's logger, which other test classes use too.
    /// </summary>
    [Collection(nameof(MyGeotabAPIHelperTimeoutRetryTestCollection))]
    public class MyGeotabAPIHelperTimeoutRetryTests
    {
        const string RetryLineMarker = "MyGeotabAPIResilienceHelper caught exception of type";
        const string StaggeredSecondWait = "00:00:10";
        const string ServiceUnavailableSecondWait = "00:00:01";

        [Fact(Timeout = 150000)]
        public async Task GetAsync_ClientTimesOutTwice_RetriesOnTheStaggeredSchedule()
        {
            // The MyGeotab API client's own request timeout (2 seconds) ends each unanswered request, well before the
            // helper's 30-second call timeout. The client throws a TimeoutException.
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Hang, FakeMyGeotabServer.Hang, FakeMyGeotabServer.Result("[]"));

            await AssertRetriedTwiceThenSucceedsAsync(server, clientTimeoutMilliseconds: 2000, StaggeredSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 150000)]
        public async Task GetAsync_CallTimesOutTwice_RetriesOnTheStaggeredSchedule()
        {
            // The helper's own call timeout (30 seconds, the minimum) ends each unanswered request, well before the MyGeotab
            // API client's 5-minute request timeout. The retry policies see a TaskCanceledException.
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Hang, FakeMyGeotabServer.Hang, FakeMyGeotabServer.Result("[]"));

            await AssertRetriedTwiceThenSucceedsAsync(server, clientTimeoutMilliseconds: 300000, StaggeredSecondWait, TestContext.Current.CancellationToken);
        }

        [Theory(Timeout = 60000)]
        // A timeout reported by the server, with the text of a default TimeoutException.
        [InlineData("TimeoutException", "The operation has timed out.", StaggeredSecondWait)]
        [InlineData("TimeoutException", "Operation timed out on the server.", StaggeredSecondWait)]
        [InlineData("OverLimitException", "API calls quota exceeded. Maximum admitted 10 per 1m.", StaggeredSecondWait)]
        [InlineData("ServiceUnavailableException", "Service temporarily unavailable", ServiceUnavailableSecondWait)]
        public async Task GetAsync_ServerReportsErrorTwice_RetriesOnItsSchedule(string errorType, string errorMessage, string expectedSecondWait)
        {
            var error = FakeMyGeotabServer.Error(errorType, errorMessage);
            var server = new FakeMyGeotabServer().Reply("Get", error, error, FakeMyGeotabServer.Result("[]"));

            await AssertRetriedTwiceThenSucceedsAsync(server, clientTimeoutMilliseconds: 30000, expectedSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 30000)]
        public async Task GetAsync_ServerReportsArgumentException_IsNotRetried()
        {
            // A bad request fails the same way on every attempt.
            var cancellationToken = TestContext.Current.CancellationToken;
            var server = new FakeMyGeotabServer().Reply("Get", FakeMyGeotabServer.Error("ArgumentException", "Invalid search."));
            var helper = server.CreateHelper();

            var exception = await Record.ExceptionAsync(() => helper.GetAsync<Device>(new DeviceSearch(), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));

            Assert.False(exception is TimeoutException, $"GetAsync was still running after 10 seconds and {server.RequestCount} MyGeotab request(s): the error is being retried.");
            Assert.IsType<ArgumentException>(exception);
            Assert.Equal(1, server.RequestCount);
        }

        static async Task AssertRetriedTwiceThenSucceedsAsync(FakeMyGeotabServer server, int clientTimeoutMilliseconds, string expectedSecondWait, CancellationToken cancellationToken)
        {
            var helper = server.CreateHelper(clientTimeoutMilliseconds);
            using var capture = new LogLineCapture(typeof(MyGeotabAPIHelper), typeof(ExceptionHelper));

            var devices = await helper.GetAsync<Device>(new DeviceSearch(), MyGeotabAPIHelper.MinTimeoutSeconds).WaitAsync(TimeSpan.FromSeconds(120), cancellationToken);

            foreach (var line in capture.Lines)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            Assert.Empty(devices);
            Assert.Equal(3, server.RequestCountFor("Get"));
            List<string> retryLines = capture.Lines.Where(line => line.Contains(RetryLineMarker)).ToList();
            Assert.Equal(2, retryLines.Count);
            // Both schedules wait 1 second before the first retry; they differ before the second.
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {expectedSecondWait} (attempt 2 of", retryLines[1]);
        }
    }
}
