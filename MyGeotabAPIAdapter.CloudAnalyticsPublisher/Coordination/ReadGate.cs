using NLog;
using System.Data.Common;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination
{
    /// <summary>
    /// One read of the adapter's tables, admitted by the <see cref="ReadGate"/>. Disposing it ends the read.
    /// </summary>
    public interface IGatedRead : IDisposable
    {
        /// <summary>
        /// Cancelled when the gate closes, and when the token the read was entered with is.
        /// </summary>
        CancellationToken Token { get; }

        /// <summary>
        /// Gives the gate the read's connection, which it closes if the read is still open
        /// <see cref="ReadGate.CloseGraceSeconds"/> after the gate closed.
        /// </summary>
        void AttachConnection(DbConnection connection);
    }

    /// <summary>
    /// The gate every read of the adapter's tables passes, which the coordinator closes while the adapter's maintenance
    /// runs. Closing it stops new reads and cancels the open ones; a read still open <see cref="CloseGraceSeconds"/> later
    /// has its connection closed, on the thread pool, so a slow close can't hold up the coordinator. It starts closed, so
    /// nothing reads before the coordinator's first tick has looked for a maintenance request.
    /// </summary>
    public sealed class ReadGate
    {
        /// <summary>
        /// How long a read may stay open after the gate closed before its connection is closed, in seconds.
        /// </summary>
        public const int CloseGraceSeconds = 10;

        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly object sync = new();
        readonly HashSet<GatedRead> openReads = [];
        readonly TimeProvider timeProvider;
        readonly IReadConnectionCloser connectionCloser;
        bool isOpen;
        TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Initializes a new instance of the <see cref="ReadGate"/> class, closed.
        /// </summary>
        public ReadGate(TimeProvider timeProvider, IReadConnectionCloser connectionCloser)
        {
            this.timeProvider = timeProvider;
            this.connectionCloser = connectionCloser;
        }

        /// <summary>
        /// Whether reads may start.
        /// </summary>
        public bool IsOpen
        {
            get
            {
                lock (sync)
                {
                    return isOpen;
                }
            }
        }

        /// <summary>
        /// The last close's grace period, which ends once the connections of the reads still open have been handed to the
        /// thread pool to close; null before the first close with reads open.
        /// </summary>
        internal Task? LastCloseGrace { get; private set; }

        /// <summary>
        /// How many reads are open.
        /// </summary>
        public int OpenReadCount
        {
            get
            {
                lock (sync)
                {
                    return openReads.Count;
                }
            }
        }

        /// <summary>
        /// Waits until the gate is open, then admits a read.
        /// </summary>
        public async Task<IGatedRead> EnterAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task waitForOpen;
                lock (sync)
                {
                    if (isOpen)
                    {
                        var read = new GatedRead(this, cancellationToken);
                        openReads.Add(read);
                        return read;
                    }
                    waitForOpen = opened.Task;
                }
                await waitForOpen.WaitAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Closes the gate: no read starts until it opens, and every open read is cancelled.
        /// </summary>
        public void Close()
        {
            List<GatedRead> cancelled;
            lock (sync)
            {
                if (isOpen == false)
                {
                    return;
                }
                isOpen = false;
                opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                cancelled = [.. openReads];
            }
            foreach (var read in cancelled)
            {
                read.Cancel();
            }
            if (cancelled.Count > 0)
            {
                LastCloseGrace = CloseConnectionsAfterGraceAsync(cancelled);
            }
        }

        /// <summary>
        /// Opens the gate.
        /// </summary>
        public void Open()
        {
            TaskCompletionSource released;
            lock (sync)
            {
                if (isOpen)
                {
                    return;
                }
                isOpen = true;
                released = opened;
            }
            released.TrySetResult();
        }

        async Task CloseConnectionsAfterGraceAsync(List<GatedRead> cancelled)
        {
            await Task.Delay(TimeSpan.FromSeconds(CloseGraceSeconds), timeProvider);
            List<GatedRead> stillOpen;
            lock (sync)
            {
                stillOpen = cancelled.Where(openReads.Contains).ToList();
            }
            if (stillOpen.Count > 0)
            {
                logger.Warn($"{stillOpen.Count.ToString(CultureInfo.InvariantCulture)} read(s) of the adapter's tables were still open {CloseGraceSeconds.ToString(CultureInfo.InvariantCulture)} seconds after the maintenance pause cancelled them; closing their connections.");
            }
            foreach (var connection in stillOpen.Select(read => read.Connection).OfType<DbConnection>())
            {
                _ = Task.Run(() => CloseConnectionAsync(connection));
            }
        }

        async Task CloseConnectionAsync(DbConnection connection)
        {
            try
            {
                await connectionCloser.CloseAsync(connection);
            }
            catch (Exception exception)
            {
                logger.Warn($"Couldn't close the connection of a read of the adapter's tables that ignored the maintenance pause's cancel: {exception.GetType().Name}: {exception.Message}");
            }
        }

        void Exit(GatedRead read)
        {
            lock (sync)
            {
                openReads.Remove(read);
            }
        }

        sealed class GatedRead : IGatedRead
        {
            readonly ReadGate gate;
            readonly CancellationTokenSource cancellationTokenSource;
            readonly object sync = new();
            DbConnection? connection;
            Task? cancelling;
            bool disposed;

            public GatedRead(ReadGate gate, CancellationToken cancellationToken)
            {
                this.gate = gate;
                cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            }

            public CancellationToken Token => cancellationTokenSource.Token;

            /// <summary>
            /// The read's connection, once attached.
            /// </summary>
            public DbConnection? Connection => Volatile.Read(ref connection);

            public void AttachConnection(DbConnection connection)
            {
                Volatile.Write(ref this.connection, connection);
            }

            /// <summary>
            /// Cancels the read. The token's callbacks (a provider's cancel request, for one) run on the thread pool, so a
            /// slow one can't hold up the coordinator.
            /// </summary>
            public void Cancel()
            {
                Task started;
                lock (sync)
                {
                    if (disposed || cancelling != null)
                    {
                        return;
                    }
                    started = cancelling = cancellationTokenSource.CancelAsync();
                }
                _ = started.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            /// <summary>
            /// Ends the read. The token source is disposed once a cancel in progress has run its callbacks.
            /// </summary>
            public void Dispose()
            {
                Task? pending;
                lock (sync)
                {
                    if (disposed)
                    {
                        return;
                    }
                    disposed = true;
                    pending = cancelling;
                }
                gate.Exit(this);
                if (pending == null || pending.IsCompleted)
                {
                    cancellationTokenSource.Dispose();
                }
                else
                {
                    _ = pending.ContinueWith(_ => cancellationTokenSource.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
            }
        }
    }
}
