#nullable enable
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// An <see cref="IGcapMaintenanceRequestStore"/> that plays the Cloud Analytics Publisher for the maintenance handshake's
    /// tests: present or not, acknowledging from a given read of the request on, and recording each call in order
    /// ("read", "read-ack", "request {operation} {machine}", "refresh", "refreshed", "release"). Each kind of call can be
    /// made to fail, and a refresh can be held until the test lets it finish.
    /// </summary>
    internal sealed class FakeMaintenanceRequestStore : IGcapMaintenanceRequestStore
    {
        int acknowledgementReads;
        int refreshes;

        public ConcurrentQueue<string> Calls { get; } = new();
        public Guid RequestId { get; } = Guid.NewGuid();
        public bool IsPresent { get; set; }
        public string MachineName { get; set; } = "PUBLISHER-HOST";

        /// <summary>
        /// The read of the request's acknowledgement (from 1) from which the publisher has acknowledged; never by default.
        /// </summary>
        public int AcknowledgedFromRead { get; set; } = int.MaxValue;

        /// <summary>
        /// When above 0, a read of the request's acknowledgement waits (up to 10 seconds) until that many refreshes have
        /// finished, so that a test can count on them however slowly the machine schedules the refresh loop.
        /// </summary>
        public int AcknowledgementReadsWaitForRefreshes { get; set; }

        public Exception? ReadFailure { get; set; }
        public Exception? WriteFailure { get; set; }
        public Exception? RefreshFailure { get; set; }
        public Exception? ReleaseFailure { get; set; }

        /// <summary>
        /// When set, each refresh waits to enter it before it finishes.
        /// </summary>
        public SemaphoreSlim? RefreshGate { get; set; }

        public string[] CallsSnapshot() => Calls.ToArray();

        public Task<GcapPublisherState> ReadPublisherStateAsync(Guid? requestId, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(requestId == null ? "read" : "read-ack");
            if (ReadFailure != null)
            {
                return Task.FromException<GcapPublisherState>(ReadFailure);
            }
            if (requestId != null && Volatile.Read(ref refreshes) < AcknowledgementReadsWaitForRefreshes)
            {
                return ReadPublisherStateAfterRefreshesAsync(requestId, cancellationToken);
            }
            return Task.FromResult(PublisherState(requestId));
        }

        async Task<GcapPublisherState> ReadPublisherStateAfterRefreshesAsync(Guid? requestId, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (Volatile.Read(ref refreshes) < AcknowledgementReadsWaitForRefreshes)
            {
                await Task.Delay(5, timeout.Token);
            }
            return PublisherState(requestId);
        }

        GcapPublisherState PublisherState(Guid? requestId)
        {
            var isAcknowledged = requestId == RequestId && Interlocked.Increment(ref acknowledgementReads) >= AcknowledgedFromRead;
            return new GcapPublisherState(IsPresent, isAcknowledged, MachineName);
        }

        public Task<Guid> WriteRequestAsync(string operation, string machineName, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue($"request {operation} {machineName}");
            return WriteFailure != null ? Task.FromException<Guid>(WriteFailure) : Task.FromResult(RequestId);
        }

        public async Task<bool> RefreshRequestAsync(Guid requestId, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("refresh");
            if (RefreshGate != null)
            {
                await RefreshGate.WaitAsync(cancellationToken);
            }
            Calls.Enqueue("refreshed");
            Interlocked.Increment(ref refreshes);
            if (RefreshFailure != null)
            {
                throw RefreshFailure;
            }
            return requestId == RequestId;
        }

        public Task<bool> ReleaseAsync(Guid requestId, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("release");
            return ReleaseFailure != null ? Task.FromException<bool>(ReleaseFailure) : Task.FromResult(requestId == RequestId);
        }
    }
}
