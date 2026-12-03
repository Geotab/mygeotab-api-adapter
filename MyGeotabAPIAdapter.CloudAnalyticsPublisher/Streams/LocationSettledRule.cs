namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// How a settled location intent ended.
    /// </summary>
    public enum IntentOutcome
    {
        /// <summary>As many of its rows carry its stamp as it targeted.</summary>
        Fulfilled,

        /// <summary>Fewer of its rows carry its stamp than it targeted, a count that has held for the hold time: it's
        /// published with a shortfall.</summary>
        Short,

        /// <summary>None of its rows carry its stamp, and a later intent was first seen fulfilled the hold time before: it
        /// has no rows to publish.</summary>
        Superseded,
    }

    /// <summary>
    /// A settled location intent: its entry, how it ended, and the rows that carry its stamp.
    /// </summary>
    public sealed record SettledIntent(ManifestEntry Entry, IntentOutcome Outcome, long Rows);

    /// <summary>
    /// Decides which of a location stream's next intents are settled, from the rows that carry each one's stamp: an
    /// update stamps every row it targets, but its intent commits first, and on SQL Server a read that overlaps the update
    /// can see part of it. An intent is fulfilled when its rows reach its <c>RecordCount</c>; short when fewer, and the
    /// same count was seen the hold time before; superseded when none, and a later intent was first seen fulfilled the hold
    /// time before, so an update that committed late, after the adapter had moved on, is all but ruled out. The stream
    /// stops at the first intent that's none of these, and takes it up again next cycle.
    /// <para>
    /// What it has seen lives in memory, timed on the provider's monotonic clock: a restart starts the hold time again,
    /// which only delays. Each stream has a rule of its own, since it forgets what it saw before the stream's cursor.
    /// </para>
    /// </summary>
    public sealed class LocationSettledRule
    {
        /// <summary>
        /// How long a short count must hold, and how long before a later intent was first seen fulfilled, before an intent
        /// settles as short or superseded.
        /// </summary>
        public static readonly TimeSpan HoldTime = TimeSpan.FromMinutes(10);

        readonly string tableName;
        readonly TimeProvider timeProvider;
        readonly Dictionary<long, long> firstSeenFulfilled = [];
        readonly Dictionary<long, (long Rows, long Since)> shortCounts = [];

        /// <summary>
        /// Initializes a new instance of the <see cref="LocationSettledRule"/> class.
        /// </summary>
        /// <param name="tableName">The stream's table.</param>
        /// <param name="timeProvider">The clock.</param>
        public LocationSettledRule(string tableName, TimeProvider timeProvider)
        {
            ArgumentException.ThrowIfNullOrEmpty(tableName);
            ArgumentNullException.ThrowIfNull(timeProvider);
            this.tableName = tableName;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// The settled prefix of a stream's next intents.
        /// </summary>
        /// <param name="intents">The intents after the stream's cursor, in id order.</param>
        /// <param name="rowsByStamp">The processed rows in the intents' windows that carry each stamp; a stamp no row
        /// carries may be missing.</param>
        /// <exception cref="InvalidDataException">An entry isn't a location intent with one stamp.</exception>
        public IReadOnlyList<SettledIntent> Settle(IReadOnlyList<ManifestEntry> intents, IReadOnlyDictionary<DateTime, long> rowsByStamp)
        {
            ArgumentNullException.ThrowIfNull(intents);
            ArgumentNullException.ThrowIfNull(rowsByStamp);
            var settled = new List<SettledIntent>();
            if (intents.Count == 0)
            {
                return settled;
            }
            var now = timeProvider.GetTimestamp();
            Forget(intents[0].Id);
            foreach (var intent in intents)
            {
                if (intent.TableName != tableName)
                {
                    throw new ArgumentException($"An intent of {intent.TableName} was given to {tableName}'s rule.", nameof(intents));
                }
                ReadPlanner.RequireLocationIntent(intent);
                if (RowsOf(intent, rowsByStamp) >= intent.RecordCount)
                {
                    firstSeenFulfilled.TryAdd(intent.Id, now);
                }
            }

            for (var index = 0; index < intents.Count; index++)
            {
                var intent = intents[index];
                var rows = RowsOf(intent, rowsByStamp);
                if (rows >= intent.RecordCount)
                {
                    shortCounts.Remove(intent.Id);
                    settled.Add(new SettledIntent(intent, IntentOutcome.Fulfilled, rows));
                    continue;
                }
                if (rows > 0)
                {
                    if (shortCounts.TryGetValue(intent.Id, out var seen) && seen.Rows == rows)
                    {
                        if (timeProvider.GetElapsedTime(seen.Since, now) >= HoldTime)
                        {
                            settled.Add(new SettledIntent(intent, IntentOutcome.Short, rows));
                            continue;
                        }
                    }
                    else
                    {
                        shortCounts[intent.Id] = (rows, now);
                    }
                    break;
                }
                shortCounts.Remove(intent.Id);
                var supersededByLater = false;
                for (var later = index + 1; later < intents.Count; later++)
                {
                    if (firstSeenFulfilled.TryGetValue(intents[later].Id, out var since) && timeProvider.GetElapsedTime(since, now) >= HoldTime)
                    {
                        supersededByLater = true;
                        break;
                    }
                }
                if (supersededByLater == false)
                {
                    break;
                }
                settled.Add(new SettledIntent(intent, IntentOutcome.Superseded, 0));
            }
            return settled;
        }

        static long RowsOf(ManifestEntry intent, IReadOnlyDictionary<DateTime, long> rowsByStamp) => rowsByStamp.TryGetValue(intent.StampMin, out var rows) ? rows : 0;

        // What was seen of intents before the stream's cursor, which it has consumed.
        void Forget(long firstUnconsumedId)
        {
            foreach (var id in firstSeenFulfilled.Keys.Where(id => id < firstUnconsumedId).ToList())
            {
                firstSeenFulfilled.Remove(id);
            }
            foreach (var id in shortCounts.Keys.Where(id => id < firstUnconsumedId).ToList())
            {
                shortCounts.Remove(id);
            }
        }
    }
}
