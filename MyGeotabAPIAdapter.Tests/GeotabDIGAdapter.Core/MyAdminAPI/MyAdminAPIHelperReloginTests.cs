using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering what the MyAdmin API helper's other callers see while one caller's login is under way. The helper is
    /// shared by the DIG Adapter's MyAdmin-dependent services, and its login retries an effectively unlimited number of
    /// times, so a login that keeps failing can last as long as an outage. Until a new login succeeds, the other callers
    /// must keep the last good login: an unauthenticated helper throws an <see cref="InvalidOperationException"/>, which
    /// records a device being provisioned as failed, or ends the adapter's process where a service treats it as fatal.
    /// </summary>
    [Collection(nameof(DIGOrchestratorStopTestCollection))]
    public class MyAdminAPIHelperReloginTests
    {
        // How long a call with an answer to get may take.
        static readonly TimeSpan PromptEndLimit = TimeSpan.FromSeconds(5);

        // How long to wait for something the stand-in is about to see.
        static readonly TimeSpan StandInTimeout = TimeSpan.FromSeconds(10);

        static async Task<MyAdminAPIHelper> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return helper;
        }

        static async Task LookUpAsync(MyAdminAPIHelper helper, string what)
        {
            GetDeviceDatabaseNamesResult lookup = null;
            var exception = await Record.ExceptionAsync(async () => lookup = await helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception == null, $"{what} ended with {exception?.GetType().Name} ({exception?.Message}).");
            Assert.True(lookup.ApiDeviceDatabaseOwnerShareds != null, lookup.ErrorMessage);
        }

        static async Task AssertEndsWithOperationCanceledAsync(Task call, string what)
        {
            var exception = await Record.ExceptionAsync(() => call.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            Assert.True(exception is OperationCanceledException, $"{what} ended with {exception?.GetType().Name ?? "no exception"} ({exception?.Message}), not an OperationCanceledException.");
        }

        [Theory(Timeout = 30000)]
        [InlineData(MyAdminStandIn.Behaviour.Fail)]
        [InlineData(MyAdminStandIn.Behaviour.Hold)]
        public async Task DataCall_WhileAnotherCallsReLoginIsUnderWay_UsesTheLastGoodLogin(MyAdminStandIn.Behaviour laterLogin)
        {
            // A provisioning finds its session expired, so the session-expiry policy logs in again, and MyAdmin either fails
            // that login, so it retries, or holds it. Meanwhile another service looks up device databases. It must find the
            // helper still authenticated with the last good login, not reset. When the provisioning is cancelled (the
            // adapter stopping) in the login's retry wait or during its request, the last good login is still kept.
            using var standIn = new MyAdminStandIn
            {
                Data = MyAdminStandIn.Behaviour.SessionExpired,
                DeviceDatabaseNames = MyAdminStandIn.Behaviour.Succeed,
                LaterAuth = laterLogin,
            };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var reLoginCancellationTokenSource = new CancellationTokenSource();

            var provisioning = helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = "T41403", ProductId = 1 }, cancellationToken: reLoginCancellationTokenSource.Token);
            await standIn.SecondAuthRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);

            try
            {
                await LookUpAsync(helper, "The device database lookup");
                Assert.True(helper.MyAdminAPIIsAuthenticated, "The helper was reset while its re-login was under way.");
                Assert.False(provisioning.IsCompleted, "The provisioning ended although its re-login has not succeeded.");
            }
            finally
            {
                await reLoginCancellationTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => provisioning.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            }

            await AssertEndsWithOperationCanceledAsync(provisioning, "The provisioning");
            Assert.True(helper.MyAdminAPIIsAuthenticated, "The helper was reset by its cancelled re-login.");
            await LookUpAsync(helper, "A device database lookup after the cancelled re-login");
        }

        [Fact(Timeout = 30000)]
        public async Task DataCall_DuringADirectLogin_UsesTheLastGoodLogin()
        {
            // The Orchestrator logs in directly to check that MyAdmin can be reached again, while the services go on running.
            // A data call made while that login is held must find the helper still authenticated.
            using var standIn = new MyAdminStandIn { LaterAuth = MyAdminStandIn.Behaviour.Hold };
            var helper = await CreateAuthenticatedHelperAsync(standIn);
            using var loginCancellationTokenSource = new CancellationTokenSource();

            var login = helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: loginCancellationTokenSource.Token);
            await standIn.SecondAuthRequest.Task.WaitAsync(StandInTimeout, TestContext.Current.CancellationToken);

            try
            {
                await LookUpAsync(helper, "The device database lookup");
                Assert.True(helper.MyAdminAPIIsAuthenticated, "The helper was reset while a direct login was under way.");
            }
            finally
            {
                await loginCancellationTokenSource.CancelAsync();
                await Record.ExceptionAsync(() => login.WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));
            }

            await AssertEndsWithOperationCanceledAsync(login, "The login");
            Assert.True(helper.MyAdminAPIIsAuthenticated, "The helper was reset by the cancelled direct login.");
        }

        [Fact(Timeout = 30000)]
        public async Task Login_ThatGivesUp_ResetsTheAuthentication()
        {
            // A failure the login does not retry (here a MyAdmin error naming an expired session) ends it. Then, as before,
            // the helper is reset, so that the next data call fails at once rather than trying a session that the failed
            // login was meant to replace.
            using var standIn = new MyAdminStandIn { LaterAuth = MyAdminStandIn.Behaviour.SessionExpired };
            var helper = await CreateAuthenticatedHelperAsync(standIn);

            var exception = await Record.ExceptionAsync(() => helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken).WaitAsync(PromptEndLimit, TestContext.Current.CancellationToken));

            Assert.NotNull(exception);
            Assert.False(exception is TimeoutException, "The login did not give up.");
            Assert.False(helper.MyAdminAPIIsAuthenticated);
        }
    }
}
