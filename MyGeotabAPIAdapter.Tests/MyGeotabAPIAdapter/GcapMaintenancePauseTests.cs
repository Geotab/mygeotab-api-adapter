using MyGeotabAPIAdapter.Database;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Tests for <see cref="GcapMaintenancePause"/>, the adapter's half of the maintenance handshake for one run: the
    /// request is written whether or not a publisher is present, but only a present one is waited for, until it
    /// acknowledges or goes away; the request is refreshed until the release and never after it, and the release waits for
    /// a refresh in flight; and every failure ends the wait or is logged, never thrown.
    /// </summary>
    public class GcapMaintenancePauseTests
    {
        const string Machine = "ADAPTER-HOST";
        static readonly TimeSpan ShortInterval = TimeSpan.FromMilliseconds(20);

        static Task<GcapMaintenancePause> BeginAsync(FakeMaintenanceRequestStore store, TimeSpan? refreshInterval = null)
        {
            return GcapMaintenancePause.BeginAsync(store, GcapMaintenanceOperation.Level2, Machine, refreshInterval ?? TimeSpan.FromHours(1), TestContext.Current.CancellationToken);
        }

        static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (condition() == false)
            {
                Assert.True(DateTime.UtcNow < deadline, "The condition never held.");
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }
        }

        [Fact]
        public async Task Begin_WithAPublisherPresent_WritesTheRequest_AndWaitsUntilItAcknowledges()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true, AcknowledgedFromRead = 2 };

            var pause = await BeginAsync(store);

            Assert.True(pause.IsWaitingForPublisher);
            Assert.Equal("PUBLISHER-HOST", pause.PublisherMachineName);
            Assert.False(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            Assert.False(pause.IsWaitingForPublisher);
            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            await pause.ReleaseAsync();
            Assert.Equal(new[] { "read", "request Level2 ADAPTER-HOST", "read-ack", "read-ack", "release" }, store.CallsSnapshot());
        }

        [Fact]
        public async Task Begin_WithNoPublisherPresent_StillWritesTheRequest_ButDoesNotWait()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = false };

            var pause = await GcapMaintenancePause.BeginAsync(store, GcapMaintenanceOperation.Partition, Machine, TimeSpan.FromHours(1), TestContext.Current.CancellationToken);

            Assert.False(pause.IsWaitingForPublisher);
            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            await pause.ReleaseAsync();
            Assert.Equal(new[] { "read", "request Partition ADAPTER-HOST", "release" }, store.CallsSnapshot());
        }

        [Fact]
        public async Task WhileWaiting_APublisherThatStopsBeingPresent_IsNoLongerWaitedFor()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var pause = await BeginAsync(store);
            Assert.False(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));

            // Its heartbeat went stale, or it set AckOverdueUtc.
            store.IsPresent = false;

            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            Assert.False(pause.IsWaitingForPublisher);
            await pause.ReleaseAsync();
        }

        [Fact(Timeout = 30000)]
        public async Task StopWaiting_EndsTheWait_ButTheRequestStaysRefreshedUntilTheRelease()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var pause = await BeginAsync(store, ShortInterval);

            pause.StopWaiting();

            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            var refreshesAtStop = store.CallsSnapshot().Count(call => call == "refreshed");
            await WaitUntilAsync(() => store.CallsSnapshot().Count(call => call == "refreshed") >= refreshesAtStop + 2);
            await pause.ReleaseAsync();
            Assert.DoesNotContain("read-ack", store.CallsSnapshot());
        }

        [Fact(Timeout = 30000)]
        public async Task TheRequest_IsRefreshedAtEachInterval_AndNeverAfterTheRelease()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true };
            var pause = await BeginAsync(store, ShortInterval);

            await WaitUntilAsync(() => store.CallsSnapshot().Count(call => call == "refreshed") >= 2);
            await pause.ReleaseAsync();
            var callsAtRelease = store.CallsSnapshot();
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

            Assert.Equal("release", callsAtRelease[^1]);
            Assert.Equal(callsAtRelease, store.CallsSnapshot());
        }

        [Fact(Timeout = 30000)]
        public async Task TheRelease_WaitsForARefreshInFlight_AndIsWrittenAfterIt()
        {
            using var gate = new SemaphoreSlim(0);
            var store = new FakeMaintenanceRequestStore { IsPresent = true, RefreshGate = gate };
            var pause = await BeginAsync(store, ShortInterval);
            await WaitUntilAsync(() => store.CallsSnapshot().Contains("refresh"));

            var release = pause.ReleaseAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
            Assert.DoesNotContain("release", store.CallsSnapshot());
            gate.Release();
            await release;

            Assert.Equal(new[] { "refresh", "refreshed", "release" }, store.CallsSnapshot().Where(call => call is "refresh" or "refreshed" or "release"));
        }

        [Fact(Timeout = 30000)]
        public async Task AFailedRequestWrite_EndsTheWait_StartsNoRefreshes_AndLeavesNothingToRelease()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true, WriteFailure = new InvalidOperationException("The write failed.") };

            var pause = await BeginAsync(store, ShortInterval);

            Assert.False(pause.IsWaitingForPublisher);
            Assert.True(await pause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
            await pause.ReleaseAsync();
            Assert.Equal(new[] { "read", "request Level2 ADAPTER-HOST" }, store.CallsSnapshot());
        }

        [Fact]
        public async Task AFailedRead_EndsTheWait_AtTheStartOrWhileWaiting()
        {
            // At the start: the request is still written, but the run doesn't wait.
            var store = new FakeMaintenanceRequestStore { IsPresent = true, ReadFailure = new InvalidOperationException("The read failed.") };
            var pause = await BeginAsync(store);
            Assert.False(pause.IsWaitingForPublisher);
            await pause.ReleaseAsync();
            Assert.Equal(new[] { "read", "request Level2 ADAPTER-HOST", "release" }, store.CallsSnapshot());

            // While waiting.
            var waitingStore = new FakeMaintenanceRequestStore { IsPresent = true };
            var waitingPause = await BeginAsync(waitingStore);
            waitingStore.ReadFailure = new InvalidOperationException("The read failed.");
            Assert.True(await waitingPause.IsPublisherPausedAsync(TestContext.Current.CancellationToken));
            Assert.False(waitingPause.IsWaitingForPublisher);
            await waitingPause.ReleaseAsync();
        }

        [Fact]
        public async Task FailedRefreshesAndAFailedRelease_ThrowNothing_AndTheRefreshesCarryOn()
        {
            var store = new FakeMaintenanceRequestStore { IsPresent = true, RefreshFailure = new InvalidOperationException("The refresh failed."), ReleaseFailure = new InvalidOperationException("The release failed.") };
            var pause = await BeginAsync(store, ShortInterval);

            await WaitUntilAsync(() => store.CallsSnapshot().Count(call => call == "refreshed") >= 2);
            await pause.ReleaseAsync();

            Assert.Equal("release", store.CallsSnapshot()[^1]);
        }

        [Fact]
        public async Task ReleasingTwice_ReleasesOnce()
        {
            var store = new FakeMaintenanceRequestStore();
            var pause = await BeginAsync(store);

            await pause.ReleaseAsync();
            await pause.ReleaseAsync();

            Assert.Single(store.CallsSnapshot(), call => call == "release");
        }
    }
}
