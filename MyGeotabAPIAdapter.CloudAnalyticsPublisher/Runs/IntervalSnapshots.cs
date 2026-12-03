using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// The snapshots tables take on an interval: class S's, each on its own, and class R's on the reference interval when
    /// it's on. A table's snapshot is due once none of its snapshots is unfinished and its last one began reading an
    /// interval ago, or none ever did, by the publisher's clock, which also stamps each snapshot's first read. Each cycle
    /// registers the due ones at its start (<see cref="CycleStartRuns"/>), so a table has one snapshot at a time and a
    /// higher run number never carries older content.
    /// </summary>
    public sealed class IntervalSnapshots
    {
        readonly IPublisherStateStore state;
        readonly IReadOnlyDictionary<string, TimeSpan> intervals;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="IntervalSnapshots"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the unfinished runs and the last starts.</param>
        /// <param name="intervals">Each switched-on table with an interval, and the interval.</param>
        /// <param name="timeProvider">The publisher's clock.</param>
        /// <exception cref="ArgumentException">A table isn't a published unpartitioned one, or an interval isn't
        /// positive.</exception>
        public IntervalSnapshots(IPublisherStateStore state, IReadOnlyDictionary<string, TimeSpan> intervals, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(intervals);
            ArgumentNullException.ThrowIfNull(timeProvider);
            foreach (var (tableName, interval) in intervals)
            {
                if (TableDeclarations.All.SingleOrDefault(table => string.Equals(table.TableName, tableName, StringComparison.Ordinal)) is not TableDeclaration declared || declared.PartitionKey != null)
                {
                    throw new ArgumentException($"{tableName} isn't a published unpartitioned table, so it takes no snapshot on an interval.", nameof(intervals));
                }
                if (interval <= TimeSpan.Zero)
                {
                    throw new ArgumentException($"{tableName}'s snapshot interval isn't positive.", nameof(intervals));
                }
            }
            this.state = state;
            this.intervals = intervals;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// The tables whose snapshot is due now, in catalog order.
        /// </summary>
        public async Task<IReadOnlyList<string>> DueAsync(CancellationToken cancellationToken)
        {
            if (intervals.Count == 0)
            {
                return [];
            }
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var unfinished = (await state.ReadUnfinishedRunsAsync(cancellationToken))
                .Where(run => run.Kind == RunKind.Snapshot)
                .Select(run => run.TableName)
                .ToHashSet(StringComparer.Ordinal);
            var started = (await state.ReadPublishedTablesAsync(cancellationToken)).ToDictionary(row => row.TableName, row => row.LastSnapshotStartedUtc, StringComparer.Ordinal);
            return TableDeclarations.All
                .Where(table => intervals.TryGetValue(table.TableName, out var interval)
                    && unfinished.Contains(table.TableName) == false
                    && (started.GetValueOrDefault(table.TableName) is not DateTime last || now - last >= interval))
                .Select(table => table.TableName)
                .ToList();
        }
    }
}
