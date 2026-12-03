using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Geotab.Checkmate.Web;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using NLog;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering the MyAdmin API helper's login-failed state. A login that gives up - MyAdmin rejected the credentials,
    /// or answered in a way the login doesn't retry - records the failure in <see cref="MyAdminAPIHelper.LoginFailure"/>, and
    /// from then on every call throws a <see cref="MyAdminLoginFailedException"/> without a request: at entry, and on every
    /// attempt of a call already retrying. A re-login that a session expiry would start is refused, so that only a direct
    /// login (the Orchestrator's) logs in again, and its success clears the state. The login-failed exception is retried by
    /// no policy.
    /// The helper builds its own MyAdmin client, so the tests point it at a local plain-HTTP stand-in for MyAdmin.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class MyAdminAPIHelperLoginFailedTests
    {
        // How long a call may take to end. Nothing it waits for takes longer.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the stand-in is about to see.
        static readonly TimeSpan StandInTimeout = TimeSpan.FromSeconds(10);

        // How long to watch for another attempt. Every retry policy involved waits at least 1 second before its first retry.
        static readonly TimeSpan NoFurtherAttemptWindow = TimeSpan.FromSeconds(1.5);

        // How long a call that has just been told its session expired is given to reach the re-login's lock. It has no
        // request to make and nothing else to wait for on the way.
        static readonly TimeSpan ReachTheLockWindow = TimeSpan.FromSeconds(1);

        public enum DataCall
        {
            GetDeviceDatabaseNames,
            ProvisionDeviceToAccount,
        }

        static Task LoginAsync(MyAdminAPIHelper helper, MyAdminStandIn standIn, CancellationToken cancellationToken) =>
            helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: cancellationToken);

        static Task CallAsync(MyAdminAPIHelper helper, DataCall dataCall, CancellationToken cancellationToken) =>
            dataCall == DataCall.GetDeviceDatabaseNames
                ? helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, cancellationToken: cancellationToken)
                : helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = "T41553", ProductId = 1 }, cancellationToken: cancellationToken);

        /// <summary>
        /// Waits for <paramref name="call"/> to end, within <see cref="PromptEndLimit"/>, and returns its exception.
        /// </summary>
        static async Task<Exception> EndOfAsync(Task call) =>
            await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

        static void AssertIsLoginFailed(Exception exception, string what, LoginFailureCause? expectedCause = null)
        {
            Assert.True(exception is MyAdminLoginFailedException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not a {nameof(MyAdminLoginFailedException)}.");
            if (expectedCause.HasValue)
            {
                Assert.Equal(expectedCause.Value, ((MyAdminLoginFailedException)exception).Cause);
            }
        }

        [Theory(Timeout = 30000)]
        [InlineData(MyAdminStandIn.Behaviour.RejectLogin, LoginFailureCause.CredentialsRejected)]
        [InlineData(MyAdminStandIn.Behaviour.SessionExpired, LoginFailureCause.Other)]
        public async Task Login_ThatGivesUp_IsNotRetried_AndRecordsItsCause(MyAdminStandIn.Behaviour answer, LoginFailureCause expectedCause)
        {
            // MyAdmin answers credentials it rejects with a UserAuthenticationException. Any other answer the login doesn't
            // retry (here a MyAdmin error naming an expired session) gives up too, but counts as another cause.
            using var standIn = new MyAdminStandIn { FirstAuth = answer };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());

            var exception = await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, "The login", expectedCause);
            Assert.NotNull(exception.InnerException);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(1, standIn.AuthCount);
            Assert.Equal(expectedCause, helper.LoginFailure?.Cause);
            Assert.Equal(1, helper.LoginFailure?.ConsecutiveFailures);
            Assert.False(helper.MyAdminAPIIsAuthenticated);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_BeforeAnyLogin_ThrowsInvalidOperation(DataCall dataCall)
        {
            // Before any login has been attempted, a data call is a programming error, as it always was.
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());

            var exception = await EndOfAsync(CallAsync(helper, dataCall, TestContext.Current.CancellationToken));

            Assert.IsType<InvalidOperationException>(exception);
        }

        [Theory(Timeout = 30000)]
        [InlineData(DataCall.GetDeviceDatabaseNames)]
        [InlineData(DataCall.ProvisionDeviceToAccount)]
        public async Task DataCall_AfterADirectLoginGaveUp_ThrowsLoginFailed_WithoutARequest(DataCall dataCall)
        {
            // The Orchestrator's own login is rejected while the services go on running: their next calls fail at once.
            using var standIn = new MyAdminStandIn { LaterAuth = MyAdminStandIn.Behaviour.RejectLogin };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await LoginAsync(helper, standIn, TestContext.Current.CancellationToken);
            await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));
            Assert.NotNull(helper.LoginFailure);

            var exception = await EndOfAsync(CallAsync(helper, dataCall, TestContext.Current.CancellationToken));

            AssertIsLoginFailed(exception, $"The {dataCall} call", LoginFailureCause.CredentialsRejected);
            Assert.Equal(0, standIn.DataCount);
            Assert.Equal(2, standIn.AuthCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_RetryingWhileAnotherCallsReLoginIsRejected_EndsWithLoginFailed_AndSendsNoFurtherRequest()
        {
            // A device database lookup is answered HTTP 500, which is retried after a second. Meanwhile a provisioning finds
            // its session expired and its re-login is rejected. The lookup's next attempt must find the helper logged out
            // and end, not send a request without a session or retry for good.
            using var standIn = new MyAdminStandIn
            {
                Data = MyAdminStandIn.Behaviour.SessionExpired,
                DeviceDatabaseNames = MyAdminStandIn.Behaviour.Fail,
                LaterAuth = MyAdminStandIn.Behaviour.RejectLogin,
            };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await LoginAsync(helper, standIn, TestContext.Current.CancellationToken);

            var lookup = CallAsync(helper, DataCall.GetDeviceDatabaseNames, TestContext.Current.CancellationToken);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            var provisioningException = await EndOfAsync(CallAsync(helper, DataCall.ProvisionDeviceToAccount, TestContext.Current.CancellationToken));
            AssertIsLoginFailed(provisioningException, "The provisioning", LoginFailureCause.CredentialsRejected);
            int requestsAtFailure = standIn.DataCount;

            var lookupException = await EndOfAsync(lookup);

            AssertIsLoginFailed(lookupException, "The lookup that was retrying");
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(requestsAtFailure, standIn.DataCount);
            Assert.Equal(2, standIn.AuthCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_WhoseSessionExpiresAfterAnotherCallsReLoginWasRejected_DoesNotLogInAgain()
        {
            // A device database lookup's request was sent before the failure, and MyAdmin answers that its session has
            // expired after a provisioning's re-login has been rejected. The session-expiry policy would log in again with
            // the rejected password: the helper refuses, so that only the Orchestrator logs in again, at the pace of its
            // back-off.
            using var standIn = new MyAdminStandIn
            {
                Data = MyAdminStandIn.Behaviour.SessionExpired,
                DeviceDatabaseNames = MyAdminStandIn.Behaviour.SessionExpiredAfterDelay,
                Delay = TimeSpan.FromSeconds(2),
                LaterAuth = MyAdminStandIn.Behaviour.RejectLogin,
            };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await LoginAsync(helper, standIn, TestContext.Current.CancellationToken);

            var lookup = CallAsync(helper, DataCall.GetDeviceDatabaseNames, TestContext.Current.CancellationToken);
            await standIn.FirstDataRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await EndOfAsync(CallAsync(helper, DataCall.ProvisionDeviceToAccount, TestContext.Current.CancellationToken));
            Assert.Equal(2, standIn.AuthCount);

            var lookupException = await EndOfAsync(lookup);

            AssertIsLoginFailed(lookupException, "The lookup whose session expired late", LoginFailureCause.CredentialsRejected);
            await Task.Delay(NoFurtherAttemptWindow, TestContext.Current.CancellationToken);
            Assert.Equal(2, standIn.AuthCount);
        }

        [Fact(Timeout = 30000)]
        public async Task DirectLogin_AfterLoginsGaveUp_ClearsTheLoginFailure_AndCallsResume_AndTheCountStartsAgain()
        {
            // Consecutive failures are counted, for the back-off. A direct login that succeeds clears the record, and the
            // next failure is counted from one again.
            using var standIn = new MyAdminStandIn { FirstAuth = MyAdminStandIn.Behaviour.RejectLogin, LaterAuth = MyAdminStandIn.Behaviour.RejectLogin };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));
            await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));
            Assert.Equal(2, helper.LoginFailure?.ConsecutiveFailures);

            standIn.LaterAuth = MyAdminStandIn.Behaviour.Succeed;
            var loginException = await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));

            Assert.Null(loginException);
            Assert.Null(helper.LoginFailure);
            Assert.True(helper.MyAdminAPIIsAuthenticated);
            var provisioningException = await EndOfAsync(CallAsync(helper, DataCall.ProvisionDeviceToAccount, TestContext.Current.CancellationToken));
            Assert.Null(provisioningException);
            Assert.Equal(1, standIn.DataCount);

            standIn.LaterAuth = MyAdminStandIn.Behaviour.RejectLogin;
            await EndOfAsync(LoginAsync(helper, standIn, TestContext.Current.CancellationToken));
            Assert.Equal(1, helper.LoginFailure?.ConsecutiveFailures);
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_WhoseSessionExpiresDuringADirectLogin_WaitsForIt_AndUsesItsSession_WithoutALoginOfItsOwn()
        {
            // The Orchestrator logs in directly, and MyAdmin holds that login. Meanwhile a provisioning is told that the first
            // session has expired, so its session-expiry policy would log in again. The direct login takes the lock a
            // re-login takes, and its success counts as a new session: the provisioning waits for it, finds that it has
            // logged in again, and retries with its session, rather than running a login of its own alongside it or after it.
            using var standIn = new MyAdminStandIn { Data = MyAdminStandIn.Behaviour.SessionExpiredForFirstSession, LaterAuth = MyAdminStandIn.Behaviour.SucceedWhenReleased };
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await LoginAsync(helper, standIn, TestContext.Current.CancellationToken);

            var login = LoginAsync(helper, standIn, TestContext.Current.CancellationToken);
            await standIn.SecondAuthRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            var provisioning = helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = "T41553", ProductId = 1 }, cancellationToken: TestContext.Current.CancellationToken);
            await standIn.FirstSessionExpiredAnswer.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            await Task.Delay(ReachTheLockWindow, TestContext.Current.CancellationToken);
            Assert.Equal(2, standIn.AuthCount);
            Assert.False(provisioning.IsCompleted, "The provisioning ended before the direct login it should wait for.");

            standIn.LaterAuthGate.TrySetResult();

            var loginException = await EndOfAsync(login);
            var provisioningResult = await provisioning.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);
            Assert.Null(loginException);
            Assert.True(provisioningResult.IsSuccess, provisioningResult.ErrorMessage);
            Assert.Equal(MyAdminStandIn.ProvisionedSerialNumber, provisioningResult.GeotabSerialNumber);
            Assert.Contains(standIn.LastAuthSessionId, standIn.LastDataRequestBody, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, standIn.DataCount);
            Assert.Equal(2, standIn.AuthCount);
        }

        [Theory(Timeout = 30000)]
        [InlineData("Plain failure")]
        [InlineData("rate limit exceeded")]
        [InlineData("HTTP 429 Too Many Requests")]
        [InlineData("Service temporarily unavailable")]
        [InlineData("MyAdminException MyAdminException: MyAdminException: The operation has timed out.")]
        [InlineData("SessionExpiredException: the session has expired.")]
        public async Task LoginFailedException_IsRetriedByNoPolicy_WhateverItsMessage(string message)
        {
            // These policies match message text, and only the exception's own message. The login-failed exception's message
            // is fixed, so to show that every policy excludes it by type, whatever text it carried, the test throws one whose
            // message carries each policy's marker in turn. The provisioning policies search the inner chain instead: see
            // LoginFailedException_IsRetriedByNoProvisioningPolicy_WhateverItsInnerFailure.
            var exceptionHelper = new MyAdminExceptionHelper();
            var logger = LogManager.GetCurrentClassLogger();
            int reauthenticationCount = 0;
            var policyWraps = new[]
            {
                MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICallsWithReauthentication<Exception>(exceptionHelper, logger, _ => { reauthenticationCount++; return Task.CompletedTask; }),
                MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminAPICalls<Exception>(exceptionHelper, logger),
            };

            foreach (var policyWrap in policyWraps)
            {
                int attempts = 0;
                var exception = await Record.ExceptionAsync(() => policyWrap.ExecuteAsync((_, _) =>
                {
                    attempts++;
                    throw new MarkedMyAdminLoginFailedException(message);
                }, MyAdminAPIResilienceHelper.CreateContextWithMethodName("TestMethod", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

                Assert.IsType<MarkedMyAdminLoginFailedException>(exception);
                Assert.Equal(1, attempts);
            }
            Assert.Equal(0, reauthenticationCount);
        }

        public enum InnerFailure
        {
            SessionExpiredAnswer,
            RateLimited,
            ConnectionNotMade,
        }

        [Theory(Timeout = 30000)]
        [InlineData(InnerFailure.SessionExpiredAnswer)]
        [InlineData(InnerFailure.RateLimited)]
        [InlineData(InnerFailure.ConnectionNotMade)]
        public async Task LoginFailedException_IsRetriedByNoProvisioningPolicy_WhateverItsInnerFailure(InnerFailure innerFailure)
        {
            // The provisioning policies search the exception's inner chain for MyAdmin's session-expired answer, an HTTP 429 or
            // a connection that could not be made. A login-failed exception's inner failure is the login's, which may be any of
            // these, so the test throws one with each in turn: the policies must exclude it by type.
            Exception inner = innerFailure switch
            {
                InnerFailure.SessionExpiredAnswer => new WebServerInvokerJsonException("WebServerInvoker exception in a call to 'Authenticate': 'SessionExpiredException SessionExpiredException: SessionExpiredException: the session has expired.'", null, null),
                InnerFailure.RateLimited => new HttpRequestException(HttpRequestError.Unknown, "Too Many Requests", null, HttpStatusCode.TooManyRequests),
                _ => new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made because the target machine actively refused it.", null),
            };
            int reauthenticationCount = 0;
            var policyWrap = MyAdminAPIResilienceHelper.CreateAsyncPolicyWrapForMyAdminProvisioningCalls<Exception>(new MyAdminExceptionHelper(), LogManager.GetCurrentClassLogger(), _ => { reauthenticationCount++; return Task.CompletedTask; });
            var loginFailedException = new MyAdminLoginFailedException(LoginFailureCause.Other, inner);
            int attempts = 0;

            var exception = await Record.ExceptionAsync(() => policyWrap.ExecuteAsync((_, _) =>
            {
                attempts++;
                throw loginFailedException;
            }, MyAdminAPIResilienceHelper.CreateContextWithMethodName("TestMethod", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

            Assert.Same(loginFailedException, exception);
            Assert.Equal(1, attempts);
            Assert.Equal(0, reauthenticationCount);
        }

        /// <summary>
        /// A login-failed exception whose message is the given text, as if the text had reached the message the policies
        /// read.
        /// </summary>
        sealed class MarkedMyAdminLoginFailedException : MyAdminLoginFailedException
        {
            readonly string message;

            public MarkedMyAdminLoginFailedException(string message) : base(LoginFailureCause.Other)
            {
                this.message = message;
            }

            public override string Message => message;
        }
    }
}
