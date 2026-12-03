namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// The rows every run together may read: a token bucket of <c>MaxRowsPerSecond</c>, filled on the monotonic clock
    /// and holding at most one cadence's worth, so a publisher idle for an hour doesn't then read an hour's worth at once.
    /// It starts full and lasts across cycles. A cycle's runs take at most what it holds as they start, and read for about
    /// a cadence at most, so a cycle reads at most one cadence's worth and its streams wait for about a cadence of runs at
    /// most, not for an export; each page takes what it asks for and gives back what it didn't read. The rate is a
    /// ceiling: when the database reads slower, or a cycle's streams take much of its cadence, the runs read less.
    /// </summary>
    public sealed class RunBudget
    {
        readonly double rowsPerSecond;
        readonly double capacity;
        readonly TimeProvider timeProvider;
        double tokens;
        long filledAt;

        /// <summary>
        /// Initializes a new instance of the <see cref="RunBudget"/> class.
        /// </summary>
        /// <param name="maxRowsPerSecond">The rows a second every run together may read.</param>
        /// <param name="cadence">The cycles' cadence, one of which the bucket holds at most.</param>
        /// <param name="timeProvider">The monotonic clock.</param>
        public RunBudget(int maxRowsPerSecond, TimeSpan cadence, TimeProvider timeProvider)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxRowsPerSecond, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(cadence, TimeSpan.FromSeconds(1));
            ArgumentNullException.ThrowIfNull(timeProvider);
            rowsPerSecond = maxRowsPerSecond;
            capacity = maxRowsPerSecond * cadence.TotalSeconds;
            Cadence = cadence;
            this.timeProvider = timeProvider;
            tokens = capacity;
            filledAt = timeProvider.GetTimestamp();
        }

        /// <summary>
        /// The cycles' cadence: the bucket holds at most its worth, and a cycle's runs read for at most about as long.
        /// </summary>
        public TimeSpan Cadence { get; }

        /// <summary>
        /// The whole rows the bucket holds now.
        /// </summary>
        public long Available
        {
            get
            {
                Fill();
                return (long)Math.Floor(tokens);
            }
        }

        /// <summary>
        /// Takes up to <paramref name="wanted"/> rows: as many whole ones as the bucket holds, so 0 when it holds less
        /// than one.
        /// </summary>
        public int Take(int wanted)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(wanted, 1);
            Fill();
            var taken = (int)Math.Min(wanted, Math.Floor(tokens));
            tokens -= taken;
            return taken;
        }

        /// <summary>
        /// Gives back the rows a page took and didn't read.
        /// </summary>
        public void Return(int unread)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(unread);
            tokens = Math.Min(capacity, tokens + unread);
        }

        void Fill()
        {
            var now = timeProvider.GetTimestamp();
            tokens = Math.Min(capacity, tokens + timeProvider.GetElapsedTime(filledAt, now).TotalSeconds * rowsPerSecond);
            filledAt = now;
        }
    }

    /// <summary>
    /// The daily window, in UTC, outside which exports wait (<c>InitialExport:EnableWindow</c>); snapshots and repairs
    /// run at any time. A window may cross midnight, and one of a whole day is always open.
    /// </summary>
    public sealed class ExportWindow
    {
        readonly TimeSpan start;
        readonly TimeSpan length;

        /// <summary>
        /// Initializes a new instance of the <see cref="ExportWindow"/> class.
        /// </summary>
        /// <param name="enabled">Whether exports wait for the window; when false it's always open.</param>
        /// <param name="startTimeOfDayUtc">Its daily start.</param>
        /// <param name="maxMinutes">Its length.</param>
        public ExportWindow(bool enabled, TimeSpan startTimeOfDayUtc, int maxMinutes)
        {
            if (startTimeOfDayUtc < TimeSpan.Zero || startTimeOfDayUtc >= TimeSpan.FromDays(1))
            {
                throw new ArgumentOutOfRangeException(nameof(startTimeOfDayUtc), startTimeOfDayUtc, "The window starts at a time of day.");
            }
            ArgumentOutOfRangeException.ThrowIfLessThan(maxMinutes, 1);
            Enabled = enabled;
            start = startTimeOfDayUtc;
            length = TimeSpan.FromMinutes(Math.Min(maxMinutes, 1440));
        }

        /// <summary>
        /// A window that's always open.
        /// </summary>
        public static ExportWindow Always { get; } = new(false, TimeSpan.Zero, 1440);

        /// <summary>
        /// Whether exports wait for the window.
        /// </summary>
        public bool Enabled { get; }

        /// <summary>
        /// Whether exports may read at <paramref name="utcNow"/>: within today's window, or yesterday's when it runs past
        /// midnight.
        /// </summary>
        public bool IsOpen(DateTime utcNow)
        {
            if (Enabled == false || length >= TimeSpan.FromDays(1))
            {
                return true;
            }
            var today = utcNow.Date + start;
            return utcNow >= today ? utcNow < today + length : utcNow < today.AddDays(-1) + length;
        }
    }
}
