using System;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Exceptions;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering what the MyAdmin API helper's data calls do when the re-login a session expiry starts is rejected for
    /// good, as it is after the account's password has been changed: MyAdmin answers the login with a
    /// UserAuthenticationException, which the login doesn't retry. The device being provisioned was fine, so the call must
    /// not report it as failed, which records it as failed: it must throw a <see cref="MyAdminLoginFailedException"/>, which
    /// keeps the device queued. Nor may the next call throw an <see cref="InvalidOperationException"/>, which records the
    /// next device as failed too, or send a login for every queued device: repeated logins with a bad password risk locking
    /// the account.
    /// The helper builds its own MyAdmin client, so the tests point it at a local plain-HTTP stand-in for MyAdmin.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class MyAdminAPIHelperAuthFailureTests
    {
        // How long a call may take to end. Nothing it waits for takes longer.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Every data call answers that the session has expired, and every login after the first is rejected.
        /// </summary>
        static MyAdminStandIn CreateStandInWhoseReLoginIsRejected() =>
            new() { Data = MyAdminStandIn.Behaviour.SessionExpired, LaterAuth = MyAdminStandIn.Behaviour.RejectLogin };

        static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        /// <summary>
        /// Provisions a device and returns what the call ended with: its result, its exception, or a
        /// <see cref="TimeoutException"/> if it had not ended within <see cref="PromptEndLimit"/>.
        /// </summary>
        static async Task<(ProvisionDeviceResult Result, Exception Exception)> ProvisionAsync(MyAdminAPIHelper helper, string thirdPartyId, CancellationToken testCancellationToken)
        {
            try
            {
                var result = await helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = thirdPartyId, ProductId = 1 }, cancellationToken: testCancellationToken).WaitAsync(PromptEndLimit, testCancellationToken);
                return (result, null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !testCancellationToken.IsCancellationRequested)
            {
                return (null, exception);
            }
        }

        static string Describe((ProvisionDeviceResult Result, Exception Exception) outcome) =>
            outcome.Exception != null
                ? $"{outcome.Exception.GetType().Name} ({outcome.Exception.Message})"
                : $"IsSuccess = {outcome.Result.IsSuccess}, ErrorSource = {outcome.Result.ErrorSource}, ErrorMessage = '{outcome.Result.ErrorMessage}'";

        /// <summary>
        /// Asserts that the call ended, within <see cref="PromptEndLimit"/>, with a <see cref="MyAdminLoginFailedException"/>
        /// naming rejected credentials: not a result, a <see cref="TimeoutException"/> (the call kept retrying), or a
        /// <see cref="NullReferenceException"/> (it went on without a session).
        /// </summary>
        static void AssertEndsWithLoginFailed((ProvisionDeviceResult Result, Exception Exception) outcome, string what)
        {
            Assert.True(outcome.Exception is MyAdminLoginFailedException, $"{what} ended with {Describe(outcome)}, not a {nameof(MyAdminLoginFailedException)}.");
            Assert.Equal(LoginFailureCause.CredentialsRejected, ((MyAdminLoginFailedException)outcome.Exception).Cause);
        }

        [Fact(Timeout = 30000)]
        public async Task Provisioning_WhoseReLoginIsRejected_IsNotReportedAsFailed()
        {
            // A failed provisioning records the device as failed.
            using var standIn = CreateStandInWhoseReLoginIsRejected();
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var outcome = await ProvisionAsync(helper, "T41553-1", TestContext.Current.CancellationToken);

            Assert.True(standIn.AuthCount >= 2, $"No re-login was attempted (logins: {standIn.AuthCount}); the test's premise does not hold.");
            Assert.False(outcome.Result is { IsSuccess: false }, $"The provisioning whose re-login was rejected was reported as failed: {Describe(outcome)}.");
            AssertEndsWithLoginFailed(outcome, "The provisioning whose re-login was rejected");
        }

        [Fact(Timeout = 30000)]
        public async Task Provisioning_AfterARejectedReLogin_DoesNotThrowInvalidOperation_NorIsReportedAsFailed()
        {
            // The provisioning service records a device whose provisioning throws an InvalidOperationException as failed.
            using var standIn = CreateStandInWhoseReLoginIsRejected();
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            await ProvisionAsync(helper, "T41553-1", TestContext.Current.CancellationToken);
            Assert.True(standIn.AuthCount >= 2, $"No re-login was attempted (logins: {standIn.AuthCount}); the test's premise does not hold.");
            int loginsBefore = standIn.AuthCount;
            int requestsBefore = standIn.DataCount;

            var outcome = await ProvisionAsync(helper, "T41553-2", TestContext.Current.CancellationToken);

            Assert.False(outcome.Exception is InvalidOperationException, $"The next provisioning threw {Describe(outcome)}.");
            Assert.False(outcome.Result is { IsSuccess: false }, $"The next provisioning was reported as failed: {Describe(outcome)}.");
            AssertEndsWithLoginFailed(outcome, "The next provisioning");
            Assert.Equal(loginsBefore, standIn.AuthCount);
            Assert.Equal(requestsBefore, standIn.DataCount);
        }

        [Fact(Timeout = 30000)]
        public async Task Provisionings_AfterARejectedReLogin_DoNotEachSendALogin()
        {
            // A guard rather than a repro: before the fix, the rejected login reset the helper, so the later devices failed
            // without a request. Whatever keeps them queued instead must not send MyAdmin a login with the bad password for
            // each one.
            using var standIn = CreateStandInWhoseReLoginIsRejected();
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            for (int device = 1; device <= 5; device++)
            {
                await ProvisionAsync(helper, $"T41553-{device}", TestContext.Current.CancellationToken);
            }

            Assert.True(standIn.AuthCount <= 2, $"Five provisionings after a session expiry sent {standIn.AuthCount - 1} re-login(s) with a password MyAdmin rejects.");
        }
    }
}
