using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    [CollectionDefinition(nameof(MyAdminAPIHelperTimeoutRetryTestCollection), DisableParallelization = true)]
    public class MyAdminAPIHelperTimeoutRetryTestCollection
    {
    }

    /// <summary>
    /// Tests covering which retry schedule the <see cref="MyAdminAPIHelper"/> applies to a MyAdmin call that times out or that
    /// MyAdmin answers with an error, and the warning lines the retry policies log. The calls go through the real MyAdmin API
    /// client to a local stand-in for MyAdmin (<see cref="MyAdminStandIn"/>), so the exceptions the retry policies see are the
    /// ones the client really throws. Every timeout, whether the helper's call timeout or one MyAdmin reports (also as a
    /// MyAdminException answer), gets the staggered schedule (1 second before the first retry, 10 seconds before the second,
    /// and longer after that); a ServiceUnavailable answer gets a retry every second. Each retry line names the call's own
    /// timeout. A call its caller has cancelled logs no retry lines. The class runs on its own because the lines are captured
    /// through the helper's logger, which other test classes use too.
    /// </summary>
    [Collection(nameof(MyAdminAPIHelperTimeoutRetryTestCollection))]
    public class MyAdminAPIHelperTimeoutRetryTests
    {
        const string ResilienceHelperMarker = "MyAdminAPIResilienceHelper";
        const string RetryLineMarker = "MyAdminAPIResilienceHelper caught exception of type";
        const string StaggeredSecondWait = "00:00:10";
        const string ServiceUnavailableSecondWait = "00:00:01";

        // How long to wait for something the stand-in is about to see.
        static readonly TimeSpan StandInTimeout = TimeSpan.FromSeconds(10);

        static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static LogLineCapture CaptureHelperLines() => new(typeof(MyAdminAPIHelper), typeof(MyAdminExceptionHelper), typeof(ExceptionHelper));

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

        [Theory(Timeout = 60000)]
        // A timeout MyAdmin reports, with the text of a default TimeoutException, as a TimeoutException answer and as a
        // MyAdminException answer.
        [InlineData("TimeoutException", "The operation has timed out.")]
        [InlineData("MyAdminException", "The operation has timed out.")]
        public async Task GetDeviceDatabaseNamesAsync_MyAdminReportsATimeoutTwice_RetriesOnTheStaggeredSchedule(string errorType, string errorMessage)
        {
            using var standIn = new MyAdminStandIn
            {
                DeviceDatabaseNamesSequence = [MyAdminStandIn.Behaviour.MyAdminError, MyAdminStandIn.Behaviour.MyAdminError, MyAdminStandIn.Behaviour.Succeed],
                ErrorType = errorType,
                ErrorMessage = errorMessage,
            };

            await AssertRetriedTwiceThenSucceedsAsync(standIn, StaggeredSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 60000)]
        public async Task GetDeviceDatabaseNamesAsync_ServiceUnavailableTwice_RetriesEverySecond()
        {
            using var standIn = new MyAdminStandIn
            {
                DeviceDatabaseNamesSequence = [MyAdminStandIn.Behaviour.Status, MyAdminStandIn.Behaviour.Status, MyAdminStandIn.Behaviour.Succeed],
                StatusCode = 503,
                StatusBody = MyAdminAPIResilienceHelper.MyAdminConnectionExceptionMessage_ServiceUnavailable,
            };

            await AssertRetriedTwiceThenSucceedsAsync(standIn, ServiceUnavailableSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 120000)]
        public async Task GetDeviceDatabaseNamesAsync_CallTimesOut_IsRetriedOnTheStaggeredSchedule_AndLogsTheCallsTimeout()
        {
            // The helper's own call timeout (31 seconds, above the 30-second minimum) ends the first, unanswered request, well
            // before the MyAdmin API client's 5-minute request timeout. MyAdmin then fails the second request with an HTTP 500,
            // which the staggered schedule retries. That the wait before the third request is 10 seconds shows that the same
            // policy, the staggered one, retried both failures.
            const int RequestTimeoutSeconds = 31;
            var cancellationToken = TestContext.Current.CancellationToken;
            using var standIn = new MyAdminStandIn
            {
                DeviceDatabaseNamesSequence = [MyAdminStandIn.Behaviour.Hold, MyAdminStandIn.Behaviour.Fail, MyAdminStandIn.Behaviour.Succeed],
            };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var capture = CaptureHelperLines();

            var result = await helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, RequestTimeoutSeconds, cancellationToken).WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.True(result.ApiDeviceDatabaseOwnerShareds != null, result.ErrorMessage);
            Assert.Equal(3, standIn.DataCount);
            Assert.Equal(2, retryLines.Count);
            Assert.Contains("caught exception of type 'TaskCanceledException'", retryLines[0]);
            Assert.Contains($"MyAdmin API call timeout was {TimeSpan.FromSeconds(RequestTimeoutSeconds)}.", retryLines[0]);
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {StaggeredSecondWait} (attempt 2 of", retryLines[1]);
        }

        [Fact(Timeout = 30000)]
        public async Task GetDeviceDatabaseNamesAsync_CancelledByItsCallerDuringARequest_ThrowsOperationCanceled_AndLogsNoWarning()
        {
            // As when the adapter stops while a device database lookup is waiting for MyAdmin: the DIG Adapter passes its stop
            // token as both of the call's tokens.
            var cancellationToken = TestContext.Current.CancellationToken;
            using var standIn = new MyAdminStandIn { DeviceDatabaseNames = MyAdminStandIn.Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = CaptureHelperLines();

            var lookup = helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, MyAdminAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token, cancellationTokenSource.Token);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => lookup.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(1, standIn.DataCount);
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        [Fact(Timeout = 30000)]
        public async Task AuthenticateMyAdminAPIAsync_CancelledByItsCallerDuringARequest_ThrowsOperationCanceled_AndLogsNoWarning()
        {
            // A login the Orchestrator makes while MyAdmin holds the request, cancelled because the adapter stops.
            var cancellationToken = TestContext.Current.CancellationToken;
            using var standIn = new MyAdminStandIn { LaterAuth = MyAdminStandIn.Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var capture = CaptureHelperLines();

            var login = helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", MyAdminAPIHelper.MinTimeoutSeconds, cancellationTokenSource.Token);
            await standIn.SecondAuthRequest.Task.WaitAsync(StandInTimeout, cancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => login.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            // Long enough for a retry's 1-second wait to end, had the call been retried.
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

            WriteLines(capture);
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.Equal(2, standIn.AuthCount);
            Assert.DoesNotContain(capture.Lines, line => line.Contains(ResilienceHelperMarker));
        }

        static async Task AssertRetriedTwiceThenSucceedsAsync(MyAdminStandIn standIn, string expectedSecondWait, CancellationToken cancellationToken)
        {
            const int RequestTimeoutSeconds = 37;
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var capture = CaptureHelperLines();

            var result = await helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, RequestTimeoutSeconds, cancellationToken).WaitAsync(TimeSpan.FromSeconds(40), cancellationToken);

            List<string> retryLines = RetryLines(capture);
            Assert.True(result.ApiDeviceDatabaseOwnerShareds != null, result.ErrorMessage);
            Assert.Equal(3, standIn.DataCount);
            Assert.Equal(2, retryLines.Count);
            // Both schedules wait 1 second before the first retry; they differ before the second.
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {expectedSecondWait} (attempt 2 of", retryLines[1]);
            Assert.All(retryLines, retryLine => Assert.Contains($"MyAdmin API call timeout was {TimeSpan.FromSeconds(RequestTimeoutSeconds)}.", retryLine));
        }
    }
}
