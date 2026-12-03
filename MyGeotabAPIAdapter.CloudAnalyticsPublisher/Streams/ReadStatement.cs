using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// A row's place in its statement's order: its values of the statement's order columns, each a UTC
    /// <see cref="DateTime"/>, a <see cref="long"/> (an integer column of any width) or a <see cref="Guid"/>. The
    /// order is unique, since its columns hold the table's primary key, so an order key names one row.
    /// </summary>
    /// <param name="Values">The values, in the order columns' order.</param>
    public sealed record OrderKey(IReadOnlyList<object> Values)
    {
        /// <inheritdoc/>
        public bool Equals(OrderKey? other) => other != null && Values.SequenceEqual(other.Values);

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in Values)
            {
                hash.Add(value);
            }
            return hash.ToHashCode();
        }

        /// <inheritdoc/>
        public override string ToString() => $"({string.Join(", ", Values.Select(value => value is DateTime time ? time.ToString("O", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture)))})";
    }

    /// <summary>
    /// One end of a range on the partition key.
    /// </summary>
    /// <param name="Value">The key, UTC.</param>
    /// <param name="Inclusive">Whether a row at exactly <paramref name="Value"/> is in the range.</param>
    public readonly record struct KeyBound(DateTime Value, bool Inclusive);

    /// <summary>
    /// A range on the partition key; a missing end is unbounded.
    /// </summary>
    public sealed record KeyRange(KeyBound? From, KeyBound? To)
    {
        /// <summary>A closed range.</summary>
        public static KeyRange Closed(DateTime from, DateTime to) => new(new KeyBound(from, true), new KeyBound(to, true));

        /// <summary>Whether <paramref name="key"/> lies in the range.</summary>
        public bool Contains(DateTime key)
        {
            var afterFrom = From is not KeyBound from || (from.Inclusive ? key >= from.Value : key > from.Value);
            var beforeTo = To is not KeyBound to || (to.Inclusive ? key <= to.Value : key < to.Value);
            return afterFrom && beforeTo;
        }
    }

    /// <summary>
    /// A closed range on a table's stamp column.
    /// </summary>
    public readonly record struct StampRange(DateTime From, DateTime To);

    /// <summary>
    /// One device's rows within a range on the partition key: a seek on <c>(DeviceId, partition key)</c>.
    /// </summary>
    public sealed record DeviceKeyRange(long DeviceId, KeyRange Keys);

    /// <summary>
    /// One row of a key list: its id, and its partition key's range, from the listed key, floored to a microsecond, up to
    /// the next microsecond, since SQL Server keeps a seventh digit the list drops; or the part of that range no window of
    /// the same read covers.
    /// </summary>
    public sealed record ListedKey(Guid Id, KeyRange Keys);

    /// <summary>
    /// How a statement finds its rows.
    /// </summary>
    public enum ReadShape
    {
        /// <summary>Every row in a range on the partition key.</summary>
        Window,

        /// <summary>Each listed device's rows in its own range, device by device.</summary>
        DeviceRanges,

        /// <summary>Listed rows, each by its id and its key: a seek on the primary key.</summary>
        KeyList,

        /// <summary>A partitioned upsert's rows: a range of stamps, through the stamp index, within a range of keys.</summary>
        Upsert,

        /// <summary>A reference table's rows stamped in any of a list of disjoint ranges, through the stamp index.</summary>
        Reference,

        /// <summary>A location table's processed rows in a range of keys that carry one of a list of exact stamps.</summary>
        Location,

        /// <summary>A run's page: a period of a partitioned table, or a whole unpartitioned one, a location table's
        /// processed rows only, in the engine's paging order, up to a limit.</summary>
        Paged,
    }

    /// <summary>
    /// One bounded read of an adapter table, as data: the SQL builder turns it into one statement per engine, and the
    /// tests' fake evaluates the same model, so the two can be compared row for row. Its rows come in
    /// <see cref="OrderColumns"/> order, which is unique; <see cref="After"/> and <see cref="Through"/> bound it in that
    /// order, for a resumed read and for a part's slice.
    /// </summary>
    /// <param name="Table">The table, whose declared columns the statement selects.</param>
    /// <param name="Shape">How it finds its rows.</param>
    /// <param name="Keys">The range on the partition key, for <see cref="ReadShape.Window"/>, <see cref="ReadShape.Upsert"/>
    /// and <see cref="ReadShape.Location"/>, and a period for <see cref="ReadShape.Paged"/>.</param>
    /// <param name="DeviceRanges">The devices and their ranges, by DeviceId then key, for
    /// <see cref="ReadShape.DeviceRanges"/>.</param>
    /// <param name="Stamps">The stamp filter, or null for none.</param>
    /// <param name="OrderColumns">The columns the rows are ordered by, which hold the table's primary key.</param>
    /// <param name="After">Only rows after this order key; null from the start.</param>
    /// <param name="Through">Only rows up to and including this order key; null to the end.</param>
    /// <param name="ListedKeys">The rows, for <see cref="ReadShape.KeyList"/>.</param>
    /// <param name="StampRanges">The disjoint stamp ranges, in order, for <see cref="ReadShape.Reference"/>.</param>
    /// <param name="StampValues">The exact stamps, in order, for <see cref="ReadShape.Location"/>.</param>
    /// <param name="Limit">The most rows it returns, for <see cref="ReadShape.Paged"/>; null for all.</param>
    public sealed record ReadStatement(
        TableDeclaration Table,
        ReadShape Shape,
        KeyRange? Keys,
        IReadOnlyList<DeviceKeyRange> DeviceRanges,
        StampRange? Stamps,
        IReadOnlyList<string> OrderColumns,
        OrderKey? After,
        OrderKey? Through,
        IReadOnlyList<ListedKey>? ListedKeys = null,
        IReadOnlyList<StampRange>? StampRanges = null,
        IReadOnlyList<DateTime>? StampValues = null,
        int? Limit = null)
    {
        /// <summary>
        /// A window statement, in (partition key, id) order.
        /// </summary>
        public static ReadStatement ForWindow(TableDeclaration table, KeyRange keys, StampRange? stamps) =>
            new(table, ReadShape.Window, keys, [], stamps, [RequirePartitionKey(table), "id"], null, null);

        /// <summary>
        /// A device-range statement, read device by device: (DeviceId, partition key, id) order, so its list can be halved
        /// and the halves read one after the other in the same order.
        /// </summary>
        public static ReadStatement ForDeviceRanges(TableDeclaration table, IReadOnlyList<DeviceKeyRange> deviceRanges, StampRange? stamps) =>
            new(table, ReadShape.DeviceRanges, null, deviceRanges, stamps, ["DeviceId", RequirePartitionKey(table), "id"], null, null);

        /// <summary>
        /// A key-list statement, in (id, partition key) order, the primary key's: its list can be halved in the engine's
        /// id order and the halves read one after the other in the same order.
        /// </summary>
        public static ReadStatement ForKeyList(TableDeclaration table, IReadOnlyList<ListedKey> keys, StampRange? stamps) =>
            new(table, ReadShape.KeyList, null, [], stamps, ["id", RequirePartitionKey(table)], null, null, ListedKeys: keys);

        /// <summary>
        /// A partitioned upsert's statement, in (partition key, id) order.
        /// </summary>
        public static ReadStatement ForUpsert(TableDeclaration table, KeyRange keys, StampRange stamps) =>
            new(table, ReadShape.Upsert, keys, [], stamps, [RequirePartitionKey(table), "id"], null, null);

        /// <summary>
        /// A reference table's statement, in id order.
        /// </summary>
        public static ReadStatement ForReference(TableDeclaration table, IReadOnlyList<StampRange> stampRanges) =>
            new(table, ReadShape.Reference, null, [], null, ["id"], null, null, StampRanges: stampRanges);

        /// <summary>
        /// A location table's statement, in (partition key, id) order.
        /// </summary>
        public static ReadStatement ForLocation(TableDeclaration table, KeyRange keys, IReadOnlyList<DateTime> stampValues) =>
            new(table, ReadShape.Location, keys, [], null, [RequirePartitionKey(table), "id"], null, null, StampValues: stampValues);

        /// <summary>
        /// A run's page, in <paramref name="pagingKey"/>'s order: a period of a partitioned table, or the whole of an
        /// unpartitioned one; a location table's processed rows only; a repair's within its stamps.
        /// </summary>
        /// <param name="table">The table.</param>
        /// <param name="pagingKey">The engine's paging key for the table, which is unique.</param>
        /// <param name="period">The period, for a partitioned table; null for an unpartitioned one.</param>
        /// <param name="after">The page's rows come after this key; null from the start.</param>
        /// <param name="limit">The most rows it returns; null for all, as a rebuild reads.</param>
        /// <param name="stamps">A repair's stamps; null for an export or a snapshot.</param>
        public static ReadStatement ForPage(TableDeclaration table, IReadOnlyList<string> pagingKey, KeyRange? period, OrderKey? after, int? limit, StampRange? stamps = null)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(pagingKey);
            if ((period == null) != (table.PartitionKey == null))
            {
                throw new ArgumentException($"A page of {table.TableName} reads {(table.PartitionKey == null ? "the whole table" : "a period")}.", nameof(period));
            }
            if (limit < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(limit), limit, "A page reads at least a row.");
            }
            if (stamps is StampRange range && range.To < range.From)
            {
                throw new ArgumentException($"A page of {table.TableName} has stamps that end before they start.", nameof(stamps));
            }
            return new(table, ReadShape.Paged, period, [], stamps, pagingKey, after, null, Limit: limit);
        }

        static string RequirePartitionKey(TableDeclaration table) => table.PartitionKey ?? throw new ArgumentException($"{table.TableName} has no partition key.", nameof(table));
    }

    /// <summary>
    /// A count of a location table's rows by stamp: the rows a <see cref="ReadShape.Location"/> statement over the same
    /// keys and stamps returns, which settle the intents that stamped them.
    /// </summary>
    /// <param name="Table">The table.</param>
    /// <param name="Keys">The range on the partition key.</param>
    /// <param name="StampValues">The exact stamps, in order.</param>
    public sealed record LocationCountStatement(TableDeclaration Table, KeyRange Keys, IReadOnlyList<DateTime> StampValues);
}
