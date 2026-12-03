using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The adapter's tables in memory, for the tests. A <see cref="ReadStatement"/> is evaluated as the engines evaluate its
    /// SQL: the same filters, the same order and the same bounds, so a plan can be checked row by row here, and the
    /// database tests compare each engine's rows with these. Uuids sort in one engine's order, PostgreSQL's unless told.
    /// </summary>
    sealed class InMemoryAdapterTables(IComparer<Guid> uuidOrder = null)
    {
        readonly Dictionary<string, List<IReadOnlyDictionary<string, object>>> tables = new(StringComparer.Ordinal);

        /// <summary>The engine's order for uuids.</summary>
        public IComparer<Guid> UuidOrder { get; } = uuidOrder ?? CloudAnalyticsPublisher.Streams.UuidOrder.PostgreSql;

        public void Add(string table, IReadOnlyDictionary<string, object> row)
        {
            if (tables.TryGetValue(table, out var rows) == false)
            {
                rows = new List<IReadOnlyDictionary<string, object>>();
                tables.Add(table, rows);
            }
            rows.Add(row);
        }

        public IReadOnlyList<IReadOnlyDictionary<string, object>> Rows(string table) => tables.TryGetValue(table, out var rows) ? rows : [];

        /// <summary>
        /// A partitioned table's lowest partition key, of its processed rows for a location table; null when it has none.
        /// </summary>
        public DateTime? LowestKey(TableDeclaration table) => Rows(table.TableName)
            .Where(row => table.TableClass != PublishedTableClass.Location || row["LongLatProcessed"] is true)
            .Select(row => row[table.PartitionKey] as DateTime?)
            .Min();

        /// <summary>
        /// The statement's rows, in its order.
        /// </summary>
        public IReadOnlyList<IReadOnlyDictionary<string, object>> Read(ReadStatement statement)
        {
            var key = statement.Table.PartitionKey;
            var stamp = statement.Table.StampColumn;
            IEnumerable<IReadOnlyDictionary<string, object>> rows = Rows(statement.Table.TableName);
            rows = statement.Shape switch
            {
                ReadShape.Window or ReadShape.Upsert => rows.Where(row => statement.Keys.Contains((DateTime)row[key])),
                ReadShape.DeviceRanges => rows.Where(row => statement.DeviceRanges.Any(range => range.DeviceId == (long)row["DeviceId"] && range.Keys.Contains((DateTime)row[key]))),
                ReadShape.KeyList => rows.Where(row => statement.ListedKeys.Any(listed => listed.Id == (Guid)row["id"] && listed.Keys.Contains((DateTime)row[key]))),
                ReadShape.Reference => rows.Where(row => statement.StampRanges.Any(range => (DateTime)row[stamp] >= range.From && (DateTime)row[stamp] <= range.To)),
                ReadShape.Location => rows.Where(row => IsLocated(statement.Table, statement.Keys, statement.StampValues, row)),
                ReadShape.Paged => rows.Where(row => (statement.Keys == null || statement.Keys.Contains((DateTime)row[key]))
                    && (statement.Table.TableClass != CloudAnalyticsPublisher.Configuration.PublishedTableClass.Location || (bool)row["LongLatProcessed"])),
                _ => throw new ArgumentOutOfRangeException(nameof(statement)),
            };
            if (statement.Stamps is StampRange stamps)
            {
                rows = rows.Where(row => (DateTime)row[stamp] >= stamps.From && (DateTime)row[stamp] <= stamps.To);
            }
            if (statement.After is OrderKey after)
            {
                rows = rows.Where(row => Compare(OrderKeyOf(statement, row), after) > 0);
            }
            if (statement.Through is OrderKey through)
            {
                rows = rows.Where(row => Compare(OrderKeyOf(statement, row), through) <= 0);
            }
            var ordered = rows.OrderBy(row => OrderKeyOf(statement, row), Comparer<OrderKey>.Create(Compare));
            return (statement.Limit is int limit ? ordered.Take(limit) : ordered).ToList();
        }

        /// <summary>
        /// The count's rows by stamp, as a location statement over the same keys and stamps returns them.
        /// </summary>
        public IReadOnlyDictionary<DateTime, long> Count(LocationCountStatement count) => Rows(count.Table.TableName)
            .Where(row => IsLocated(count.Table, count.Keys, count.StampValues, row))
            .GroupBy(row => (DateTime)row[count.Table.StampColumn])
            .ToDictionary(group => group.Key, group => group.LongCount());

        public static OrderKey OrderKeyOf(ReadStatement statement, IReadOnlyDictionary<string, object> row) => new(statement.OrderColumns.Select(column => row[column]).ToList());

        // A location row is read once processed, in the keys, with one of the stamps exactly.
        static bool IsLocated(CloudAnalyticsPublisher.Output.TableDeclaration table, KeyRange keys, IReadOnlyList<DateTime> stamps, IReadOnlyDictionary<string, object> row) =>
            (bool)row["LongLatProcessed"] && keys.Contains((DateTime)row[table.PartitionKey]) && stamps.Contains((DateTime)row[table.StampColumn]);

        /// <summary>
        /// Order keys compared value by value, as the engine compares the columns.
        /// </summary>
        public int Compare(OrderKey left, OrderKey right)
        {
            for (var index = 0; index < left.Values.Count; index++)
            {
                var compared = (left.Values[index], right.Values[index]) switch
                {
                    (DateTime a, DateTime b) => a.CompareTo(b),
                    (long a, long b) => a.CompareTo(b),
                    (Guid a, Guid b) => UuidOrder.Compare(a, b),
                    _ => throw new ArgumentException($"Order key values {left.Values[index]} and {right.Values[index]} don't compare."),
                };
                if (compared != 0)
                {
                    return compared;
                }
            }
            return 0;
        }
    }
}
