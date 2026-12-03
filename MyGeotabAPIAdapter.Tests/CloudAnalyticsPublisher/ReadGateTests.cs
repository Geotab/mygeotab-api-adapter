using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The read gate: closed at first, so nothing reads before the coordinator's first tick; closing cancels the open
    /// reads and holds new ones until it opens; a read still open 10 seconds after the close has its connection closed,
    /// and no other read's.
    /// </summary>
    public class ReadGateTests
    {
        /// <summary>
        /// A connection that only records its disposal.
        /// </summary>
        sealed class RecordingConnection : DbConnection
        {
            readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool WasDisposed => disposed.Task.IsCompleted;
            public Task WaitForDisposalAsync() => disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            public override string ConnectionString { get; set; } = string.Empty;
            public override string Database => "test";
            public override string DataSource => "test";
            public override string ServerVersion => "test";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                disposed.TrySetResult();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Closes a connection by disposing it.
        /// </summary>
        sealed class DisposingCloser : IReadConnectionCloser
        {
            public Task CloseAsync(DbConnection connection)
            {
                connection.Dispose();
                return Task.CompletedTask;
            }
        }

        static async Task WaitUntilAsync(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (condition() == false)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        [Fact]
        public async Task StartsClosedAndAdmitsReadsOnceOpen()
        {
            var gate = new ReadGate(new ObservableTimeProvider(), new DisposingCloser());
            Assert.False(gate.IsOpen);
            var entering = gate.EnterAsync(TestContext.Current.CancellationToken);
            Assert.False(entering.IsCompleted);

            gate.Open();
            var read = await entering;
            Assert.True(gate.IsOpen);
            Assert.Equal(1, gate.OpenReadCount);
            using (await gate.EnterAsync(TestContext.Current.CancellationToken))
            {
                Assert.Equal(2, gate.OpenReadCount);
            }
            read.Dispose();
            read.Dispose();
            Assert.Equal(0, gate.OpenReadCount);
        }

        [Fact]
        public async Task ClosingCancelsTheOpenReadsAndHoldsNewOnesUntilItOpens()
        {
            var gate = new ReadGate(new ObservableTimeProvider(), new DisposingCloser());
            gate.Open();
            var read = await gate.EnterAsync(TestContext.Current.CancellationToken);
            Assert.False(read.Token.IsCancellationRequested);

            gate.Close();
            await WaitUntilAsync(() => read.Token.IsCancellationRequested);
            var waiting = gate.EnterAsync(TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(1, gate.OpenReadCount);
            read.Dispose();
            Assert.Equal(0, gate.OpenReadCount);
            Assert.False(waiting.IsCompleted);

            gate.Open();
            using var next = await waiting;
            Assert.False(next.Token.IsCancellationRequested);
        }

        [Fact]
        public async Task AReadFollowsTheTokenItEnteredWith()
        {
            var gate = new ReadGate(new ObservableTimeProvider(), new DisposingCloser());
            gate.Open();
            using var caller = new CancellationTokenSource();
            using var read = await gate.EnterAsync(caller.Token);
            await caller.CancelAsync();
            Assert.True(read.Token.IsCancellationRequested);
            Assert.True(gate.IsOpen);
        }

        [Fact]
        public async Task WaitingToEnterHonoursItsToken()
        {
            var gate = new ReadGate(new ObservableTimeProvider(), new DisposingCloser());
            using var caller = new CancellationTokenSource();
            var entering = gate.EnterAsync(caller.Token);
            await caller.CancelAsync();
            var cancelled = false;
            try
            {
                await entering;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Assert.True(cancelled);
            gate.Open();
            Assert.Equal(0, gate.OpenReadCount);
        }

        [Fact]
        public async Task AReadStillOpenTenSecondsAfterTheCloseHasItsConnectionClosed()
        {
            var time = new ObservableTimeProvider();
            var gate = new ReadGate(time, new DisposingCloser());
            gate.Open();
            var stuck = await gate.EnterAsync(TestContext.Current.CancellationToken);
            var stuckConnection = new RecordingConnection();
            stuck.AttachConnection(stuckConnection);
            var prompt = await gate.EnterAsync(TestContext.Current.CancellationToken);
            var promptConnection = new RecordingConnection();
            prompt.AttachConnection(promptConnection);
            var unattached = await gate.EnterAsync(TestContext.Current.CancellationToken);

            gate.Close();
            Assert.Equal(TimeSpan.FromSeconds(ReadGate.CloseGraceSeconds), await time.WaitForTimerAsync());
            prompt.Dispose();
            time.Advance(TimeSpan.FromSeconds(ReadGate.CloseGraceSeconds - 1));
            Assert.False(gate.LastCloseGrace.IsCompleted);
            Assert.False(stuckConnection.WasDisposed);

            time.Advance(TimeSpan.FromSeconds(1));
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the gate's own grace period, which the test waits out.
            await gate.LastCloseGrace.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            await stuckConnection.WaitForDisposalAsync();
            Assert.False(promptConnection.WasDisposed);
            Assert.Equal(2, gate.OpenReadCount);
            stuck.Dispose();
            unattached.Dispose();
            Assert.Equal(0, gate.OpenReadCount);
        }

        [Fact]
        public async Task AReadAdmittedAfterTheGateReopensIsLeftAlone()
        {
            var time = new ObservableTimeProvider();
            var gate = new ReadGate(time, new DisposingCloser());
            gate.Open();
            var old = await gate.EnterAsync(TestContext.Current.CancellationToken);
            old.AttachConnection(new RecordingConnection());

            gate.Close();
            await time.WaitForTimerAsync();
            old.Dispose();
            gate.Open();
            using var fresh = await gate.EnterAsync(TestContext.Current.CancellationToken);
            var freshConnection = new RecordingConnection();
            fresh.AttachConnection(freshConnection);

            time.Advance(TimeSpan.FromSeconds(ReadGate.CloseGraceSeconds));
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the gate's own grace period, which the test waits out.
            await gate.LastCloseGrace.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            Assert.False(freshConnection.WasDisposed);
            Assert.False(fresh.Token.IsCancellationRequested);
        }

        [Fact]
        public void ClosingAClosedGateOrOpeningAnOpenOneChangesNothing()
        {
            var gate = new ReadGate(new ObservableTimeProvider(), new DisposingCloser());
            gate.Close();
            Assert.False(gate.IsOpen);
            Assert.Null(gate.LastCloseGrace);
            gate.Open();
            gate.Open();
            Assert.True(gate.IsOpen);
            gate.Close();
            Assert.Null(gate.LastCloseGrace);
        }
    }
}
