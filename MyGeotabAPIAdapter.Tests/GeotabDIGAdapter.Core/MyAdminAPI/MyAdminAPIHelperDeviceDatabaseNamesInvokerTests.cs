using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Geotab.Internal.MyAdmin.APILib.Geotab.MyAdmin.MyAdminApi.ObjectModel;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyAdminAPI;
using Xunit;
using static MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI.MyAdminAPIHelperDataPathCancellationTests;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.MyAdminAPI
{
    /// <summary>
    /// Tests covering which MyAdmin API client the <see cref="MyAdminAPIHelper"/> sends a request through, and so which time limit
    /// applies to it. The client shared by the helper's calls ends a request after 5 minutes, whatever the request's own timeout.
    /// A GetDeviceDatabaseNames request (a lookup of up to 5,000 devices) uses a client of its own, whose timeout is the request's
    /// timeout plus a margin, so that the request's own timeout applies in full. A device provisioning keeps the shared client
    /// and its 5-minute limit. Waiting 5 minutes in a test is too slow, so the tests replace the helper's factory for the
    /// lookup's client with one that records the timeout it is given and creates the real client over an HTTP handler that
    /// counts the requests it sends, so that a test can tell which client a request went through.
    /// </summary>
    public class MyAdminAPIHelperDeviceDatabaseNamesInvokerTests
    {
        const int RequestTimeoutSeconds = 3600;

        /// <summary>
        /// Passes each request on to the stand-in and counts it.
        /// </summary>
        sealed class CountingHandler : DelegatingHandler
        {
            int requestCount;

            public CountingHandler() : base(new HttpClientHandler())
            {
            }

            public int RequestCount => Volatile.Read(ref requestCount);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref requestCount);
                return base.SendAsync(request, cancellationToken);
            }
        }

        static async Task<(MyAdminAPIHelper helper, List<int> invokerTimeoutsMilliseconds, List<CountingHandler> invokerHandlers)> CreateAuthenticatedHelperAsync(MyAdminStandIn standIn)
        {
            var invokerTimeoutsMilliseconds = new List<int>();
            var invokerHandlers = new List<CountingHandler>();
            var helper = new MyAdminAPIHelper(new MyAdminExceptionHelper());
            helper.CreateDeviceDatabaseNamesInvoker = (endpoint, timeoutMilliseconds) =>
            {
                var handler = new CountingHandler();
                lock (invokerTimeoutsMilliseconds)
                {
                    invokerTimeoutsMilliseconds.Add(timeoutMilliseconds);
                    invokerHandlers.Add(handler);
                }
                return new MyAdminInvoker(endpoint, timeoutMilliseconds, handler: handler);
            };
            await helper.AuthenticateMyAdminAPIAsync(standIn.Endpoint, "user", "password", cancellationToken: TestContext.Current.CancellationToken);
            return (helper, invokerTimeoutsMilliseconds, invokerHandlers);
        }

        [Fact(Timeout = 30000)]
        public async Task GetDeviceDatabaseNamesAsync_UsesAClientOfItsOwn_WhoseTimeoutIsTheRequestsTimeoutPlusAMargin()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var standIn = new MyAdminStandIn();
            var (helper, invokerTimeoutsMilliseconds, invokerHandlers) = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.GetDeviceDatabaseNamesAsync(new List<string> { "G9TEST000001" }, RequestTimeoutSeconds, cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            Assert.True(result.ApiDeviceDatabaseOwnerShareds != null, result.ErrorMessage);
            // The stand-in received one data request, and the lookup's own client sent it: the shared client sent none.
            Assert.Equal(1, standIn.DataCount);
            var invokerHandler = Assert.Single(invokerHandlers);
            Assert.Equal(1, invokerHandler.RequestCount);
            var invokerTimeoutMilliseconds = Assert.Single(invokerTimeoutsMilliseconds);
            Assert.Equal((RequestTimeoutSeconds + MyAdminAPIHelper.DeviceDatabaseNamesInvokerTimeoutMarginSeconds) * 1000, invokerTimeoutMilliseconds);
            Assert.True(invokerTimeoutMilliseconds > TimeSpan.FromMinutes(5).TotalMilliseconds, "The lookup's client would end a request before the shared client's 5 minutes.");
        }

        [Fact(Timeout = 30000)]
        public async Task ProvisionDeviceToAccountAsync_KeepsTheSharedClient()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var standIn = new MyAdminStandIn();
            var (helper, invokerTimeoutsMilliseconds, _) = await CreateAuthenticatedHelperAsync(standIn);

            var result = await helper.ProvisionDeviceToAccountAsync(new DbGdaQProvisionDevice { ThirdPartyId = "T00001", ProductId = 1 }, RequestTimeoutSeconds, cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(1, standIn.DataCount);
            Assert.Empty(invokerTimeoutsMilliseconds);
        }
    }
}
