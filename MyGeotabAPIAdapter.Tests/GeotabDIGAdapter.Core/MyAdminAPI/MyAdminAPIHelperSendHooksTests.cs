using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering the caller's steps around each attempt of <see cref="MyAdminAPIHelper.ProvisionDeviceToAccountAsync"/>
    /// (see <see cref="ProvisioningSendHooks"/>), against the loopback MyAdmin stand-in. The step before an attempt
    /// completes before the request reaches MyAdmin, runs again before every retry, and, if it fails, stops the request
    /// from being sent; the step after a rejection runs when MyAdmin rejects an attempt before processing it, between that
    /// attempt and the next.
    /// </summary>
    public class MyAdminAPIHelperSendHooksTests
    {
        // How long a call that waits out one rate-limit backoff may take.
        static readonly TimeSpan RetriedCallEndLimit = TimeSpan.FromSeconds(30);

        // How long a call with nothing slow to wait for may take.
        static readonly TimeSpan PromptCallEndLimit = TimeSpan.FromSeconds(20);

        /// <summary>
        /// Records each step the helper runs, with the number of provisioning requests the stand-in had received by then.
        /// </summary>
        sealed class StepRecorder
        {
            readonly MyAdminStandIn standIn;
            int beforeSendCalls;

            public StepRecorder(MyAdminStandIn standIn) => this.standIn = standIn;

            public ConcurrentQueue<string> Steps { get; } = new();

            /// <summary>What the step before an attempt does after it is recorded, given its call number (from 1).</summary>
            public Func<int, CancellationToken, Task> BeforeSend { get; init; }

            /// <summary>What the step after a rejection does after it is recorded.</summary>
            public Func<Task> AfterRejected { get; init; }

            public ProvisioningSendHooks Hooks => new()
            {
                BeforeSendAsync = async cancellationToken =>
                {
                    var call = Interlocked.Increment(ref beforeSendCalls);
                    Steps.Enqueue($"before:{standIn.DataCount}");
                    if (BeforeSend != null)
                    {
                        await BeforeSend(call, cancellationToken);
                    }
                    Steps.Enqueue($"before-done:{standIn.DataCount}");
                },
                AfterRejectedBeforeProcessingAsync = async () =>
                {
                    Steps.Enqueue($"rejected:{standIn.DataCount}");
                    if (AfterRejected != null)
                    {
                        await AfterRejected();
                    }
                }
            };
        }

        static MyAdminStandIn RateLimitedOnceStandIn(MyAdminStandIn.Behaviour then) => new()
        {
            FirstProvisioning = MyAdminStandIn.Behaviour.Status,
            StatusCode = 429,
            StatusBody = MyAdminStandIn.RateLimitBody,
            Data = then
        };

        static Task<ProvisionDeviceResult> ProvisionAsync(MyAdminAPIHelper helper, StepRecorder recorder, CancellationToken cancellationToken) =>
            helper.ProvisionDeviceToAccountAsync(MyAdminAPIHelperSingleProvisioningTests.QueuedDevice(), MyAdminAPIHelperSingleProvisioningTests.RequestTimeoutSeconds, cancellationToken, sendHooks: recorder.Hooks);

        [Fact(Timeout = 30000)]
        public async Task TheStepBeforeAnAttempt_CompletesBeforeTheRequestReachesMyAdmin()
        {
            // The step takes a while: had the helper not waited for it, the request would reach the stand-in meanwhile.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn) { BeforeSend = (_, cancellationToken) => Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken) };

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(["before:0", "before-done:0"], recorder.Steps);
            Assert.Equal(1, standIn.DataCount);
        }

        [Fact(Timeout = 60000)]
        public async Task ARateLimitedAttempt_AndItsRetry_EachRunTheStepBeforeTheirRequest()
        {
            using var standIn = RateLimitedOnceStandIn(MyAdminStandIn.Behaviour.Succeed);
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(RetriedCallEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0", "before:1", "before-done:1"], recorder.Steps.Where(step => step.StartsWith("before")));
        }

        [Fact(Timeout = 30000)]
        public async Task ASessionExpiry_AndTheRetryAfterTheNewLogin_EachRunTheStepBeforeTheirRequest_AndTheExpiryRunsTheStepAfterARejection()
        {
            // MyAdmin checks the session before it processes a request: the expired attempt provisioned nothing.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpiredForFirstSession };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(2, standIn.AuthCount);
            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0", "rejected:1", "before:1", "before-done:1"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task AFailedStepBeforeTheAttempt_SendsNothing_AndThrowsRequestNotSent_NeverMayHaveBeenProvisioned()
        {
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var failure = new InvalidOperationException("The mark could not be written.");
            var recorder = new StepRecorder(standIn) { BeforeSend = (_, _) => Task.FromException(failure) };

            var exception = await Record.ExceptionAsync(() => ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            var notSent = Assert.IsType<MyAdminProvisioningRequestNotSentException>(exception);
            Assert.Same(failure, notSent.InnerException);
            Assert.Equal("T41400", notSent.ThirdPartyId);
            Assert.Equal(0, standIn.DataCount);
            Assert.Equal(["before:0"], recorder.Steps);
        }

        [Fact(Timeout = 60000)]
        public async Task AStepThatFailsBeforeTheRetryOfARateLimitedAttempt_SendsNothingMore_AndThrowsRequestNotSent()
        {
            using var standIn = RateLimitedOnceStandIn(MyAdminStandIn.Behaviour.Succeed);
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn) { BeforeSend = (call, _) => call == 2 ? Task.FromException(new InvalidOperationException("The mark could not be written.")) : Task.CompletedTask };

            var exception = await Record.ExceptionAsync(() => ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(RetriedCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.IsType<MyAdminProvisioningRequestNotSentException>(exception);
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0", "rejected:1", "before:1"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task TheCallersCancellationInsideTheStepBeforeTheAttempt_ThrowsOperationCanceled_AndSendsNothing()
        {
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();
            var recorder = new StepRecorder(standIn)
            {
                BeforeSend = async (_, cancellationToken) =>
                {
                    await cancellationTokenSource.CancelAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                }
            };

            var exception = await Record.ExceptionAsync(() => ProvisionAsync(helper, recorder, cancellationTokenSource.Token).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));

            Assert.True(exception is OperationCanceledException, $"The call ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            Assert.Equal(0, standIn.DataCount);
        }

        [Fact(Timeout = 60000)]
        public async Task ARateLimitedAttempt_RunsTheStepAfterARejection_OnceBetweenTheTwoAttempts()
        {
            using var standIn = RateLimitedOnceStandIn(MyAdminStandIn.Behaviour.Succeed);
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(RetriedCallEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(["before:0", "before-done:0", "rejected:1", "before:1", "before-done:1"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task ARateLimitedAttempt_ThenTheCallersCancellationDuringTheBackoff_RanTheStepAfterARejection_AndThrowsOperationCanceled()
        {
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Status, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recorder = new StepRecorder(standIn)
            {
                AfterRejected = () =>
                {
                    rejected.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = ProvisionAsync(helper, recorder, cancellationTokenSource.Token);
            await rejected.Task.WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.True(exception is OperationCanceledException, $"The call ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0", "rejected:1"], recorder.Steps);
        }

        [Fact(Timeout = 60000)]
        public async Task AFailedStepAfterARejection_IsDropped_AndTheAttemptIsRetriedAsWithoutIt()
        {
            using var standIn = RateLimitedOnceStandIn(MyAdminStandIn.Behaviour.Succeed);
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn) { AfterRejected = () => Task.FromException(new InvalidOperationException("The mark could not be cleared.")) };

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(RetriedCallEndLimit, TestContext.Current.CancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0", "rejected:1", "before:1", "before-done:1"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task AStopWhoseGracePeriodEndsWhileTheRequestIsUnderWay_DoesNotRunTheStepAfterARejection()
        {
            // The request reached MyAdmin, which may be provisioning the device: the caller's mark must stay. The adapter's
            // stop cancels cancellationToken at once and the request's token when its grace period ends.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.Hold };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();
            using var requestCancellationTokenSource = new CancellationTokenSource();

            var call = helper.ProvisionDeviceToAccountAsync(MyAdminAPIHelperSingleProvisioningTests.QueuedDevice(), MyAdminAPIHelperSingleProvisioningTests.RequestTimeoutSeconds, cancellationTokenSource.Token, requestCancellationTokenSource.Token, sendHooks: recorder.Hooks);
            await standIn.FirstDataRequest.Task.WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();
            await requestCancellationTokenSource.CancelAsync();
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.True(exception is OperationCanceledException, $"The call ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(["before:0", "before-done:0"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task AnHttp503Answer_DoesNotRunTheStepAfterARejection()
        {
            // The infrastructure in front of MyAdmin answered, which says nothing about whether MyAdmin processed the request.
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.Status, StatusCode = 503, StatusBody = "Service temporarily unavailable", Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.True(result.MayHaveBeenProvisioned, result.ErrorMessage);
            Assert.Equal(["before:0", "before-done:0"], recorder.Steps);
        }

        [Fact(Timeout = 30000)]
        public async Task AMyAdminErrorAnswer_DoesNotRunTheStepAfterARejection()
        {
            // MyAdmin processed the request and answered with an error: not a rejection before processing.
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = "ERP Account is invalid", Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            var recorder = new StepRecorder(standIn);

            var result = await ProvisionAsync(helper, recorder, TestContext.Current.CancellationToken).WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.False(result.IsSuccess);
            Assert.Contains("ERP Account is invalid", result.ErrorMessage);
            Assert.Equal(["before:0", "before-done:0"], recorder.Steps);
        }
    }
}
