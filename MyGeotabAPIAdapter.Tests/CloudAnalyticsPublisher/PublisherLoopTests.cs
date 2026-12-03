using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The publisher's cycle loop, on a fake clock: a cycle starts the cadence after the previous one started, or at once
    /// after a cycle that ran past the cadence or stopped at its cap; a failed cycle is retried after the back-off, which a
    /// success resets, and a destination's refusal at the back-off's cap; a stop at once ends the loop through the
    /// stopper; a shutdown ends it quietly.
    /// </summary>
    public class PublisherLoopTests
    {
        static readonly TimeSpan Cadence = TimeSpan.FromSeconds(60);

        sealed class ScriptedCycle(Func<int, CancellationToken, CycleOutcome> behaviour) : IPublishCycle
        {
            readonly Channel<int> calls = Channel.CreateUnbounded<int>();
            int callCount;

            public int CallCount => Volatile.Read(ref callCount);

            public Task<CycleOutcome> RunAsync(CancellationToken cancellationToken)
            {
                var call = Interlocked.Increment(ref callCount);
                calls.Writer.TryWrite(call);
                return Task.FromResult(behaviour(call, cancellationToken));
            }

            public async Task<int> WaitForCallAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                return await calls.Reader.ReadAsync(timeout.Token);
            }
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

        [Fact]
        public async Task AnIdleCycleIsFollowedByTheNextTheCadenceAfterItStarted()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => CycleOutcome.NothingToDo);
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(Cadence, await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(1, cycle.CallCount);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(2, await cycle.WaitForCallAsync());

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ACyclesOwnDurationCountsTowardsTheCadence()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) =>
            {
                time.Advance(TimeSpan.FromSeconds(20));
                return CycleOutcome.Published;
            });
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(40), await time.WaitForTimerAsync());

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ACycleLongerThanTheCadenceIsFollowedAtOnce()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) =>
            {
                if (call == 1)
                {
                    time.Advance(TimeSpan.FromSeconds(70));
                }
                return CycleOutcome.Published;
            });
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(2, await cycle.WaitForCallAsync());
            Assert.Equal(Cadence, await time.WaitForTimerAsync());
            Assert.Equal(2, cycle.CallCount);

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ACycleToBeBuiltAgainIsFollowedAtOnce()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => call == 1 ? CycleOutcome.Rebuild : CycleOutcome.NothingToDo);
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(2, await cycle.WaitForCallAsync());
            Assert.Equal(Cadence, await time.WaitForTimerAsync());

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ACycleThatStoppedAtItsCapIsFollowedAtOnce()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => call == 1 ? CycleOutcome.StoppedAtCap : CycleOutcome.NothingToDo);
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(2, await cycle.WaitForCallAsync());
            Assert.Equal(Cadence, await time.WaitForTimerAsync());

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task AFailedCycleIsRetriedAfterTheBackOffWhichASuccessResets()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => call switch
            {
                1 => throw new AggregateException(new DatabaseConnectionException("An exception occurred while attempting to get an open database connection.")),
                2 => throw new TimeoutException("The operation has timed out."),
                3 => CycleOutcome.NothingToDo,
                _ => throw new InvalidOperationException("A bug."),
            });
            var stopper = new RecordingStopper();
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(2, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(10), await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(3, await cycle.WaitForCallAsync());
            Assert.Equal(Cadence, await time.WaitForTimerAsync());
            time.Advance(Cadence);
            Assert.Equal(4, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), await time.WaitForTimerAsync());
            Assert.Empty(stopper.Stops);

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ADestinationsRefusalIsRetriedAtTheCap_AndAPassingDestinationFailureAfterTheBackOff()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => call switch
            {
                1 => throw new DestinationException("Publishing s3://b/k failed: S3 answered 403 AccessDenied.", isPermanent: true),
                2 => throw new DestinationException("Publishing s3://b/k failed: S3 answered 503 SlowDown.", isPermanent: false),
                _ => CycleOutcome.NothingToDo,
            });
            var stopper = new RecordingStopper();
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(BackOff.MaximumDelay, await time.WaitForTimerAsync());
            time.Advance(BackOff.MaximumDelay);
            Assert.Equal(2, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(10), await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(3, await cycle.WaitForCallAsync());
            Assert.Empty(stopper.Stops);

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task AnInterruptedCycleIsRetriedAfterTheBackOff()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => call == 1 ? throw new OperationCanceledException("A read was cancelled for a maintenance pause.") : CycleOutcome.NothingToDo);
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, new RecordingStopper(), time).RunAsync(stopping.Token);

            Assert.Equal(1, await cycle.WaitForCallAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), await time.WaitForTimerAsync());
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(2, await cycle.WaitForCallAsync());

            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task AStopAtOnceEndsTheLoopThroughTheStopper()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => throw new AggregateException(new PublisherStopException("Another publisher took the lease.")));
            var stopper = new RecordingStopper();
            using var stopping = new CancellationTokenSource();

            await new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(1, cycle.CallCount);
            Assert.Equal([(2, "Another publisher took the lease.")], stopper.Stops);
        }

        [Fact]
        public async Task ARefusalInThePreparationEndsTheLoopThroughTheStopper_WithExitOne()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => throw new StartupRefusedException("The marker's layout is unknown.", null));
            var stopper = new RecordingStopper();
            using var stopping = new CancellationTokenSource();

            await new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(1, cycle.CallCount);
            Assert.Equal([(1, "The marker's layout is unknown.")], stopper.Stops);
        }

        [Fact]
        public async Task AStopWhileWaitingEndsTheLoopQuietly()
        {
            var time = new ObservableTimeProvider();
            var cycle = new ScriptedCycle((call, cancellationToken) => CycleOutcome.NothingToDo);
            var stopper = new RecordingStopper();
            using var stopping = new CancellationTokenSource();
            var loopTask = new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token);

            Assert.Equal(Cadence, await time.WaitForTimerAsync());
            await stopping.CancelAsync();
            await loopTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(1, cycle.CallCount);
            Assert.Empty(stopper.Stops);
        }

        [Fact]
        public async Task AShutdownDuringACycleEndsTheLoopQuietly()
        {
            var time = new ObservableTimeProvider();
            using var stopping = new CancellationTokenSource();
            var cycle = new ScriptedCycle((call, cancellationToken) =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(cancellationToken);
            });
            var stopper = new RecordingStopper();

            await new PublisherLoop(cycle, Cadence, stopper, time).RunAsync(stopping.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(1, cycle.CallCount);
            Assert.Empty(stopper.Stops);
        }

        [Fact]
        public async Task ALoopAskedToStopBeforeItStartsRunsNoCycle()
        {
            var cycle = new ScriptedCycle((call, cancellationToken) => CycleOutcome.NothingToDo);
            await new PublisherLoop(cycle, Cadence, new RecordingStopper(), new ObservableTimeProvider()).RunAsync(new CancellationToken(canceled: true));
            Assert.Equal(0, cycle.CallCount);
        }
    }
}
