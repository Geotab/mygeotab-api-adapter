using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The coordinator on a fake store and a fake clock, every path of the handshake's property: a request is acknowledged
    /// only while no read is open, each refresh is answered, a read that won't end makes the acknowledgement overdue once
    /// while the heartbeat carries on, a replaced request keeps the deadline, a release or an abandoned request reopens
    /// the gate and clears the flag, a publisher starting mid-request starts paused, a failing tick leaves the gate as it
    /// was and renews no heartbeat, and a lost lease stops the publisher at once.
    /// </summary>
    public class MaintenanceCoordinatorTests
    {
        static readonly Guid LeaseId = Guid.NewGuid();

        /// <summary>
        /// A store whose writes change its state as the database's would.
        /// </summary>
        sealed class FakeStore : IPublisherLeaseStore
        {
            public bool LeaseHeld { get; set; } = true;
            public Guid? RequestId { get; set; }
            public bool RequestActive { get; set; }
            public bool RequestAbandoned { get; set; }
            public bool RequestAcknowledged { get; set; }
            public bool AckOverdue { get; set; }
            public bool HeartbeatHolds { get; set; } = true;
            public Exception Failure { get; set; }
            public List<string> Calls { get; } = [];

            public int Count(string call) => Calls.Count(entry => entry == call);

            public void WriteRequest(Guid requestId)
            {
                RequestId = requestId;
                RequestActive = true;
                RequestAbandoned = false;
                RequestAcknowledged = false;
            }

            public void RefreshRequest() => RequestAcknowledged = false;

            public void ReleaseRequest() => RequestActive = false;

            public Task<CoordinatorState> ReadCoordinatorStateAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Assert.Equal(LeaseId, leaseId);
                if (Failure != null)
                {
                    throw Failure;
                }
                Calls.Add("read");
                return Task.FromResult(new CoordinatorState
                {
                    LeaseHeld = LeaseHeld,
                    RequestId = RequestId,
                    Operation = "Level2",
                    RequestMachineName = "ADAPTER-HOST",
                    RequestActive = RequestActive,
                    RequestAbandoned = RequestAbandoned,
                    RequestAcknowledged = RequestAcknowledged,
                    AckOverdue = AckOverdue,
                });
            }

            public Task<bool> AcknowledgeAsync(Guid leaseId, Guid requestId, CancellationToken cancellationToken)
            {
                Calls.Add($"ack {requestId}");
                var acknowledged = LeaseHeld && RequestActive && RequestId == requestId;
                if (acknowledged)
                {
                    RequestAcknowledged = true;
                    AckOverdue = false;
                }
                return Task.FromResult(acknowledged);
            }

            public Task<bool> SetAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Calls.Add("overdue");
                var set = LeaseHeld && AckOverdue == false;
                AckOverdue = true;
                return Task.FromResult(set);
            }

            public Task<bool> ClearAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Calls.Add("clear");
                var cleared = AckOverdue;
                AckOverdue = false;
                return Task.FromResult(cleared);
            }

            public Task<bool> HeartbeatAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Assert.Equal(LeaseId, leaseId);
                Calls.Add("heartbeat");
                return Task.FromResult(HeartbeatHolds);
            }

            public Task<LeaseTakeResult> TakeAsync(PublisherIdentity identity, bool allowOtherMachine, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> ReleaseAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        sealed class NoCloser : IReadConnectionCloser
        {
            public Task CloseAsync(System.Data.Common.DbConnection connection) => Task.CompletedTask;
        }

        sealed class RecordingStopper : IPublisherStopper
        {
            readonly CancellationTokenSource stopTokenSource = new();

            public List<(int ExitCode, string Reason)> Stops { get; } = [];
            public CancellationToken StopToken => stopTokenSource.Token;
            public int ExitCode => Stops.Count == 0 ? 0 : Stops[0].ExitCode;
            public void RefuseStart(string reason, Exception exception = null) => Stops.Add((1, reason));
            public void StopAtOnce(string reason, Exception exception = null) => Stops.Add((2, reason));
        }

        sealed class Harness
        {
            public ObservableTimeProvider Time { get; } = new();
            public FakeStore Store { get; } = new();
            public RecordingStopper Stopper { get; } = new();
            public ReadGate Gate { get; }
            public MaintenanceCoordinator Coordinator { get; }

            public Harness()
            {
                Gate = new ReadGate(Time, new NoCloser());
                Coordinator = new MaintenanceCoordinator(Store, LeaseId, Gate, Stopper, Time);
            }

            /// <summary>
            /// Moves the clock one poll forward and runs a tick, as the loop would.
            /// </summary>
            public async Task TickAfterPollAsync()
            {
                Time.Advance(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds));
                await Coordinator.TickAsync(TestContext.Current.CancellationToken);
            }

            public async Task TickForAsync(int seconds)
            {
                for (var elapsed = 0; elapsed < seconds; elapsed += MaintenanceCoordinator.PollSeconds)
                {
                    await TickAfterPollAsync();
                }
            }
        }

        [Fact(Timeout = 60000)]
        public async Task Start_WithNoRequestOpensTheGateBeforeItReturns()
        {
            var harness = new Harness();
            Assert.False(harness.Gate.IsOpen);
            await harness.Coordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.True(harness.Gate.IsOpen);
            Assert.Equal(["read"], harness.Store.Calls);
            await harness.Coordinator.DisposeAsync();
        }

        [Fact(Timeout = 60000)]
        public async Task Start_DuringAnActiveRequestStartsPausedAndAcknowledges()
        {
            var harness = new Harness();
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);
            await harness.Coordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.False(harness.Gate.IsOpen);
            Assert.Equal(["read", $"ack {requestId}"], harness.Store.Calls);
            await harness.Coordinator.DisposeAsync();
        }

        [Fact(Timeout = 60000)]
        public async Task ARequestClosesTheGateCancelsTheReadsAndIsAcknowledgedOnlyOnceTheyEnd()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            var read = await harness.Gate.EnterAsync(TestContext.Current.CancellationToken);
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);

            await harness.TickAfterPollAsync();
            Assert.False(harness.Gate.IsOpen);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (read.Token.IsCancellationRequested == false)
                {
                    await Task.Delay(10, timeout.Token);
                }
            }
            await harness.TickAfterPollAsync();
            Assert.Equal(0, harness.Store.Count($"ack {requestId}"));

            read.Dispose();
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count($"ack {requestId}"));
            await harness.TickForAsync(20);
            Assert.Equal(1, harness.Store.Count($"ack {requestId}"));
            Assert.Equal(0, harness.Store.Count("overdue"));
        }

        [Fact(Timeout = 60000)]
        public async Task EachRefreshIsAnswered()
        {
            var harness = new Harness();
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, harness.Store.Count($"ack {requestId}"));

            for (var refresh = 1; refresh <= 3; refresh++)
            {
                harness.Store.RefreshRequest();
                await harness.TickAfterPollAsync();
                Assert.Equal(1 + refresh, harness.Store.Count($"ack {requestId}"));
            }
            Assert.False(harness.Gate.IsOpen);
        }

        [Fact(Timeout = 60000)]
        public async Task AReadThatWontEndMakesTheAcknowledgementOverdueOnceWhileTheHeartbeatCarriesOn()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            var stuck = await harness.Gate.EnterAsync(TestContext.Current.CancellationToken);
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);

            // The gate closes at 5 seconds; the deadline passes at 65.
            await harness.TickAfterPollAsync();
            await harness.TickForAsync(55);
            Assert.Equal(0, harness.Store.Count("overdue"));
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count("overdue"));
            Assert.True(harness.Store.AckOverdue);

            await harness.TickForAsync(120);
            Assert.Equal(1, harness.Store.Count("overdue"));
            Assert.Equal(0, harness.Store.Count($"ack {requestId}"));
            // A heartbeat every 30 seconds throughout: 185 seconds have passed.
            Assert.Equal(6, harness.Store.Count("heartbeat"));
            Assert.Empty(harness.Stopper.Stops);

            // The read ends at last: the late acknowledgement clears the flag.
            stuck.Dispose();
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count($"ack {requestId}"));
            Assert.False(harness.Store.AckOverdue);
        }

        [Fact(Timeout = 60000)]
        public async Task AReplacedRequestIsAcknowledgedAndKeepsTheDeadline()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            var first = Guid.NewGuid();
            harness.Store.WriteRequest(first);
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count($"ack {first}"));

            var second = Guid.NewGuid();
            harness.Store.WriteRequest(second);
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count($"ack {second}"));
            Assert.False(harness.Gate.IsOpen);

            // With a read stuck since before the first request, the deadline runs from the first close.
            var stuckHarness = new Harness();
            await stuckHarness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            using var stuck = await stuckHarness.Gate.EnterAsync(TestContext.Current.CancellationToken);
            stuckHarness.Store.WriteRequest(first);
            await stuckHarness.TickAfterPollAsync();
            await stuckHarness.TickForAsync(40);
            stuckHarness.Store.WriteRequest(second);
            await stuckHarness.TickForAsync(20);
            Assert.Equal(1, stuckHarness.Store.Count("overdue"));
        }

        [Fact(Timeout = 60000)]
        public async Task AReleaseOpensTheGateAndClearsTheOverdueFlag()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            var stuck = await harness.Gate.EnterAsync(TestContext.Current.CancellationToken);
            harness.Store.WriteRequest(Guid.NewGuid());
            await harness.TickAfterPollAsync();
            await harness.TickForAsync(60);
            Assert.True(harness.Store.AckOverdue);

            harness.Store.ReleaseRequest();
            await harness.TickAfterPollAsync();
            Assert.True(harness.Gate.IsOpen);
            Assert.False(harness.Store.AckOverdue);
            Assert.Equal(1, harness.Store.Count("clear"));
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count("clear"));
            stuck.Dispose();
        }

        [Fact(Timeout = 60000)]
        public async Task AnAbandonedRequestOpensTheGate()
        {
            var harness = new Harness();
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            Assert.False(harness.Gate.IsOpen);

            harness.Store.RequestActive = false;
            harness.Store.RequestAbandoned = true;
            await harness.TickAfterPollAsync();
            Assert.True(harness.Gate.IsOpen);
        }

        [Fact(Timeout = 60000)]
        public async Task AFailingTickLeavesTheGateAsItWasAndRenewsNoHeartbeat()
        {
            var harness = new Harness();
            var requestId = Guid.NewGuid();
            harness.Store.WriteRequest(requestId);
            await harness.Coordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.False(harness.Gate.IsOpen);

            harness.Store.Failure = new TimeoutException("the database didn't answer");
            harness.Store.ReleaseRequest();
            for (var tick = 0; tick < 12; tick++)
            {
                Assert.Equal(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds), await harness.Time.WaitForTimerAsync());
                harness.Time.Advance(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds));
            }
            Assert.Equal(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds), await harness.Time.WaitForTimerAsync());
            Assert.False(harness.Gate.IsOpen);
            Assert.Equal(0, harness.Store.Count("heartbeat"));

            harness.Store.Failure = null;
            harness.Time.Advance(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds));
            Assert.Equal(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds), await harness.Time.WaitForTimerAsync());
            Assert.True(harness.Gate.IsOpen);
            Assert.Equal(1, harness.Store.Count("heartbeat"));
            await harness.Coordinator.DisposeAsync();

            // An open gate stays open through failures too.
            var open = new Harness();
            await open.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            open.Store.Failure = new TimeoutException("the database didn't answer");
            await Assert.ThrowsAsync<TimeoutException>(() => open.TickAfterPollAsync());
            Assert.True(open.Gate.IsOpen);
        }

        [Fact(Timeout = 60000)]
        public async Task ALeaseLostToAnotherPublisherStopsAtOnceAndClosesTheGate()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            Assert.True(harness.Gate.IsOpen);
            harness.Store.LeaseHeld = false;
            await harness.TickAfterPollAsync();
            Assert.False(harness.Gate.IsOpen);
            var (exitCode, reason) = Assert.Single(harness.Stopper.Stops);
            Assert.Equal(2, exitCode);
            Assert.Contains("no longer this publisher's", reason);

            var calls = harness.Store.Calls.Count;
            await harness.TickForAsync(60);
            Assert.Equal(calls, harness.Store.Calls.Count);

            var heartbeatLost = new Harness();
            await heartbeatLost.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            heartbeatLost.Store.HeartbeatHolds = false;
            await heartbeatLost.TickForAsync(30);
            Assert.Equal(1, heartbeatLost.Store.Count("heartbeat"));
            Assert.Equal(2, Assert.Single(heartbeatLost.Stopper.Stops).ExitCode);
            Assert.False(heartbeatLost.Gate.IsOpen);
        }

        [Fact(Timeout = 60000)]
        public async Task TheHeartbeatIsRenewedEveryThirtySecondsOnTheMonotonicClock()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            await harness.TickForAsync(25);
            Assert.Equal(0, harness.Store.Count("heartbeat"));
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count("heartbeat"));
            await harness.TickForAsync(65);
            Assert.Equal(3, harness.Store.Count("heartbeat"));
        }

        [Fact(Timeout = 60000)]
        public async Task TheDeadlineAndTheHeartbeat_RunOnTheMonotonicTimestamp_NotTheWallClock()
        {
            var harness = new Harness();
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            var stuck = await harness.Gate.EnterAsync(TestContext.Current.CancellationToken);
            harness.Store.WriteRequest(Guid.NewGuid());
            // The gate closes at 5 seconds.
            await harness.TickAfterPollAsync();
            Assert.False(harness.Gate.IsOpen);

            // A wall clock corrected an hour forward passes neither the deadline nor the heartbeat's due time.
            harness.Time.JumpWallClock(TimeSpan.FromHours(1));
            await harness.Coordinator.TickAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, harness.Store.Count("overdue"));
            Assert.Equal(0, harness.Store.Count("heartbeat"));

            // One corrected back two hours delays neither: overdue at 65 seconds, a heartbeat at 30 and at 60.
            harness.Time.JumpWallClock(TimeSpan.FromHours(-2));
            await harness.TickForAsync(55);
            Assert.Equal(0, harness.Store.Count("overdue"));
            await harness.TickAfterPollAsync();
            Assert.Equal(1, harness.Store.Count("overdue"));
            Assert.Equal(2, harness.Store.Count("heartbeat"));
            stuck.Dispose();
        }

        [Fact(Timeout = 60000)]
        public async Task TheLoopTicksEveryPollUntilStopped()
        {
            var harness = new Harness();
            await harness.Coordinator.StartAsync(TestContext.Current.CancellationToken);
            for (var tick = 1; tick <= 3; tick++)
            {
                Assert.Equal(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds), await harness.Time.WaitForTimerAsync());
                Assert.Equal(tick, harness.Store.Count("read"));
                harness.Time.Advance(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds));
            }
            Assert.Equal(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds), await harness.Time.WaitForTimerAsync());
            Assert.Equal(4, harness.Store.Count("read"));
            await harness.Coordinator.StopAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            harness.Time.Advance(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds * 3));
            Assert.Equal(4, harness.Store.Count("read"));
            await harness.Coordinator.DisposeAsync();
        }
    }
}
