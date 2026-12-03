using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Logging;
using NLog;
using Polly.Timeout;
using Polly.Wrap;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    /// <summary>
    /// Tests covering which retry schedule the DIG API retry policy wraps (<see cref="DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICalls{TException}(DIGExceptionHelper, Logger)"/>
    /// and <see cref="DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication{TException}"/>) apply to the
    /// forms a timeout takes. Every timeout gets the staggered schedule (1 second before the first retry, 10 seconds before the
    /// second), as every other error the policies retry does; only a ServiceUnavailable answer gets a retry every second. The
    /// policies log one line per retry through the logger they are given, which is this class's own.
    /// </summary>
    public class DIGAPIResilienceHelperTimeoutRetryTests
    {
        const string RetryLineMarker = "DIGAPIResilienceHelper caught exception:";
        const string StaggeredSecondWait = "00:00:10";
        const string ServiceUnavailableSecondWait = "00:00:01";
        static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(100);

        readonly Logger logger = LogManager.GetLogger(typeof(DIGAPIResilienceHelperTimeoutRetryTests).FullName);

        public enum Form
        {
            HttpClientTimeout,
            OperationCanceled,
            Timeout,
            TimeoutRejected,
            TimeoutText,
            ServiceUnavailable,
        }

        static Exception CreateException(Form form) => form switch
        {
            // The HTTP client's own timeout.
            Form.HttpClientTimeout => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.", new TimeoutException("A task was canceled.")),
            Form.OperationCanceled => new OperationCanceledException("The operation was canceled."),
            Form.Timeout => new TimeoutException("The request timed out."),
            Form.TimeoutRejected => new TimeoutRejectedException("The delegate executed asynchronously through TimeoutPolicy did not complete within the timeout."),
            // The text of a default TimeoutException, in a DIG API error.
            Form.TimeoutText => new Exception("DIG API returned [500] (InternalServerError): The operation has timed out."),
            Form.ServiceUnavailable => new Exception($"DIG API returned [503] (ServiceUnavailable): {DIGAPIResilienceHelper.DIGConnectionExceptionMessage_ServiceUnavailable}"),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        [Theory(Timeout = 30000)]
        [InlineData(Form.HttpClientTimeout, StaggeredSecondWait)]
        [InlineData(Form.OperationCanceled, StaggeredSecondWait)]
        [InlineData(Form.Timeout, StaggeredSecondWait)]
        [InlineData(Form.TimeoutRejected, StaggeredSecondWait)]
        [InlineData(Form.TimeoutText, StaggeredSecondWait)]
        [InlineData(Form.ServiceUnavailable, ServiceUnavailableSecondWait)]
        public async Task LoginWrap_FailsTwice_RetriesOnItsSchedule(Form form, string expectedSecondWait)
        {
            var policyWrap = DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICalls<Exception>(new DIGExceptionHelper(), logger);

            await AssertRetriedTwiceThenSucceedsAsync(policyWrap, form, expectedSecondWait, TestContext.Current.CancellationToken);
        }

        [Theory(Timeout = 30000)]
        [InlineData(Form.HttpClientTimeout, StaggeredSecondWait)]
        [InlineData(Form.ServiceUnavailable, ServiceUnavailableSecondWait)]
        public async Task DataCallWrap_FailsTwice_RetriesOnItsSchedule(Form form, string expectedSecondWait)
        {
            var policyWrap = DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICallsWithReauthentication<Exception>(new DIGExceptionHelper(), logger, _ => Task.CompletedTask);

            await AssertRetriedTwiceThenSucceedsAsync(policyWrap, form, expectedSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 30000)]
        public async Task ContextWithoutTheRequestTimeout_RetryLineSaysUnknown()
        {
            // A context made without the request's time limit must not make the policy's callback throw: that would end the call.
            var cancellationToken = TestContext.Current.CancellationToken;
            var policyWrap = DIGAPIResilienceHelper.CreateAsyncPolicyWrapForDIGAPICalls<Exception>(new DIGExceptionHelper(), logger);
            using var capture = new LogLineCapture(typeof(DIGAPIResilienceHelperTimeoutRetryTests));
            var methodName = $"Test{Guid.NewGuid():N}";
            int attempts = 0;

            await policyWrap.ExecuteAsync((_, _) => ++attempts == 1 ? throw CreateException(Form.Timeout) : Task.CompletedTask, DIGAPIResilienceHelper.CreateContextWithMethodName(methodName, cancellationToken), cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            var retryLine = Assert.Single(capture.Lines, line => line.Contains(RetryLineMarker) && line.Contains($"[{methodName}]"));
            Assert.Contains("DIG API request timeout was unknown.", retryLine);
            Assert.Equal(2, attempts);
        }

        async Task AssertRetriedTwiceThenSucceedsAsync(AsyncPolicyWrap policyWrap, Form form, string expectedSecondWait, CancellationToken cancellationToken)
        {
            // A method name of the test's own, so that the lines of tests running at the same time are told apart.
            var methodName = $"Test{Guid.NewGuid():N}";
            using var capture = new LogLineCapture(typeof(DIGAPIResilienceHelperTimeoutRetryTests));
            int attempts = 0;

            await policyWrap.ExecuteAsync((_, _) => ++attempts <= 2 ? throw CreateException(form) : Task.CompletedTask, DIGAPIResilienceHelper.CreateContextForDIGAPICall(methodName, RequestTimeout, cancellationToken), cancellationToken).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

            List<string> retryLines = capture.Lines.Where(line => line.Contains(RetryLineMarker) && line.Contains($"[{methodName}]")).ToList();
            foreach (var line in retryLines)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(line);
            }
            Assert.Equal(3, attempts);
            Assert.Equal(2, retryLines.Count);
            // Both schedules wait 1 second before the first retry; they differ before the second.
            Assert.Contains("Retrying in 00:00:01 (attempt 1 of", retryLines[0]);
            Assert.Contains($"Retrying in {expectedSecondWait} (attempt 2 of", retryLines[1]);
            Assert.All(retryLines, retryLine => Assert.Contains($"DIG API request timeout was {RequestTimeout}.", retryLine));
        }
    }
}
