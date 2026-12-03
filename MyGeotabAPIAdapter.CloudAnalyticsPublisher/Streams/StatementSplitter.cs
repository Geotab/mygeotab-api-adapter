namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// What a statement becomes when it times out. After returning rows, it reads on after the last row read, so each
    /// attempt makes progress. Before any row, it's split in two: a device-range list halved while it has more than one
    /// range, a key list while it has more than one key, otherwise its keys halved, down to a minute; a reference table's
    /// statement has no key to split by, and a run's page none that keeps its order. The halves, read one after the other,
    /// return exactly the statement's rows in its order, so a part's bounds in that order hold whichever splits a read
    /// meets.
    /// </summary>
    public static class StatementSplitter
    {
        /// <summary>
        /// The narrowest range a split makes: a statement over a minute of keys or less is retried after a back-off
        /// instead.
        /// </summary>
        public static readonly TimeSpan MinimumKeys = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The statement's rows after <paramref name="lastRead"/>, the last row it returned; a limited statement's limit
        /// less the <paramref name="rowsRead"/> it returned.
        /// </summary>
        public static ReadStatement ResumeAfter(ReadStatement statement, OrderKey lastRead, long rowsRead = 0)
        {
            ArgumentNullException.ThrowIfNull(statement);
            ArgumentNullException.ThrowIfNull(lastRead);
            ArgumentOutOfRangeException.ThrowIfNegative(rowsRead);
            if (statement.Limit is int limit && rowsRead > limit)
            {
                throw new ArgumentOutOfRangeException(nameof(rowsRead), rowsRead, $"A statement limited to {limit} row(s) can't have returned more.");
            }
            return statement with { After = lastRead, Limit = statement.Limit is int left ? left - (int)rowsRead : null };
        }

        /// <summary>
        /// The statement in two halves, or null when it can't be split further.
        /// </summary>
        /// <param name="statement">The statement.</param>
        /// <param name="uuidOrder">The engine's order for uuids, which a key list's halves keep.</param>
        public static (ReadStatement First, ReadStatement Second)? Split(ReadStatement statement, IComparer<Guid> uuidOrder)
        {
            ArgumentNullException.ThrowIfNull(statement);
            ArgumentNullException.ThrowIfNull(uuidOrder);
            switch (statement.Shape)
            {
                case ReadShape.Window:
                case ReadShape.Upsert:
                case ReadShape.Location:
                    return SplitKeys(statement.Keys!) is (KeyRange first, KeyRange second)
                        ? (statement with { Keys = first }, statement with { Keys = second })
                        : null;
                case ReadShape.KeyList:
                    var keys = statement.ListedKeys!;
                    if (keys.Count < 2)
                    {
                        return null;
                    }
                    // Sorted as the engine orders the rows, by id then key, so the halves keep the statement's order.
                    var sorted = keys.OrderBy(key => key.Id, uuidOrder).ThenBy(key => key.Keys.From!.Value.Value).ToList();
                    var middle = sorted.Count / 2;
                    return (statement with { ListedKeys = sorted.Take(middle).ToList() }, statement with { ListedKeys = sorted.Skip(middle).ToList() });
                case ReadShape.Reference:
                    return null;
                case ReadShape.Paged:
                    // A page's order is the engine's paging key, which on SQL Server isn't the partition key for every
                    // table, so halves by key wouldn't keep it.
                    return null;
                case ReadShape.DeviceRanges:
                    var ranges = statement.DeviceRanges;
                    if (ranges.Count > 1)
                    {
                        // The list is in (DeviceId, key) order, so its halves keep the statement's order.
                        var half = ranges.Count / 2;
                        return (statement with { DeviceRanges = ranges.Take(half).ToList() }, statement with { DeviceRanges = ranges.Skip(half).ToList() });
                    }
                    return SplitKeys(ranges[0].Keys) is (KeyRange low, KeyRange high)
                        ? (statement with { DeviceRanges = [ranges[0] with { Keys = low }] }, statement with { DeviceRanges = [ranges[0] with { Keys = high }] })
                        : null;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.Shape, "Unknown read shape.");
            }
        }

        /// <summary>
        /// A bounded range of more than a minute, split at its middle, floored to a whole microsecond; otherwise null.
        /// </summary>
        internal static (KeyRange First, KeyRange Second)? SplitKeys(KeyRange keys)
        {
            if (keys.From is not KeyBound from || keys.To is not KeyBound to || to.Value - from.Value <= MinimumKeys)
            {
                return null;
            }
            var halfTicks = (to.Value - from.Value).Ticks / 2;
            var middle = from.Value.AddTicks(halfTicks - halfTicks % 10);
            return (new KeyRange(from, new KeyBound(middle, false)), new KeyRange(new KeyBound(middle, true), to));
        }
    }
}
