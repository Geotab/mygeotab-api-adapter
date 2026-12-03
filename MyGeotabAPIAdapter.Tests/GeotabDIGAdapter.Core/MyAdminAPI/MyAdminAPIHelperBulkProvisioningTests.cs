using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering <see cref="MyAdminAPIHelper.ProvisionDevicesBulkAsync"/> when MyAdmin takes longer to answer than the
    /// request's timeout, or no answer comes back at all. MyAdmin carries on provisioning a batch after its client has
    /// stopped waiting for the answer, and the batch's serial numbers are only ever in that answer. Sending the call again
    /// provisions a second batch, and the first batch's devices exist, and are billed, without anyone knowing their serial
    /// numbers. So a batch that may have reached MyAdmin is never sent again: the call reports its outcome as unknown. Only
    /// a request MyAdmin provably rejected before processing it is sent again. The stand-in answers any request sent again
    /// successfully, so that a resend shows.
    /// </summary>
    public class MyAdminAPIHelperBulkProvisioningTests
    {
        // The shortest request timeout the helper accepts.
        const int RequestTimeoutSeconds = MyAdminAPIHelper.MinTimeoutSeconds;

        // How long the stand-in takes to answer the first bulk provisioning: longer than the request's timeout.
        static readonly TimeSpan SlowAnswerDelay = TimeSpan.FromSeconds(RequestTimeoutSeconds + 10);

        // How long the call may take to end: its timeout, and time for one retry if one is made.
        static readonly TimeSpan CallEndLimit = TimeSpan.FromSeconds(RequestTimeoutSeconds + 20);

        // How long a call with nothing slow to wait for may take, including one wait to retry MyAdmin's rate limiting.
        static readonly TimeSpan PromptCallEndLimit = TimeSpan.FromSeconds(20);

        // How long to watch for another attempt once the call has ended. Every retry policy involved waits at least 1
        // second before its first retry.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        public enum NoAnswer
        {
            CloseAfterRequest,
            Http500,
            Http502,
            Http503,
            Http504,
            Http500NamingAnswersAndRejections,
        }

        static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        /// <summary>
        /// A stand-in whose first bulk provisioning ends without an answer, in the given way, and which answers any later one
        /// successfully.
        /// </summary>
        internal static MyAdminStandIn CreateStandInWhoseFirstAnswerIsMissing(NoAnswer noAnswer, bool singleProvisioning = false)
        {
            var (behaviour, statusCode, statusBody) = noAnswer switch
            {
                NoAnswer.CloseAfterRequest => (MyAdminStandIn.Behaviour.CloseAfterRequest, 500, string.Empty),
                NoAnswer.Http500 => (MyAdminStandIn.Behaviour.Status, 500, "{\"error\":{\"message\":\"Simulated failure\"}}"),
                NoAnswer.Http502 => (MyAdminStandIn.Behaviour.Status, 502, "Bad Gateway"),
                NoAnswer.Http503 => (MyAdminStandIn.Behaviour.Status, 503, "Service temporarily unavailable"),
                NoAnswer.Http504 => (MyAdminStandIn.Behaviour.Status, 504, "Gateway Timeout"),
                // Text that once made a message-based policy take an HTTP error for an answer, a rejection or a session expiry.
                _ => (MyAdminStandIn.Behaviour.Status, 500, "<html>400 Unauthorized MyAdminException 429 rate limit SessionExpiredException</html>"),
            };
            return singleProvisioning
                ? new MyAdminStandIn { FirstProvisioning = behaviour, StatusCode = statusCode, StatusBody = statusBody, Data = MyAdminStandIn.Behaviour.Succeed }
                : new MyAdminStandIn { FirstBulkProvisioning = behaviour, StatusCode = statusCode, StatusBody = statusBody, Data = MyAdminStandIn.Behaviour.Succeed };
        }

        [Fact(Timeout = 90000)]
        public async Task ProvisionDevicesBulk_WhoseAnswerOutlastsTheRequestTimeout_IsNotSentAgain()
        {
            using var standIn = new MyAdminStandIn
            {
                FirstBulkProvisioning = MyAdminStandIn.Behaviour.SucceedAfterDelay,
                Delay = SlowAnswerDelay,
                Data = MyAdminStandIn.Behaviour.Succeed,
            };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            var callStartedUtc = DateTime.UtcNow;

            // However the call reports the timed-out batch, it must not provision another batch in its place.
            var exception = await Record.ExceptionAsync(() => helper.ProvisionDevicesBulkAsync(1, 2, "ERP01", requestTimeoutSeconds: RequestTimeoutSeconds)
                .WaitAsync(CallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.True(standIn.DataCount == 1, $"MyAdmin received {standIn.DataCount} ProvisionDevicesBulk calls for one batch, so it provisioned {standIn.DataCount} batches; the serial numbers of all but the last are lost.");

            // And it reports the batch's outcome as unknown, with what is needed to find the devices in MyAdmin.
            var outcomeUnknown = Assert.IsType<MyAdminProvisioningOutcomeUnknownException>(exception);
            Assert.Equal(1, outcomeUnknown.ProductId);
            Assert.Equal("ERP01", outcomeUnknown.ErpNo);
            Assert.Equal(2, outcomeUnknown.Quantity);
            Assert.InRange(outcomeUnknown.RequestStartedUtc, callStartedUtc, outcomeUnknown.RequestEndedUtc);
            Assert.Empty(outcomeUnknown.CompletedResults);
            Assert.IsType<TimeoutException>(outcomeUnknown.InnerException);
            Assert.Contains(outcomeUnknown.Reason, outcomeUnknown.Message);
        }

        [Theory(Timeout = 30000)]
        [InlineData(NoAnswer.CloseAfterRequest)]
        [InlineData(NoAnswer.Http500)]
        [InlineData(NoAnswer.Http502)]
        [InlineData(NoAnswer.Http503)]
        [InlineData(NoAnswer.Http504)]
        [InlineData(NoAnswer.Http500NamingAnswersAndRejections)]
        public async Task ProvisionDevicesBulk_EndingWithoutAnAnswerAfterTheRequestWasSent_IsNotSentAgain_AndItsOutcomeIsUnknown(NoAnswer noAnswer)
        {
            using var standIn = CreateStandInWhoseFirstAnswerIsMissing(noAnswer);
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var exception = await Record.ExceptionAsync(() => helper.ProvisionDevicesBulkAsync(1, 2, "ERP01")
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.True(standIn.DataCount == 1, $"MyAdmin received {standIn.DataCount} ProvisionDevicesBulk calls for one batch.");
            var outcomeUnknown = Assert.IsType<MyAdminProvisioningOutcomeUnknownException>(exception);
            Assert.Equal(2, outcomeUnknown.Quantity);
            Assert.Empty(outcomeUnknown.CompletedResults);
        }

        [Theory(Timeout = 30000)]
        [InlineData("MyAdminException", "Error provisioning devices")]
        [InlineData("SqlException", "Timeout expired")]
        [InlineData("NotSupportedException", "ProvisionDevicesBulk is not supported in the sandbox environment.")]
        public async Task ProvisionDevicesBulk_AnsweredWithAMyAdminError_IsNotSentAgain_AndReturnsFailureResults(string errorType, string errorMessage)
        {
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = errorType, ErrorMessage = errorMessage, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var results = await helper.ProvisionDevicesBulkAsync(1, 2, "ERP01").WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(2, results.Count);
            Assert.All(results, result =>
            {
                Assert.False(result.IsSuccess);
                Assert.False(result.MayHaveBeenProvisioned);
                Assert.Contains(errorMessage, result.ErrorMessage);
            });
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_RateLimitedByMyAdmin_IsSentAgain_AndSucceeds()
        {
            // MyAdmin's rate limiting answers HTTP 429 before the request reaches its JSON-RPC endpoint: nothing was provisioned.
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.Status, StatusCode = 429, StatusBody = MyAdminStandIn.RateLimitBody, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var results = await helper.ProvisionDevicesBulkAsync(1, 2, "ERP01").WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);

            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(2, results.Count);
            Assert.All(results, result => Assert.True(result.IsSuccess, result.ErrorMessage));
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_WhoseSessionHasExpired_LogsInAgain_IsSentAgain_AndSucceeds()
        {
            // MyAdmin checks the session before it processes a request: nothing was provisioned.
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.SessionExpired, Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var results = await helper.ProvisionDevicesBulkAsync(1, 2, "ERP01").WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);

            Assert.Equal(2, standIn.AuthCount);
            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(2, results.Count);
            Assert.All(results, result => Assert.True(result.IsSuccess, result.ErrorMessage));
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_OfTwoBatches_WhoseSecondEndsWithoutAnAnswer_ReportsTheFirstBatchsResultsWithTheUnknownOutcome()
        {
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.Succeed, Data = MyAdminStandIn.Behaviour.Status, StatusCode = 500, StatusBody = "{\"error\":{\"message\":\"Simulated failure\"}}" };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var exception = await Record.ExceptionAsync(() => helper.ProvisionDevicesBulkAsync(1, 1001, "ERP01")
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(2, standIn.DataCount);
            var outcomeUnknown = Assert.IsType<MyAdminProvisioningOutcomeUnknownException>(exception);
            Assert.Equal(1, outcomeUnknown.Quantity);
            Assert.Equal(1000, outcomeUnknown.CompletedResults.Count);
            Assert.All(outcomeUnknown.CompletedResults, result => Assert.True(result.IsSuccess));
            Assert.Equal(1000, outcomeUnknown.CompletedResults.Select(result => result.GeotabSerialNumber).Distinct().Count());
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_ThenGetDeviceDatabaseNames_OnTheSameHelper_BothSucceed()
        {
            // The batch's own MyAdmin client is disposed after the batch: the helper's shared client must still work.
            using var standIn = new MyAdminStandIn();
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var results = await helper.ProvisionDevicesBulkAsync(1, 2, "ERP01").WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            var databaseNames = await helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, cancellationToken: TestContext.Current.CancellationToken)
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);

            Assert.All(results, result => Assert.True(result.IsSuccess, result.ErrorMessage));
            Assert.True(databaseNames.ApiDeviceDatabaseOwnerShareds != null, databaseNames.ErrorMessage);
            Assert.Equal(2, standIn.DataCount);
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_WhoseSessionHasExpired_AndTheLoginThenFails_ThrowsMyAdminLoginFailedException_NotAnUnknownOutcome()
        {
            // MyAdmin rejected the request before processing it, and the login to renew the session is refused: nothing was
            // provisioned, so the outcome is known. The login's failure comes out as it is, a MyAdminConnectionException,
            // although its inner failure holds MyAdmin's answer to the login, which is not an answer to the batch.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "UserAuthenticationException", ErrorMessage = "Incorrect login credentials" };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var exception = await Record.ExceptionAsync(() => helper.ProvisionDevicesBulkAsync(1, 2, "ERP01")
                .WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken));

            var loginFailedException = Assert.IsType<MyAdminLoginFailedException>(exception);
            Assert.Equal(LoginFailureCause.CredentialsRejected, loginFailedException.Cause);
            Assert.Equal(LoginFailureCause.CredentialsRejected, helper.LoginFailure?.Cause);
            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(2, standIn.AuthCount);
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDevicesBulk_OfTwoBatches_WhoseSecondFindsTheSessionExpired_AndTheLoginThenFails_ReturnsTheFirstBatchsSerials_WithAFailureForTheRest()
        {
            // The first batch is provisioned and its serial numbers returned; the second is rejected before processing and
            // the login to renew the session is refused. The first batch's serial numbers must not be dropped.
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.Succeed, Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.MyAdminError, ErrorType = "UserAuthenticationException", ErrorMessage = "Incorrect login credentials" };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var results = await helper.ProvisionDevicesBulkAsync(1, 1001, "ERP01").WaitAsync(PromptCallEndLimit, TestContext.Current.CancellationToken);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);

            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(1001, results.Count);
            var successes = results.Where(result => result.IsSuccess).ToList();
            Assert.Equal(1000, successes.Count);
            Assert.Equal(1000, successes.Select(result => result.GeotabSerialNumber).Distinct().Count());
            var failure = Assert.Single(results, result => !result.IsSuccess);
            Assert.False(failure.MayHaveBeenProvisioned);
            Assert.Equal(ErrorSource.Middleware, failure.ErrorSource);
            Assert.Contains("not sent", failure.ErrorMessage);
        }
    }

    /// <summary>
    /// Tests covering the timeout of a bulk provisioning request, which grows with the number of devices it asks for (see
    /// <see cref="MyAdminAPIHelper.GetBulkProvisioningTimeoutSeconds(int, int)"/>). A class of their own, so that the slow
    /// one runs alongside the others.
    /// </summary>
    public class MyAdminAPIHelperBulkProvisioningTimeoutTests
    {
        [Fact(Timeout = 90000)]
        public async Task ProvisionDevicesBulk_ForTwentyDevices_WaitsLongerThanTheRequestTimeout_ForItsAnswer()
        {
            // 20 devices: 30 + 20 = 50 seconds. The answer comes after 38 seconds, past the 30-second request timeout.
            using var standIn = new MyAdminStandIn { FirstBulkProvisioning = MyAdminStandIn.Behaviour.SucceedAfterDelay, Delay = TimeSpan.FromSeconds(38), Data = MyAdminStandIn.Behaviour.Succeed };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);

            var results = await helper.ProvisionDevicesBulkAsync(1, 20, "ERP01", requestTimeoutSeconds: MyAdminAPIHelper.MinTimeoutSeconds)
                .WaitAsync(TimeSpan.FromSeconds(70), TestContext.Current.CancellationToken);

            Assert.Equal(1, standIn.DataCount);
            Assert.Equal(20, results.Count);
            Assert.All(results, result => Assert.True(result.IsSuccess, result.ErrorMessage));
        }

        [Theory]
        [InlineData(30, 1, 31)]       // The floor: 30 seconds, plus 1 a device.
        [InlineData(30, 20, 50)]      // The slope.
        [InlineData(30, 1000, 1030)]  // A full batch.
        [InlineData(30, 1170, 1200)]  // The cap.
        [InlineData(30, 5000, 1200)]  // Past the cap.
        [InlineData(600, 20, 600)]    // A caller's larger timeout.
        [InlineData(3600, 1000, 3600)]
        public void GetBulkProvisioningTimeoutSeconds_ScalesWithTheBatch_WithinItsCap_UnlessTheCallersTimeoutIsLonger(int requestTimeoutSeconds, int batchQuantity, int expectedTimeoutSeconds)
        {
            Assert.Equal(expectedTimeoutSeconds, MyAdminAPIHelper.GetBulkProvisioningTimeoutSeconds(requestTimeoutSeconds, batchQuantity));
        }
    }
}
