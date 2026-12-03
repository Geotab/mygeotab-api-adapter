using System;
using System.Net.Http;
using System.Reflection;
using MyGeotabAPIAdapter.DIGAPI;
using MyGeotabAPIAdapter.Logging;
using Xunit;

namespace MyGeotabAPIAdapter.Tests.GeotabDIGAdapter.Core.DIGAPI
{
    /// <summary>
    /// Tests covering the DIG API request limit: the timeout of the <see cref="HttpClient"/> that
    /// <see cref="DIGAPIHelper.CreateHttpClient"/> builds, which the DIG Adapter uses for its DIG API requests, and which a
    /// <see cref="DIGAPIHelper"/> created without a client uses too. The limit is set on purpose, not left to the
    /// <see cref="HttpClient"/> default, and no setting changes it.
    /// </summary>
    public class DIGAPIHelperRequestTimeoutTests
    {
        [Fact]
        public void CreateHttpClient_TimeoutIsTheRequestLimitOfOneHundredSeconds()
        {
            using var httpClient = DIGAPIHelper.CreateHttpClient();

            Assert.Equal(100, DIGAPIHelper.RequestTimeoutSeconds);
            Assert.Equal(TimeSpan.FromSeconds(100), httpClient.Timeout);
        }

        [Fact]
        public void Constructor_WithoutAClient_UsesAClientWhoseTimeoutIsTheRequestLimit()
        {
            // The helper's client is private and is only reached through a request; reading the field avoids needing an
            // endpoint. Compared with the constant, not with 100, so that a fallback to a default HttpClient (whose timeout
            // is also 100 seconds) is caught if the constant ever differs from it.
            var helper = new DIGAPIHelper(new DIGExceptionHelper(), rateLimiter: null, httpClient: null);

            var httpClientField = typeof(DIGAPIHelper).GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(httpClientField);
            var httpClient = Assert.IsType<HttpClient>(httpClientField.GetValue(helper));
            Assert.Equal(TimeSpan.FromSeconds(DIGAPIHelper.RequestTimeoutSeconds), httpClient.Timeout);
        }
    }
}
