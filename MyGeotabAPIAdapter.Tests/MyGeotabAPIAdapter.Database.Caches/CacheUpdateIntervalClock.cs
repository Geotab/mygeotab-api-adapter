using Moq;
using MyGeotabAPIAdapter.Helpers;
using System;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Stands in for a database cache's update interval, so that a test can let it pass without waiting: an update made
    /// at or before the time given to <see cref="PassTheIntervalAsync"/> is out of date, and any later one is not.
    /// </summary>
    sealed class CacheUpdateIntervalClock
    {
        DateTime staleThrough = DateTime.MinValue;

        /// <summary>
        /// A date-time helper for the cache, whose interval check follows this clock.
        /// </summary>
        public IDateTimeHelper CreateDateTimeHelper()
        {
            var dateTimeHelper = new Mock<IDateTimeHelper>();
            dateTimeHelper
                .Setup(helper => helper.TimeIntervalHasElapsed(It.IsAny<DateTime>(), It.IsAny<DateTimeIntervalType>(), It.IsAny<int>()))
                .Returns((DateTime startTimeUtc, DateTimeIntervalType dateTimeIntervalType, int interval) => startTimeUtc <= staleThrough);
            return dateTimeHelper.Object;
        }

        /// <summary>
        /// Lets the interval pass for an update made at <paramref name="lastUpdated"/>. Returns once the clock has moved
        /// on, so that the next update's time, which the caches take from <see cref="DateTime.UtcNow"/>, is later.
        /// </summary>
        public async Task PassTheIntervalAsync(DateTime lastUpdated)
        {
            staleThrough = lastUpdated;
            while (DateTime.UtcNow <= staleThrough)
            {
                await Task.Delay(1);
            }
        }
    }
}
