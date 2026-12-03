using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// An export's current period: the date its chunks' names take, where it ends, and what it reads.
    /// </summary>
    /// <param name="Start">The period's start as the run holds it, its <c>NextPeriodStart</c>.</param>
    /// <param name="End">The first partition boundary above the start, which ends the period; null for the last period.</param>
    /// <param name="Keys">What the period reads: from the later of its start and the run's cutoff, inclusive, up to its end,
    /// exclusive.</param>
    public sealed record ExportPeriod(DateTime Start, DateTime? End, KeyRange Keys);

    /// <summary>
    /// Export periods, which follow the partitions' own boundaries, so each period is one partition and an export's hold
    /// on retirement advances partition by partition. The first boundary above a period's start ends it; the last period
    /// has no end, so rows dated past the newest partition, from a device with a bad clock, are read too. Every period
    /// reads from its start, or the run's cutoff when that's later: under <c>All</c> the first period's start is at or
    /// below every row the table held at registration (<see cref="FirstPeriodStart"/>), so it reads what no lower bound
    /// would, and a row inserted below it since carries a manifest entry above the run's tag.
    /// </summary>
    public static class ExportPeriods
    {
        /// <summary>
        /// The period that starts at <paramref name="nextPeriodStart"/>.
        /// </summary>
        /// <param name="boundaries">The table's partition boundaries, ascending.</param>
        /// <param name="nextPeriodStart">The run's next period's start.</param>
        /// <param name="cutoffFrom">The run's cutoff, if it has one.</param>
        public static ExportPeriod Current(IReadOnlyList<DateTime> boundaries, DateTime nextPeriodStart, DateTime? cutoffFrom)
        {
            ArgumentNullException.ThrowIfNull(boundaries);
            DateTime? end = null;
            foreach (var boundary in boundaries)
            {
                if (boundary > nextPeriodStart)
                {
                    end = boundary;
                    break;
                }
            }
            var from = cutoffFrom is DateTime cutoff && cutoff > nextPeriodStart ? cutoff : nextPeriodStart;
            return new ExportPeriod(nextPeriodStart, end, new KeyRange(new KeyBound(from, true), end is DateTime last ? new KeyBound(last, false) : null));
        }

        /// <summary>
        /// A new export's first period's start, which holds retirement from its registration. Under <c>All</c> (no cutoff):
        /// the table's lowest partition key, floored to the day, or today when the table is empty, so it's at or below every
        /// row the table holds and SQL Server's first partition is held too. With a cutoff: the start of the partition
        /// holding the later of the cutoff and the lowest key, or, before the first boundary, that value floored to the
        /// day.
        /// </summary>
        /// <param name="boundaries">The table's partition boundaries, ascending.</param>
        /// <param name="cutoffFrom">The cutoff; null for everything.</param>
        /// <param name="lowestKey">The table's lowest partition key at registration; null when it's empty.</param>
        /// <param name="todayUtc">Today, UTC.</param>
        public static DateTime FirstPeriodStart(IReadOnlyList<DateTime> boundaries, DateTime? cutoffFrom, DateTime? lowestKey, DateTime todayUtc)
        {
            ArgumentNullException.ThrowIfNull(boundaries);
            if (cutoffFrom is not DateTime cutoff)
            {
                return (lowestKey ?? todayUtc).Date;
            }
            var held = lowestKey is DateTime lowest && lowest > cutoff ? lowest : cutoff;
            DateTime? start = null;
            foreach (var boundary in boundaries)
            {
                if (boundary > held)
                {
                    break;
                }
                start = boundary;
            }
            return start ?? held.Date;
        }

        /// <summary>
        /// The consecutive boundaries that aren't one partition interval apart, as the adapter's partition management makes
        /// them; null when the interval isn't one this release knows.
        /// </summary>
        /// <param name="boundaries">The table's partition boundaries, ascending.</param>
        /// <param name="interval"><c>DBPartitionInfo2</c>'s interval: monthly, weekly or daily.</param>
        public static IReadOnlyList<(DateTime From, DateTime To)>? Irregular(IReadOnlyList<DateTime> boundaries, string? interval)
        {
            ArgumentNullException.ThrowIfNull(boundaries);
            Func<DateTime, DateTime>? next = interval?.Trim().ToLowerInvariant() switch
            {
                "monthly" => boundary => boundary.AddMonths(1),
                "weekly" => boundary => boundary.AddDays(7),
                "daily" => boundary => boundary.AddDays(1),
                _ => null,
            };
            if (next == null)
            {
                return null;
            }
            var irregular = new List<(DateTime, DateTime)>();
            for (var index = 1; index < boundaries.Count; index++)
            {
                if (next(boundaries[index - 1]) != boundaries[index])
                {
                    irregular.Add((boundaries[index - 1], boundaries[index]));
                }
            }
            return irregular;
        }

        /// <summary>
        /// A period's start as its chunks' names carry it.
        /// </summary>
        public static DateOnly NameDate(DateTime periodStart) => DateOnly.FromDateTime(periodStart);

        /// <summary>
        /// A boundary as the log and the warnings print it.
        /// </summary>
        public static string Describe(DateTime boundary) => boundary.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
    }
}
