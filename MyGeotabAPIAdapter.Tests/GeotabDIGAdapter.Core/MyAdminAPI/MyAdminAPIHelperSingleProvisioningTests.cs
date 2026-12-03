using System;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperBulkProvisioningTests;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering <see cref="MyAdminAPIHelper.ProvisionDeviceToAccountAsync"/> when no answer comes back from MyAdmin
    /// after the request may have reached it. As with a bulk provisioning, MyAdmin carries the provisioning through to the
    /// end, so the request is never sent again: the call returns a failure result saying that MyAdmin may already have
    /// provisioned the device. The stand-in answers any request sent again successfully, so that a resend shows.
    /// </summary>
    public class MyAdminAPIHelperSingleProvisioningTests
    {
        internal const int RequestTimeoutSeconds = MyAdminAPIHelper.MinTimeoutSeconds;

        // How long a call with nothing slow to wait for may take.
        static readonly TimeSpan PromptCallEndLimit = TimeSpan.FromSeconds(20);

        // How long a call that waits out its request's timeout may take.
        internal static readonly TimeSpan TimedOutCallEndLimit = TimeSpan.FromSeconds(RequestTimeoutSeconds + 15);

        // How long to watch for another attempt once the call has ended.
        internal static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        public enum SingleNoAnswer
        {
            OwnTimeout,
            CloseAfterRequest,
            Http500,
            Http503,
        }

        internal static DbGdaQProvisionDevice QueuedDevice() => new() { ThirdPartyId = "T41400", ProductId = 7, ErpNo = "ERP01" };

        internal static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        internal static void AssertMayHaveBeenProvisioned(ProvisionDeviceResult result)
        {
            Assert.False(result.IsSuccess);
            Assert.True(result.MayHaveBeenProvisioned, result.ErrorMessage);
            Assert.Equal(ErrorSource.Middleware, result.ErrorSource);
            Assert.StartsWith("MyAdmin may already have provisioned (and billed) this device: ", result.ErrorMessage);
            Assert.Contains("Check MyAdmin for a device provisioned to account 'ERP01' under product 7 since ", result.ErrorMessage);
            Assert.EndsWith(" UTC before queueing ThirdPartyId 'T41400' again.", result.ErrorMessage);
        }

        [Theory(Timeout = 90000)]
        [InlineData(SingleNoAnswer.OwnTimeout)]
        [InlineData(SingleNoAnswer.CloseAfterRequest)]
        [InlineData(SingleNoAnswer.Http500)]
        [InlineData(SingleNoAnswer.Http503)]
        public async Task ProvisionDeviceToAccount_EndingWithoutAnAnswerAfterTheRequestWasSent_IsNotSentAgain_AndMayHaveBeenProvisioned(SingleNoAnswer noAnswer)
        {
            using var standIn = noAnswer switch
            {
                SingleNoAnswer.OwnTimeout => new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.Hold, Data = MyAdminStandIn.Behaviour.Succeed },
                SingleNoAnswer.CloseAfterRequest => CreateStandInWhoseFirstAnswerIsMissing(NoAnswer.CloseAfterRequest, singleProvisioning: true),
                SingleNoAnswer.Http500 => CreateStandInWhoseFirstAnswerIsMissing(NoAnswer.Http500, singleProvisioning: true),
                _ => CreateStandInWhoseFirstAnswerIsMissing(NoAnswer.Http503, singleProvisioning: true),
            };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            // Never a MyAdminConnectionException, which would leave the device queued to be provisioned again.
            var result = await helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(TimedOutCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.True(standIn.DataCount == 1, $"MyAdmin received {standIn.DataCount} ProvisionDeviceToAccount calls for one device.");
            AssertMayHaveBeenProvisioned(result);
        }

        [Theory(Timeout = 30000)]
        [InlineData("ERP Account is invalid")]
        // MyAdmin's answer to an ErpNo it can't find; the queued device has one.
        [InlineData("Account cannot be found.")]
        public async Task ProvisionDeviceToAccount_AnsweredWithAMyAdminError_IsNotSentAgain_AndReturnsAFailureResult(string verdict)
        {
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = verdict, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.False(result.IsSuccess);
            Assert.False(result.MayHaveBeenProvisioned);
            Assert.Contains(verdict, result.ErrorMessage);
            Assert.True(MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(result.ErrorMessage), result.ErrorMessage);
            // MyAdmin gives this verdict before it creates the device.
            Assert.DoesNotContain(ProvisionDeviceResult.MayHaveBeenProvisionedPhrase, result.ErrorMessage);
        }

        /// <summary>
        /// MyAdmin rejects the promo code, which it checks only after it has created the device, and keeps the device. The
        /// result is still MyAdmin's verdict on the device, but its error message says that MyAdmin may already have
        /// provisioned it, and what to check.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ProvisionDeviceToAccount_WhosePromoCodeMyAdminRejects_IsAVerdict_WhoseMessageSaysMyAdminMayHaveProvisionedTheDevice()
        {
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "MyAdminException", ErrorMessage = "Promo Code SPRING25 is not valid for account ERP01", Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.False(result.IsSuccess);
            Assert.False(result.MayHaveBeenProvisioned);
            Assert.Equal(ErrorSource.Middleware, result.ErrorSource);
            Assert.StartsWith($"{ProvisionDeviceResult.MayHaveBeenProvisionedPhrase}: MyAdmin rejected the promo code after it had created the device: ", result.ErrorMessage);
            Assert.Contains("Promo Code SPRING25 is not valid for account ERP01", result.ErrorMessage);
            Assert.Contains("Check MyAdmin for a device provisioned to account 'ERP01' under product 7 since ", result.ErrorMessage);
            Assert.EndsWith(" UTC before queueing ThirdPartyId 'T41400' again.", result.ErrorMessage);
            Assert.True(MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(result.ErrorMessage), result.ErrorMessage);
        }

        /// <summary>
        /// MyAdmin returns a failed result, as it does when its gateway reports that provisioning the device it has created
        /// failed. The device, whose serial number the result carries, stays in MyAdmin: the result says that MyAdmin may
        /// already have provisioned it, and names the serial number to check.
        /// </summary>
        [Fact(Timeout = 30000)]
        public async Task ProvisionDeviceToAccount_AnsweredWithAFailedResult_IsNotSentAgain_AndMayHaveBeenProvisioned_WithItsSerialNumber()
        {
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.FailedResult, ErrorMessage = "Gateway could not provision the device", Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.False(result.IsSuccess);
            Assert.True(result.MayHaveBeenProvisioned, result.ErrorMessage);
            Assert.Equal(ErrorSource.MyAdminAPI, result.ErrorSource);
            Assert.Equal(MyAdminStandIn.ProvisionedSerialNumber, result.GeotabSerialNumber);
            Assert.StartsWith($"{ProvisionDeviceResult.MayHaveBeenProvisionedPhrase}: MyAdmin answered that provisioning it failed, after it had created the device: Gateway could not provision the device", result.ErrorMessage);
            Assert.Contains($"Check MyAdmin for the device with serial number '{MyAdminStandIn.ProvisionedSerialNumber}', provisioned to account 'ERP01' under product 7 since ", result.ErrorMessage);
            Assert.EndsWith(" UTC, before queueing ThirdPartyId 'T41400' again.", result.ErrorMessage);
        }

        /// <summary>
        /// MyAdmin answers with an error that isn't its verdict on the request: something behind it failed during or after the
        /// provisioning, so MyAdmin may already have provisioned, and billed, the device. The result says so, as when no
        /// answer comes back, and keeps MyAdmin's answer.
        /// </summary>
        [Theory(Timeout = 30000)]
        [InlineData("MyAdminException", "Remote server encountered exception")]
        [InlineData("MyAdminException", "Error provisioning devices")]
        [InlineData("SqlException", "Timeout expired")]
        [InlineData("SecurityException", "Unauthorized")]
        public async Task ProvisionDeviceToAccount_AnsweredWithAMyAdminErrorThatIsNotAVerdict_IsNotSentAgain_AndMayHaveBeenProvisioned(string errorType, string errorMessage)
        {
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = errorType, ErrorMessage = errorMessage, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            AssertMayHaveBeenProvisioned(result);
            Assert.Contains(errorMessage, result.ErrorMessage);
            // MyAdmin's answer stays readable in the reason, and is still not taken for a verdict.
            Assert.Equal(errorType, MyAdminAPIResilienceHelper.GetMyAdminJsonRpcErrorType(result.ErrorMessage));
            Assert.False(MyAdminAPIResilienceHelper.IsMyAdminBusinessRejection(result.ErrorMessage), result.ErrorMessage);
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDeviceToAccount_WhoseSessionHasExpired_AndTheLoginThenFails_ThrowsMyAdminLoginFailedException_NeverMayHaveBeenProvisioned()
        {
            // MyAdmin rejected the request before processing it, and the login to renew the session is refused: the device
            // was not provisioned, so it stays queued. The login's failure comes out as it is, a MyAdminConnectionException,
            // although its inner failure holds MyAdmin's answer to the login, which is not an answer to this request.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "UserAuthenticationException", ErrorMessage = "Incorrect login credentials" };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var exception = await Record.ExceptionAsync(() => helper.ProvisionDeviceToAccountAsync(QueuedDevice(), RequestTimeoutSeconds, TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));

            var loginFailedException = Assert.IsType<MyAdminLoginFailedException>(exception);
            Assert.Equal(LoginFailureCause.CredentialsRejected, loginFailedException.Cause);
            Assert.Equal(LoginFailureCause.CredentialsRejected, helper.LoginFailure?.Cause);
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(2, standIn.AuthCount);
        }
    }

    /// <summary>
    /// A request's own timeout during a stop. A class of its own, so that it runs alongside the other slow tests.
    /// </summary>
    public class MyAdminAPIHelperSingleProvisioningTimeoutDuringAStopTests
    {
        [Fact(Timeout = 90000)]
        public async Task ProvisionDeviceToAccount_WhoseRequestTimesOutAfterTheCallerCancelled_MayHaveBeenProvisioned_NotCancelled()
        {
            // The adapter's stop cancels cancellationToken at once and lets the request on the wire run on. Its own timeout
            // then ends it: MyAdmin may have provisioned the device, which a cancellation would hide.
            using var standIn = new MyAdminStandIn { FirstProvisioning = MyAdminStandIn.Behaviour.Hold, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await MyAdminAPIHelperSingleProvisioningTests.CreateAuthenticatedHelperAsync(standIn);
            using var cancellationTokenSource = new CancellationTokenSource();

            var call = helper.ProvisionDeviceToAccountAsync(MyAdminAPIHelperSingleProvisioningTests.QueuedDevice(), MyAdminAPIHelperSingleProvisioningTests.RequestTimeoutSeconds, cancellationTokenSource.Token);
            await standIn.FirstDataRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => call.WaitAsync(MyAdminAPIHelperSingleProvisioningTests.TimedOutCallEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception == null, $"The call ended with {exception?.GetType().Name} ({exception?.Message}), not a result.");
            await Task.Delay(MyAdminAPIHelperSingleProvisioningTests.NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            MyAdminAPIHelperSingleProvisioningTests.AssertMayHaveBeenProvisioned(await call);
        }
    }
}
