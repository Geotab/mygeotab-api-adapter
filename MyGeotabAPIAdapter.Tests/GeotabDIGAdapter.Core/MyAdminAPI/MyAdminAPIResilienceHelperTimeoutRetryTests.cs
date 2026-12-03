using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using Polly;
using Polly.Timeout;
using Polly.Wrap;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering which retry schedule the MyAdmin retry policy wraps (<see cref="MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICalls{TException}(IMyAdminExceptionHelper, Logger)"/>
    /// and <see cref="MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication{TException}"/>) apply to
    /// the forms a timeout takes, using exceptions shaped as the MyAdmin API client throws them. These cover the forms that are
    /// too slow to bring about through the client itself, such as its own 5-minute request timeout. Every timeout gets the
    /// staggered schedule (1 second before the first retry, 10 seconds before the second); a ServiceUnavailable answer gets a
    /// retry every second. The policies log one line per retry through the logger they are given, which is this class's own.
    /// </summary>
    public class MyAdminAPIResilienceHelperTimeoutRetryTests
    {
        const string RetryLineMarker = "MyAdminAPIResilienceHelper caught exception of type";
        const string StaggeredSecondWait = "00:00:10";
        const string ServiceUnavailableSecondWait = "00:00:01";
        const int CallTimeoutSeconds = 3600;

        // The MyAdmin API client's own request timeout (5 minutes, whatever the call's timeout).
        const string ClientTimeoutMessage = "Operation 'WebServerInvoker.InvokeJsonRpcCoreAsync' has timed out.";

        readonly Logger logger = LogManager.GetLogger(typeof(MyAdminAPIResilienceHelperTimeoutRetryTests).FullName);

        public enum Form
        {
            ClientTimeout,
            CallTimeout,
            TimeoutRejected,
            MyAdminTimeoutAnswer,
            MyAdminExceptionTimeoutAnswer,
            ServiceUnavailable,
        }

        static Exception CreateException(Form form) => form switch
        {
            Form.ClientTimeout => new TimeoutException(ClientTimeoutMessage),
            // The helper's call timeout cancels the request.
            Form.CallTimeout => new TaskCanceledException("A task was canceled."),
            Form.TimeoutRejected => new TimeoutRejectedException("The delegate executed asynchronously through TimeoutPolicy did not complete within the timeout."),
            // The client's message for a JSON-RPC error MyAdmin answers with.
            Form.MyAdminTimeoutAnswer => new TimeoutException("WebServerInvoker exception in a call to 'GetDeviceDatabaseNamesAsync': 'TimeoutException TimeoutException: TimeoutException: The operation has timed out.'"),
            Form.MyAdminExceptionTimeoutAnswer => new Exception("WebServerInvoker exception in a call to 'GetDeviceDatabaseNamesAsync': 'MyAdminException MyAdminException: MyAdminException: The operation has timed out.'"),
            // The infrastructure in front of MyAdmin answers HTTP 503 with this body, which the client makes the message.
            Form.ServiceUnavailable => new HttpRequestException(MyAdminAPIResilienceHelper.MyAdminConnectionExceptionMessage_ServiceUnavailable),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        [Theory(Timeout = 30000)]
        [InlineData(Form.ClientTimeout, StaggeredSecondWait)]
        [InlineData(Form.CallTimeout, StaggeredSecondWait)]
        [InlineData(Form.TimeoutRejected, StaggeredSecondWait)]
        [InlineData(Form.MyAdminTimeoutAnswer, StaggeredSecondWait)]
        [InlineData(Form.MyAdminExceptionTimeoutAnswer, StaggeredSecondWait)]
        [InlineData(Form.ServiceUnavailable, ServiceUnavailableSecondWait)]
        public async Task LoginWrap_FailsTwice_RetriesOnItsSchedule(Form form, string expectedSecondWait)
        {
            var policyWrap = MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICalls<Exception>(new MyAdminExceptionHelper(), logger);

            await AssertRetriedTwiceThenSucceedsAsync(policyWrap, form, expectedSecondWait, TestContext.Current.CancellationToken);
        }

        [Theory(Timeout = 30000)]
        [InlineData(Form.ClientTimeout, StaggeredSecondWait)]
        [InlineData(Form.MyAdminExceptionTimeoutAnswer, StaggeredSecondWait)]
        [InlineData(Form.ServiceUnavailable, ServiceUnavailableSecondWait)]
        public async Task DataCallWrap_FailsTwice_RetriesOnItsSchedule(Form form, string expectedSecondWait)
        {
            var policyWrap = MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication<Exception>(new MyAdminExceptionHelper(), logger, _ => Task.CompletedTask);

            await AssertRetriedTwiceThenSucceedsAsync(policyWrap, form, expectedSecondWait, TestContext.Current.CancellationToken);
        }

        [Fact(Timeout = 30000)]
        public async Task ContextWithoutTheCallsTimeout_RetryLineSaysUnknown()
        {
            // A context made without the call's timeout must not make the policy's callback throw: that would end the call.
            var cancellationToken = TestContext.Current.CancellationToken;
            var policyWrap = MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICalls<Exception>(new MyAdminExceptionHelper(), logger);
            using var capture = new LogLineCapture(typeof(MyAdminAPIResilienceHelperTimeoutRetryTests));
            int attempts = 0;

            await policyWrap.ExecuteAsync((_, _) => ++attempts == 1 ? throw new TimeoutException(ClientTimeoutMessage) : Task.CompletedTask, MyAdminAPIResilienceHelper.CreateContextWithMethodName("TestMethod", cancellationToken), cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            var retryLine = Assert.Single(capture.Lines, line => line.Contains(RetryLineMarker) && line.Contains("[TestMethod]"));
            Assert.Contains("MyAdmin API call timeout was unknown.", retryLine);
            Assert.Equal(2, attempts);
        }

        async Task AssertRetriedTwiceThenSucceedsAsync(AsyncPolicyWrap policyWrap, Form form, string expectedSecondWait, CancellationToken cancellationToken)
        {
            // A method name of the test's own, so that the lines of tests running at the same time are told apart.
            var methodName = $"Test{Guid.NewGuid():N}";
            using var capture = new LogLineCapture(typeof(MyAdminAPIResilienceHelperTimeoutRetryTests));
            int attempts = 0;

            await policyWrap.ExecuteAsync((_, _) => ++attempts <= 2 ? throw CreateException(form) : Task.CompletedTask, MyAdminAPIResilienceHelper.CreateContextForMyAdminAPICall(methodName, CallTimeoutSeconds, cancellationToken), cancellationToken).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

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
            Assert.All(retryLines, retryLine => Assert.Contains($"MyAdmin API call timeout was {TimeSpan.FromSeconds(CallTimeoutSeconds)}.", retryLine));
        }
    }
}
