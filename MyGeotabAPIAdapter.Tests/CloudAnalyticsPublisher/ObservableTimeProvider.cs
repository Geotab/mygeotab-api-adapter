using Microsoft.Extensions.Time.Testing;
using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A <see cref="FakeTimeProvider"/> that also reports each timer created through it (every Task.Delay on the provider
    /// creates one), so a test can wait until the code under test is actually waiting before it moves the clock. Moving
    /// the clock before the wait starts would leave the wait for the full delay. Its wall clock can also jump alone, as a
    /// corrected system clock does, so a test can tell code that waits on the monotonic timestamp from code that reads
    /// the wall clock.
    /// </summary>
    sealed class ObservableTimeProvider : TimeProvider
    {
        readonly Channel<TimeSpan> timersCreated = Channel.CreateUnbounded<TimeSpan>();
        TimeSpan wallClockOffset;

        /// <summary>
        /// The fake clock, which only moves when told to.
        /// </summary>
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));

        public override DateTimeOffset GetUtcNow() => Clock.GetUtcNow() + wallClockOffset;

        public override long GetTimestamp() => Clock.GetTimestamp();

        public override long TimestampFrequency => Clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Clock.CreateTimer(callback, state, dueTime, period);
            timersCreated.Writer.TryWrite(dueTime);
            return timer;
        }

        /// <summary>
        /// Waits, in real time, until code under test creates a timer, and returns its due time.
        /// </summary>
        public async Task<TimeSpan> WaitForTimerAsync(TimeSpan? realTimeout = null)
        {
            using var timeout = new CancellationTokenSource(realTimeout ?? TimeSpan.FromSeconds(10));
            return await timersCreated.Reader.ReadAsync(timeout.Token);
        }

        /// <summary>
        /// Moves the fake clock forward: the wall clock, the monotonic timestamp and the timers alike.
        /// </summary>
        public void Advance(TimeSpan delta) => Clock.Advance(delta);

        /// <summary>
        /// Moves the wall clock alone, forward or back; the monotonic timestamp and the timers stay where they are.
        /// </summary>
        public void JumpWallClock(TimeSpan delta) => wallClockOffset += delta;
    }
}
