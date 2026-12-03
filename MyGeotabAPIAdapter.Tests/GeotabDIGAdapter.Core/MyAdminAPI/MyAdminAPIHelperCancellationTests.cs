using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering how <see cref="MyAdminAPIHelper.AuthenticateMyAdminAPIAsync"/> ends when its caller cancels it, as
    /// the DIG Adapter does when it stops. The login retry allows an effectively unlimited number of attempts.
    /// </summary>
    public class MyAdminAPIHelperCancellationTests
    {
        // Nothing listens on port 1 of the loopback address, so every attempt is refused without leaving the machine,
        // and the retry policy retries it.
        const string UnreachableEndpoint = "https://127.0.0.1:1/v2/MyAdminApi.ashx";

        [Fact(Timeout = 60000)]
        public async Task AuthenticationCancelledWhileRetrying_ThrowsOperationCanceled()
        {
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            using var cancellationTokenSource = new CancellationTokenSource();

            var authentication = helper.AuthenticateMyAdminAPIAsync(UnreachableEndpoint, "user", "password", cancellationToken: cancellationTokenSource.Token);

            // Let the first attempt fail and the retry begin before cancelling.
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(authentication.IsCompleted);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => authentication.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.False(helper.MyAdminAPIIsAuthenticated);
        }

        [Fact(Timeout = 60000)]
        public async Task AuthenticationCancelledDuringARequest_EndsTheRequest()
        {
            // A MyAdmin host that accepts the connection and never answers holds a request until the request's own timeout
            // (30 seconds by default). The caller's token must reach the request itself.
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v2/MyAdminApi.ashx";
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            using var cancellationTokenSource = new CancellationTokenSource();

            var authentication = helper.AuthenticateMyAdminAPIAsync(endpoint, "user", "password", cancellationToken: cancellationTokenSource.Token);

            // The request is under way once its connection has been accepted; the host then never sends a byte.
            using var connection = await listener.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await cancellationTokenSource.CancelAsync();

            var exception = await Record.ExceptionAsync(() => authentication.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.IsAssignableFrom<OperationCanceledException>(exception);
            Assert.False(helper.MyAdminAPIIsAuthenticated);
        }
    }
}
