using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Holds the records of a feed (StatusData or FaultData) whose diagnostic is not yet in the adapter database, so that the processor that owns it can write each of them, once, with the first batch after its diagnostic arrives, instead of skipping it while the saved feed version moves past it. Bounded by age, measured on an active clock (<see cref="Advance"/>), and by count, so that a diagnostic that never arrives neither holds memory nor stalls the feed. One instance per processor, owned by it; not thread-safe by design, since the processor's loop is its only caller.
    /// </summary>
    /// <typeparam name="TItem">What the processor needs to map a held record once its diagnostic arrives.</typeparam>
    internal sealed class UnresolvedDiagnosticRecordBuffer<TItem>
    {
        /// <summary>
        /// The active age at which a held record is given up on and skipped. Fixed, and independent of every setting: the Diagnostic cache's update interval may be set to as much as a week.
        /// </summary>
        public static readonly TimeSpan MaximumActiveAge = TimeSpan.FromMinutes(60);

        /// <summary>
        /// The most that one call of <see cref="Advance"/> adds to the active clock. A database maintenance pause, an outage or a long feed interval therefore counts as at most this, which leaves the Diagnostic cache service time for its update after the pause before any held record can expire.
        /// </summary>
        public static readonly TimeSpan MaximumAdvancePerIteration = TimeSpan.FromMinutes(2);

        /// <summary>
        /// The most records held at once, not counting those being written.
        /// </summary>
        public const int Capacity = 50000;

        /// <summary>
        /// How long, on the active clock, a diagnostic given up on stays remembered after the last time its records were checked against it (<see cref="IsGivenUp"/>).
        /// </summary>
        public static readonly TimeSpan GivenUpMemory = TimeSpan.FromHours(1);

        /// <summary>
        /// The least time, on the real clock, between two forced refreshes of the database cache of diagnostic Ids, each of which reads the whole DiagnosticIds2 table.
        /// </summary>
        public static readonly TimeSpan MinimumIntervalBetweenForcedCacheRefreshes = TimeSpan.FromMinutes(1);

        readonly TimeProvider timeProvider;
        readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        readonly Dictionary<string, TimeSpan> givenUpDiagnosticIds = new(StringComparer.Ordinal);
        long? lastAdvanceTimestamp;
        long? lastForcedCacheRefreshTimestamp;
        long nextSequence;

        /// <summary>
        /// Initializes a new instance of the <see cref="UnresolvedDiagnosticRecordBuffer{TItem}"/> class.
        /// </summary>
        /// <param name="timeProvider">The clock that drives the active clock and the forced refresh throttle.</param>
        public UnresolvedDiagnosticRecordBuffer(TimeProvider timeProvider)
        {
            this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        }

        /// <summary>
        /// The time on the active clock: the sum of the time between calls of <see cref="Advance"/>, each capped at <see cref="MaximumAdvancePerIteration"/>.
        /// </summary>
        public TimeSpan ActiveTime { get; private set; }

        /// <summary>
        /// The number of records held.
        /// </summary>
        public int Count => entries.Count;

        /// <summary>
        /// A snapshot of the records held, oldest first.
        /// </summary>
        public IReadOnlyList<Entry> Entries => entries.Values.OrderBy(entry => entry.DeferredAt).ThenBy(entry => entry.Sequence).ToList();

        /// <summary>
        /// Adds the time since the previous call, capped at <see cref="MaximumAdvancePerIteration"/>, to the active clock. The processor calls it once per iteration; the first call only starts the clock.
        /// </summary>
        public void Advance()
        {
            var now = timeProvider.GetTimestamp();
            if (lastAdvanceTimestamp != null)
            {
                var elapsed = timeProvider.GetElapsedTime(lastAdvanceTimestamp.Value, now);
                if (elapsed > MaximumAdvancePerIteration)
                {
                    elapsed = MaximumAdvancePerIteration;
                }
                if (elapsed > TimeSpan.Zero)
                {
                    ActiveTime += elapsed;
                }
            }
            lastAdvanceTimestamp = now;
        }

        /// <summary>
        /// Removes the records with the given record Ids, delivered again by the feed, so that each is handled from its new copy only. Returns the deferral time of each one removed, by record Id, for <see cref="Add"/> to keep its age if it is held again.
        /// </summary>
        public Dictionary<string, TimeSpan> Supersede(IEnumerable<string> recordIds)
        {
            var superseded = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
            foreach (var recordId in recordIds)
            {
                if (entries.Remove(recordId, out var entry))
                {
                    superseded[recordId] = entry.DeferredAt;
                }
            }
            return superseded;
        }

        /// <summary>
        /// Holds a record. <paramref name="deferredAt"/>, if given, is the deferral time of a superseded copy of the same record, so that a record delivered again keeps its age; otherwise the record is deferred now, on the active clock.
        /// </summary>
        public void Add(string recordId, string diagnosticIdString, TItem item, long? batchFeedVersion, TimeSpan? deferredAt = null)
        {
            entries[recordId] = new Entry(recordId, diagnosticIdString, item, batchFeedVersion, deferredAt ?? ActiveTime, nextSequence++);
        }

        /// <summary>
        /// Removes the records with the given record Ids: the processor calls it once their batch's write has returned.
        /// </summary>
        public void Remove(IEnumerable<string> recordIds)
        {
            foreach (var recordId in recordIds)
            {
                entries.Remove(recordId);
            }
        }

        /// <summary>
        /// Removes and returns, oldest first, the records held for <see cref="MaximumActiveAge"/> or more, except those in <paramref name="exclude"/> (the records being written), and gives up their diagnostics.
        /// </summary>
        public List<Entry> RemoveExpired(IEnumerable<string> exclude)
        {
            var excluded = new HashSet<string>(exclude, StringComparer.Ordinal);
            var expired = Entries.Where(entry => ActiveTime - entry.DeferredAt >= MaximumActiveAge && excluded.Contains(entry.RecordId) == false).ToList();
            foreach (var entry in expired)
            {
                entries.Remove(entry.RecordId);
                GiveUp(entry.DiagnosticIdString);
            }
            return expired;
        }

        /// <summary>
        /// While more than <see cref="Capacity"/> records not in <paramref name="exclude"/> (the records being written) are held, gives up the diagnostic with the most such records and removes them. Returns what it removed, by diagnostic Id string, in the order the diagnostics were given up. A flood of records of one diagnostic therefore ends at once, and records of other diagnostics are removed only if giving up one diagnostic isn't enough.
        /// </summary>
        public List<(string DiagnosticIdString, List<Entry> Removed)> TrimToCapacity(IEnumerable<string> exclude)
        {
            var excluded = new HashSet<string>(exclude, StringComparer.Ordinal);
            var trimmed = new List<(string DiagnosticIdString, List<Entry> Removed)>();
            while (entries.Values.Count(entry => excluded.Contains(entry.RecordId) == false) > Capacity)
            {
                // Only records not being written count, so the diagnostic chosen always has at least one record to remove, and the loop ends.
                var largest = entries.Values
                    .Where(entry => excluded.Contains(entry.RecordId) == false)
                    .GroupBy(entry => entry.DiagnosticIdString, StringComparer.Ordinal)
                    .OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key, StringComparer.Ordinal)
                    .First();
                var removed = largest.OrderBy(entry => entry.DeferredAt).ThenBy(entry => entry.Sequence).ToList();
                foreach (var entry in removed)
                {
                    entries.Remove(entry.RecordId);
                }
                GiveUp(largest.Key);
                trimmed.Add((largest.Key, removed));
            }
            return trimmed;
        }

        /// <summary>
        /// Removes the records from batches after <paramref name="feedVersion"/>, the saved feed version the feed is rolled back to, since the feed fetches them again. With no saved version (null, or 0 or less), the feed starts over, so every record is removed. Returns the number removed.
        /// </summary>
        public int DropFromBatchesAfter(long? feedVersion)
        {
            var dropped = feedVersion == null || feedVersion <= 0
                ? entries.Values.ToList()
                : entries.Values.Where(entry => (entry.BatchFeedVersion ?? 0) > feedVersion).ToList();
            foreach (var entry in dropped)
            {
                entries.Remove(entry.RecordId);
            }
            return dropped.Count;
        }

        /// <summary>
        /// The number of records held from batches at or before <paramref name="feedVersion"/>, the last feed version saved in this process: those a stop loses for good, since the feed won't fetch them again. With nothing saved yet in this process (null), none: after a restart the feed fetches every held record again.
        /// </summary>
        public int CountFromBatchesAtOrBefore(long? feedVersion)
        {
            if (feedVersion == null)
            {
                return 0;
            }
            return entries.Values.Count(entry => (entry.BatchFeedVersion ?? 0) <= feedVersion);
        }

        /// <summary>
        /// <c>true</c> if the diagnostic was given up on (by the age bound or the capacity bound) and is still remembered. Each <c>true</c> answer renews the memory for another <see cref="GivenUpMemory"/> on the active clock, so a diagnostic stays remembered while its records keep coming, and is forgotten that long after the last.
        /// </summary>
        public bool IsGivenUp(string diagnosticIdString)
        {
            if (givenUpDiagnosticIds.TryGetValue(diagnosticIdString, out var lastChecked) == false)
            {
                return false;
            }
            if (ActiveTime - lastChecked >= GivenUpMemory)
            {
                givenUpDiagnosticIds.Remove(diagnosticIdString);
                return false;
            }
            givenUpDiagnosticIds[diagnosticIdString] = ActiveTime;
            return true;
        }

        /// <summary>
        /// <c>true</c> if no forced refresh of the database cache of diagnostic Ids was recorded (<see cref="RecordForcedCacheRefresh"/>) in the last <see cref="MinimumIntervalBetweenForcedCacheRefreshes"/>, on the real clock.
        /// </summary>
        public bool IsForcedCacheRefreshDue()
        {
            return lastForcedCacheRefreshTimestamp == null || timeProvider.GetElapsedTime(lastForcedCacheRefreshTimestamp.Value) >= MinimumIntervalBetweenForcedCacheRefreshes;
        }

        /// <summary>
        /// Records a forced refresh of the database cache of diagnostic Ids, now.
        /// </summary>
        public void RecordForcedCacheRefresh()
        {
            lastForcedCacheRefreshTimestamp = timeProvider.GetTimestamp();
        }

        void GiveUp(string diagnosticIdString)
        {
            givenUpDiagnosticIds[diagnosticIdString] = ActiveTime;
        }

        /// <summary>
        /// A held record: its record Id, its diagnostic's Id (in the GUID string form the unknown diagnostic Id tracker takes), what the processor needs to map it, the feed version of the batch it came from, and when it was deferred, on the active clock.
        /// </summary>
        internal sealed record Entry(string RecordId, string DiagnosticIdString, TItem Item, long? BatchFeedVersion, TimeSpan DeferredAt, long Sequence);
    }
}
