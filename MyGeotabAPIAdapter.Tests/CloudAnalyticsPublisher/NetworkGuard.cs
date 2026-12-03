using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Stops any real network request in the test run, so the cloud stores' tests never reach a real endpoint. The AWS
    /// SDK's S3 retry policy answers a 400 that names no region by looking the bucket's region up itself: a presigned
    /// <c>HEAD http://&lt;bucket&gt;.s3.us-east-1.amazonaws.com/</c> from a client it builds, sent through
    /// <see cref="HttpWebRequest"/> rather than the transport a test gives the client, and past every proxy setting.
    /// Every request .NET's own handler sends, from an <see cref="HttpClient"/> or an <see cref="HttpWebRequest"/>,
    /// raises <c>System.Net.Http.HttpRequestOut.Start</c> before its name is resolved; the guard records it and throws
    /// <see cref="HttpRequestException"/> there, so the request fails as an unanswered one would and nothing leaves the
    /// machine. A fake's in-memory handler never raises the event. Requests to this machine itself pass. The guard
    /// stays off when a live store is configured (<c>MYGEOTABAPIADAPTER_TEST_S3_*</c>, <c>..._ADLS_*</c>), since those
    /// tests need the network. The fakes' bucket names start with <c>amzn-s3-demo-</c>, which AWS reserves for
    /// illustration, so a request that escaped could name no real bucket.
    /// </summary>
    static class NetworkGuard
    {
        static readonly object gate = new();
        static readonly ConcurrentQueue<string> stopped = new();
        static IDisposable subscription;

        /// <summary>
        /// The requests the guard stopped, as <c>METHOD scheme://host/path</c>, in order.
        /// </summary>
        public static IReadOnlyList<string> Stopped => stopped.ToArray();

        /// <summary>
        /// Whether the guard is in place: false only when a live store is configured.
        /// </summary>
        public static bool IsActive { get; private set; }

        /// <summary>
        /// Installs the guard when the test assembly loads, before any test runs.
        /// </summary>
        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "The test assembly is the run's own code, and the guard must be in place before any test.")]
        internal static void InstallForTheTestRun() => Install();

        /// <summary>
        /// Installs the guard for the rest of the test run; nothing happens if it's in place.
        /// </summary>
        public static void Install()
        {
            lock (gate)
            {
                if (subscription != null || IsLiveStoreConfigured())
                {
                    return;
                }
                subscription = DiagnosticListener.AllListeners.Subscribe(new ListenerObserver());
                IsActive = true;
            }
        }

        static bool IsLiveStoreConfigured() => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name => name.StartsWith("MYGEOTABAPIADAPTER_TEST_S3_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("MYGEOTABAPIADAPTER_TEST_ADLS_", StringComparison.OrdinalIgnoreCase));

        sealed class ListenerObserver : IObserver<DiagnosticListener>
        {
            public void OnNext(DiagnosticListener listener)
            {
                if (listener.Name == "HttpHandlerDiagnosticListener")
                {
                    listener.Subscribe(new RequestObserver(), (name, _, _) => true);
                }
            }

            public void OnCompleted()
            {
            }

            public void OnError(Exception error)
            {
            }
        }

        sealed class RequestObserver : IObserver<KeyValuePair<string, object>>
        {
            public void OnNext(KeyValuePair<string, object> value)
            {
                if (value.Key != "System.Net.Http.HttpRequestOut.Start" || value.Value?.GetType().GetProperty("Request")?.GetValue(value.Value) is not HttpRequestMessage request || request.RequestUri is not { } uri || uri.IsLoopback)
                {
                    return;
                }
                var target = $"{request.Method} {uri.GetLeftPart(UriPartial.Path)}";
                stopped.Enqueue(target);
                throw new HttpRequestException($"A test tried to reach the network ({target}); the network guard stopped it.");
            }

            public void OnCompleted()
            {
            }

            public void OnError(Exception error)
            {
            }
        }
    }
}
