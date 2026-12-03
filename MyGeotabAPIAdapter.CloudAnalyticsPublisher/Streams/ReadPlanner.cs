using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.Database;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// A group's read: its statements, read in this order, and the rows the manifest says they hold.
    /// </summary>
    /// <param name="Statements">The statements.</param>
    /// <param name="ExpectedRows">The group's total <c>RecordCount</c>.</param>
    public sealed record ReadPlan(IReadOnlyList<ReadStatement> Statements, long ExpectedRows);

    /// <summary>
    /// Turns a group of manifest entries into the statements that read their rows. It's a pure function of the entries, so
    /// a file rebuilt from its recorded entries reads the same statements.
    /// </summary>
    public static class ReadPlanner
    {
        /// <summary>
        /// The plans' version, which a file's read bounds record: a part's bounds name statements by their place in the
        /// plan, so a release that plans differently must still plan an older version's way for its files' rebuilds.
        /// </summary>
        public const int Version = 1;

        /// <summary>
        /// The most keys a window statement covers: a class A table has no stamp index, so a statement reads every row in
        /// its keys, and a longer window is read slice by slice, advancing by key even past slices with no rows.
        /// </summary>
        public static readonly TimeSpan SliceLength = TimeSpan.FromHours(1);

        /// <summary>
        /// The plan for a group of the stream's entries, by its table's class.
        /// </summary>
        public static ReadPlan Plan(TableDeclaration table, GcapStream stream, IReadOnlyList<ManifestEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(stream);
            return stream.TableClass switch
            {
                GcapTableClass.InsertOnlyFeed => PlanInsertOnlyFeed(table, stream, entries),
                GcapTableClass.PartitionedUpsert => PlanUpsert(table, entries),
                GcapTableClass.Reference => PlanReference(table, entries),
                GcapTableClass.Location => PlanLocation(table, entries),
                _ => throw new ArgumentException($"{stream.TableName} is a {stream.TableClass} stream, which no plan reads.", nameof(stream)),
            };
        }

        /// <summary>
        /// The plan for a group of an insert-only feed (class A), from its entries' locators:
        /// <list type="number">
        /// <item>the windows (a window locator's keys, a device feed's window, merged windows), merged where they overlap
        /// or touch, each read in hour slices from its start;</item>
        /// <item>the device ranges, merged per device and less the windows, so no row is read twice, in one statement
        /// read device by device;</item>
        /// <item>the listed keys, each a microsecond wide and less the windows, in one statement of primary-key
        /// seeks.</item>
        /// </list>
        /// Every statement filters by the group's stamp range, so a row a later batch re-stamped is left to that batch.
        /// </summary>
        /// <exception cref="InvalidDataException">An entry's locator isn't one a feed of this table writes.</exception>
        public static ReadPlan PlanInsertOnlyFeed(TableDeclaration table, GcapStream stream, IReadOnlyList<ManifestEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Count == 0)
            {
                throw new ArgumentException("A group has at least one entry.", nameof(entries));
            }
            var precision = stream.KeyPrecision ?? throw new ArgumentException($"{stream.TableName} has no key precision.", nameof(stream));

            var stamps = new StampRange(entries.Min(entry => entry.StampMin), entries.Max(entry => entry.StampMax));
            var windows = new List<(DateTime From, DateTime To)>();
            var deviceRanges = new List<GcapDeviceRange>();
            var listedKeys = new List<GcapKey>();
            foreach (var entry in entries)
            {
                if (entry.KeyMin is not DateTime keyMin || entry.KeyMax is not DateTime keyMax)
                {
                    // A batch with no rows has no keys.
                    continue;
                }
                var locator = entry.DecodeLocator();
                if (GcapManifestEntry.IsAllowed(stream.LocatorPolicy, locator.Kind) == false)
                {
                    throw UnreadLocator(entry, locator.Kind);
                }
                switch (locator.Kind)
                {
                    case GcapLocatorKind.Window:
                        windows.Add((keyMin, keyMax));
                        break;
                    case GcapLocatorKind.WindowAndDeviceRanges:
                        windows.Add((GcapLocator.GetWindowStart(keyMax, precision), keyMax));
                        deviceRanges.AddRange(locator.DeviceRanges);
                        break;
                    case GcapLocatorKind.MergedWindows:
                        windows.AddRange(locator.Windows.Select(window => (window.Earliest, window.Latest)));
                        break;
                    case GcapLocatorKind.KeyList:
                        listedKeys.AddRange(locator.Keys);
                        break;
                    default:
                        throw UnreadLocator(entry, locator.Kind);
                }
            }

            var merged = MergeWindows(windows);
            var statements = new List<ReadStatement>();
            foreach (var window in merged)
            {
                statements.AddRange(Slices(window.From, window.To).Select(slice => ReadStatement.ForWindow(table, slice, stamps)));
            }
            var outside = DeviceRangesOutside(deviceRanges, merged);
            if (outside.Count != 0)
            {
                statements.Add(ReadStatement.ForDeviceRanges(table, outside, stamps));
            }
            var keysOutside = KeysOutside(listedKeys, merged);
            if (keysOutside.Count != 0)
            {
                statements.Add(ReadStatement.ForKeyList(table, keysOutside, stamps));
            }
            return new ReadPlan(statements, ExpectedRows(entries));
        }

        /// <summary>
        /// The plan for a group of a partitioned upsert (class U): one statement over the group's stamp range, through the
        /// stamp index, within the span of its entries' keys, which lets the engines skip the other partitions. A batch
        /// with no rows has no keys, and a group of such batches reads nothing.
        /// </summary>
        public static ReadPlan PlanUpsert(TableDeclaration table, IReadOnlyList<ManifestEntry> entries)
        {
            RequireGroup(table, entries);
            var statements = new List<ReadStatement>();
            var keyed = entries.Where(entry => entry.KeyMin != null && entry.KeyMax != null).ToList();
            if (keyed.Count != 0)
            {
                var keys = KeyRange.Closed(keyed.Min(entry => entry.KeyMin!.Value), keyed.Max(entry => entry.KeyMax!.Value));
                statements.Add(ReadStatement.ForUpsert(table, keys, StampsOf(entries)));
            }
            return new ReadPlan(statements, ExpectedRows(entries));
        }

        /// <summary>
        /// The plan for a group of a reference table (class R): one statement, through the stamp index, over the group's
        /// stamp range and each refresh's bracket, which holds the stamps the refresh's soft deletes take from the
        /// database's clock, merged where they overlap or touch.
        /// </summary>
        /// <exception cref="InvalidDataException">An entry has half a bracket.</exception>
        public static ReadPlan PlanReference(TableDeclaration table, IReadOnlyList<ManifestEntry> entries)
        {
            RequireGroup(table, entries);
            var stamps = StampsOf(entries);
            var ranges = new List<(DateTime From, DateTime To)> { (stamps.From, stamps.To) };
            foreach (var entry in entries)
            {
                switch (entry.BracketMin, entry.BracketMax)
                {
                    case (DateTime bracketMin, DateTime bracketMax):
                        ranges.Add((bracketMin, bracketMax));
                        break;
                    case (null, null):
                        break;
                    default:
                        throw new InvalidDataException($"Manifest entry {entry.Id.ToString(CultureInfo.InvariantCulture)} of {entry.TableName} has half a bracket.");
                }
            }
            var stampRanges = MergeWindows(ranges).Select(range => new StampRange(range.From, range.To)).ToList();
            return new ReadPlan([ReadStatement.ForReference(table, stampRanges)], ExpectedRows(entries));
        }

        /// <summary>
        /// The plan for settled location intents (class L): their windows merged and read in hour slices, as class A's
        /// are, each slice's processed rows that carry one of the intents' stamps, which each intent's update writes
        /// exactly.
        /// </summary>
        /// <exception cref="InvalidDataException">An entry isn't a location intent with one stamp.</exception>
        public static ReadPlan PlanLocation(TableDeclaration table, IReadOnlyList<ManifestEntry> intents)
        {
            RequireGroup(table, intents);
            var (windows, stamps) = LocationWindowsAndStamps(intents);
            var statements = windows
                .SelectMany(window => Slices(window.From, window.To))
                .Select(slice => ReadStatement.ForLocation(table, slice, stamps))
                .ToList();
            return new ReadPlan(statements, ExpectedRows(intents));
        }

        /// <summary>
        /// The counts that settle location intents, a stream's next page of them: per hour slice of their merged windows,
        /// the processed rows that carry each of their stamps, which add up to each intent's rows.
        /// </summary>
        /// <exception cref="InvalidDataException">An entry isn't a location intent with one stamp.</exception>
        public static IReadOnlyList<LocationCountStatement> PlanLocationCounts(TableDeclaration table, IReadOnlyList<ManifestEntry> intents)
        {
            RequireGroup(table, intents);
            var (windows, stamps) = LocationWindowsAndStamps(intents);
            return windows
                .SelectMany(window => Slices(window.From, window.To))
                .Select(slice => new LocationCountStatement(table, slice, stamps))
                .ToList();
        }

        /// <summary>
        /// Checks that an entry is a location intent with one stamp, the one its update writes.
        /// </summary>
        /// <exception cref="InvalidDataException">It isn't.</exception>
        internal static void RequireLocationIntent(ManifestEntry entry)
        {
            var id = entry.Id.ToString(CultureInfo.InvariantCulture);
            if (entry.IsLocationIntent == false)
            {
                throw new InvalidDataException($"Manifest entry {id} of {entry.TableName} isn't a location intent.");
            }
            if (entry.StampMin != entry.StampMax)
            {
                throw new InvalidDataException($"Location intent {id} of {entry.TableName} has stamps from {Format(entry.StampMin)} to {Format(entry.StampMax)}, not one.");
            }
        }

        static (IReadOnlyList<(DateTime From, DateTime To)> Windows, IReadOnlyList<DateTime> Stamps) LocationWindowsAndStamps(IReadOnlyList<ManifestEntry> intents)
        {
            var windows = new List<(DateTime From, DateTime To)>();
            foreach (var intent in intents)
            {
                RequireLocationIntent(intent);
                if (intent.KeyMin is DateTime keyMin && intent.KeyMax is DateTime keyMax)
                {
                    windows.Add((keyMin, keyMax));
                }
            }
            return (MergeWindows(windows), intents.Select(intent => intent.StampMin).Distinct().Order().ToList());
        }

        static InvalidDataException UnreadLocator(ManifestEntry entry, GcapLocatorKind kind) =>
            new($"Manifest entry {entry.Id.ToString(CultureInfo.InvariantCulture)} of {entry.TableName} has locator kind {kind}, which this release doesn't read for the table.");

        static void RequireGroup(TableDeclaration table, IReadOnlyList<ManifestEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Count == 0)
            {
                throw new ArgumentException("A group has at least one entry.", nameof(entries));
            }
        }

        static StampRange StampsOf(IReadOnlyList<ManifestEntry> entries) => new(entries.Min(entry => entry.StampMin), entries.Max(entry => entry.StampMax));

        static long ExpectedRows(IReadOnlyList<ManifestEntry> entries) => entries.Sum(entry => (long)entry.RecordCount);

        /// <summary>
        /// Closed windows merged where they overlap or touch, in key order.
        /// </summary>
        internal static IReadOnlyList<(DateTime From, DateTime To)> MergeWindows(IEnumerable<(DateTime From, DateTime To)> windows)
        {
            var merged = new List<(DateTime From, DateTime To)>();
            foreach (var window in windows.OrderBy(window => window.From).ThenBy(window => window.To))
            {
                if (window.To < window.From)
                {
                    throw new InvalidDataException($"A range from {Format(window.From)} to {Format(window.To)} ends before it starts.");
                }
                if (merged.Count != 0 && window.From <= merged[^1].To)
                {
                    merged[^1] = (merged[^1].From, window.To > merged[^1].To ? window.To : merged[^1].To);
                }
                else
                {
                    merged.Add(window);
                }
            }
            return merged;
        }

        /// <summary>
        /// A closed window as consecutive slices of at most <see cref="SliceLength"/>, each from its start up to the
        /// next's, the last one through the window's end.
        /// </summary>
        internal static IReadOnlyList<KeyRange> Slices(DateTime from, DateTime to)
        {
            var slices = new List<KeyRange>();
            var start = from;
            while (to - start > SliceLength)
            {
                var end = start + SliceLength;
                slices.Add(new KeyRange(new KeyBound(start, true), new KeyBound(end, false)));
                start = end;
            }
            slices.Add(KeyRange.Closed(start, to));
            return slices;
        }

        /// <summary>
        /// Each device's ranges merged, less the windows, by DeviceId then key: the rows the windows don't already read.
        /// </summary>
        internal static IReadOnlyList<DeviceKeyRange> DeviceRangesOutside(IEnumerable<GcapDeviceRange> deviceRanges, IReadOnlyList<(DateTime From, DateTime To)> windows)
        {
            var pieces = new List<DeviceKeyRange>();
            foreach (var device in deviceRanges.GroupBy(range => range.DeviceId).OrderBy(group => group.Key))
            {
                foreach (var range in MergeWindows(device.Select(range => (range.Earliest, range.Latest))))
                {
                    pieces.AddRange(Subtract(new KeyBound(range.From, true), new KeyBound(range.To, true), windows).Select(keys => new DeviceKeyRange(device.Key, keys)));
                }
            }
            return pieces;
        }

        /// <summary>
        /// The listed keys, once each, each from its key up to the next microsecond, less the windows, by id then key: the
        /// rows the windows don't already read.
        /// </summary>
        internal static IReadOnlyList<ListedKey> KeysOutside(IEnumerable<GcapKey> keys, IReadOnlyList<(DateTime From, DateTime To)> windows)
        {
            var pieces = new List<ListedKey>();
            foreach (var key in keys.Distinct().OrderBy(key => key.Id).ThenBy(key => key.DateTime))
            {
                var from = new KeyBound(key.DateTime, true);
                var to = new KeyBound(key.DateTime.AddMicroseconds(1), false);
                pieces.AddRange(Subtract(from, to, windows).Select(range => new ListedKey(key.Id, range)));
            }
            return pieces;
        }

        // The range from `from` to `to` less the closed windows (sorted, disjoint): the pieces between them, open where a
        // window ends them.
        static IEnumerable<KeyRange> Subtract(KeyBound from, KeyBound to, IReadOnlyList<(DateTime From, DateTime To)> windows)
        {
            KeyBound? start = from;
            foreach (var window in windows)
            {
                var current = start!.Value;
                if (window.To < current.Value || (window.To == current.Value && current.Inclusive == false))
                {
                    continue;
                }
                if (window.From > to.Value || (window.From == to.Value && to.Inclusive == false))
                {
                    break;
                }
                if (window.From > current.Value)
                {
                    yield return new KeyRange(current, new KeyBound(window.From, false));
                }
                if (window.To >= to.Value)
                {
                    start = null;
                    break;
                }
                start = new KeyBound(window.To, false);
            }
            if (start is KeyBound rest && (rest.Value < to.Value || (rest.Inclusive && to.Inclusive)))
            {
                yield return new KeyRange(rest, to);
            }
        }

        static string Format(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);
    }
}
