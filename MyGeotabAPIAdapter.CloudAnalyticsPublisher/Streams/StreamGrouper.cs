namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// Consecutive entries of one stream, read together. Every row the read returns carries the group's last entry id as
    /// its <c>_publisher_position</c>: the stamp filter leaves out rows a later batch re-stamped, so every row's content
    /// was written at or below that id, and any later change carries a higher one.
    /// </summary>
    /// <param name="Entries">The entries, in id order.</param>
    public sealed record EntryGroup(IReadOnlyList<ManifestEntry> Entries)
    {
        /// <summary>The first entry's id.</summary>
        public long FirstEntryId => Entries[0].Id;

        /// <summary>The last entry's id.</summary>
        public long LastEntryId => Entries[^1].Id;

        /// <summary>The position every row of the group carries: its last entry's id.</summary>
        public long Position => LastEntryId;

        /// <summary>The rows the manifest says the group holds.</summary>
        public long RecordCount => Entries.Sum(entry => (long)entry.RecordCount);
    }

    /// <summary>
    /// Groups a stream's settled entries into reads.
    /// </summary>
    public static class StreamGrouper
    {
        /// <summary>How many manifest entries a stream reads from its cursor at once.</summary>
        public const int PageSize = 10_000;

        /// <summary>The most rows, by <c>RecordCount</c>, a group reads; its first entry is always taken whole.</summary>
        public const int MaxGroupRows = 50_000;

        /// <summary>
        /// Consecutive entries of one stream, in id order, in groups of up to <see cref="MaxGroupRows"/> rows. Entries of
        /// another table or service are refused: a group's rows all carry its one position, which orders the versions of
        /// one stream's rows only.
        /// </summary>
        public static IReadOnlyList<EntryGroup> Group(IReadOnlyList<ManifestEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            var groups = new List<EntryGroup>();
            var current = new List<ManifestEntry>();
            long rows = 0;
            long? lastId = null;
            ManifestEntry? first = null;
            foreach (var entry in entries)
            {
                first ??= entry;
                if (entry.TableName != first.TableName || entry.ServiceId != first.ServiceId)
                {
                    throw new ArgumentException("A group holds one stream's entries: every entry's table and service are the first's.", nameof(entries));
                }
                if (entry.Id <= lastId)
                {
                    throw new ArgumentException("A stream's entries are grouped in id order.", nameof(entries));
                }
                lastId = entry.Id;
                if (current.Count != 0 && rows + entry.RecordCount > MaxGroupRows)
                {
                    groups.Add(new EntryGroup(current));
                    current = new List<ManifestEntry>();
                    rows = 0;
                }
                current.Add(entry);
                rows += entry.RecordCount;
            }
            if (current.Count != 0)
            {
                groups.Add(new EntryGroup(current));
            }
            return groups;
        }
    }
}
