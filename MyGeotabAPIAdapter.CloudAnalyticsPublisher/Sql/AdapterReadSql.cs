using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Data;
using System.Globalization;
using System.Text;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql
{
    /// <summary>
    /// A read statement's SQL on one engine, and its parameters.
    /// </summary>
    public sealed record AdapterReadCommand(string Text, DynamicParameters Parameters);

    /// <summary>
    /// Turns a <see cref="ReadStatement"/> into one statement per engine, which returns the rows the tests' fake returns,
    /// in the same order.
    /// <list type="bullet">
    /// <item>Every key bound becomes inclusive at the engine's resolution, so a range is a sargable
    /// <c>&gt;= low AND &lt;= high</c>: an open end moves one tick on SQL Server, whose datetime2(7) keeps ticks, and one
    /// microsecond on PostgreSQL, whose timestamp keeps microseconds.</item>
    /// <item>A bound in the read order, for a resumed read or a part's slice, is expanded column by column, its first
    /// column also bounded on its own so the engine can seek on it. Its values come from rows the engine returned, so
    /// they're exact at its resolution.</item>
    /// <item>Device ranges go as one JSON parameter, joined to the table device by device: PostgreSQL's
    /// <c>jsonb_to_recordset</c>, SQL Server's <c>OPENJSON</c> with a loop join. One parameter, whatever the list's
    /// length, keeps inside SQL Server's 2,100 and needs no table type in <c>gcap</c>. A key list's keys and a reference
    /// table's stamp ranges go the same way, each a seek; a location table's stamps go as one JSON parameter hashed
    /// against the rows of its keys, which SQL Server seeks.</item>
    /// <item>On PostgreSQL, device ranges and a key list are also bounded by a plain range on the partition key. The
    /// planner can't see the keys inside the JSON, so without it the statement opens and locks every partition and index;
    /// with it, the partitions outside the range are pruned when the statement is planned. A key list's range runs from
    /// the lowest to the highest key its JSON holds: its rows are found by primary key, and the range spares a scan of
    /// every partition. Device ranges' range covers the whole calendar months of those keys instead: with their exact
    /// range the planner read the partition key's index across every row in it, whatever its device, and filtered,
    /// rather than seeking the (DeviceId, partition key) index device by device, so the work grew with the fleet. A
    /// range of whole months covers whole partitions, monthly or daily, and all but the ends of a month's weekly ones, so
    /// it prunes as well without making the partition key's index look selective. The join implies either range, so no
    /// row is lost. SQL Server's text stays as it was: its plans for these joins were tuned on its own hints.</item>
    /// <item>A run's page is a plain range on the partition key, or none, in the engine's paging order, with
    /// <c>LIMIT</c> on PostgreSQL and <c>TOP</c> on SQL Server, where a period's page is compiled for its values.</item>
    /// </list>
    /// </summary>
    public static class AdapterReadSql
    {
        const string RowAlias = "x";
        const string RangeAlias = "r";
        const string StampAlias = "s";

        /// <summary>
        /// The statement's SQL on the engine.
        /// </summary>
        public static AdapterReadCommand Build(ReadStatement statement, DataAccessProviderType providerType)
        {
            ArgumentNullException.ThrowIfNull(statement);
            var engine = Engine.For(providerType);
            var table = statement.Table;
            var tableName = engine.Table(table.TableName);
            var parameters = new DynamicParameters();
            var conditions = new List<string>();
            KeyRange? joinedKeys = null;
            var text = new StringBuilder("SELECT ");
            if (statement.Limit is int limit)
            {
                parameters.Add("limit", limit, DbType.Int32);
                text.Append(engine.Top);
            }
            text.Append(string.Join(", ", table.Columns.Select(column => engine.Column(RowAlias, column.Name))));
            switch (statement.Shape)
            {
                case ReadShape.Window:
                case ReadShape.Upsert:
                    text.Append(" FROM ").Append(tableName).Append(" AS ").Append(RowAlias);
                    AddKeys(conditions, parameters, engine, PartitionKey(engine, table), statement.Keys ?? throw new ArgumentException($"A {statement.Shape} statement has a key range.", nameof(statement)));
                    break;
                case ReadShape.DeviceRanges:
                    {
                        var (json, joined) = DeviceRangesJson(statement, engine);
                        parameters.Add("ranges", json, DbType.String);
                        text.Append(" FROM ").Append(engine.DeviceRangesJoin(tableName, PartitionKey(engine, table)));
                        joinedKeys = joined is KeyRange keys ? WholeMonths(keys, engine.ResolutionTicks) : null;
                        break;
                    }
                case ReadShape.KeyList:
                    {
                        var (json, joined) = ListedKeysJson(statement, engine);
                        parameters.Add("keys", json, DbType.String);
                        text.Append(" FROM ").Append(engine.ListedKeysJoin(tableName, PartitionKey(engine, table)));
                        joinedKeys = joined;
                        break;
                    }
                case ReadShape.Reference:
                    parameters.Add("ranges", StampRangesJson(statement, engine), DbType.String);
                    text.Append(" FROM ").Append(engine.StampRangesJoin(tableName, Stamp(engine, table)));
                    break;
                case ReadShape.Location:
                    parameters.Add("stamps", StampValuesJson(statement.StampValues ?? throw new ArgumentException("A location statement has stamps.", nameof(statement)), engine), DbType.String);
                    text.Append(" FROM ").Append(engine.StampValuesJoin(tableName, Stamp(engine, table)));
                    conditions.Add(engine.IsProcessed(engine.Column(RowAlias, "LongLatProcessed")));
                    AddKeys(conditions, parameters, engine, PartitionKey(engine, table), statement.Keys ?? throw new ArgumentException("A location statement has a key range.", nameof(statement)));
                    break;
                case ReadShape.Paged:
                    text.Append(" FROM ").Append(tableName).Append(" AS ").Append(RowAlias);
                    if (statement.Keys is KeyRange period)
                    {
                        AddKeys(conditions, parameters, engine, PartitionKey(engine, table), period);
                    }
                    // A run's page of a location table reads processed rows only. RunRegistrar.PositionTagAsync relies on it: its
                    // tag for such a table is sound because an update to a row that commits after a page read the row is the
                    // location service's processing update, which the stream publishes. A page that also read unprocessed rows
                    // could carry a stale copy that a later update at or below the tag would not outrank.
                    if (table.TableClass == PublishedTableClass.Location)
                    {
                        conditions.Add(engine.IsProcessed(engine.Column(RowAlias, "LongLatProcessed")));
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.Shape, "Unknown read shape.");
            }
            if (statement.Limit != null && statement.Shape != ReadShape.Paged)
            {
                throw new ArgumentException($"Only a run's page has a limit, not a {statement.Shape} statement.", nameof(statement));
            }
            if (statement.Stamps is StampRange stamps)
            {
                var stamp = Stamp(engine, table);
                conditions.Add($"{stamp} >= {engine.AddTime(parameters, "s0", Lowest(new KeyBound(stamps.From, true), engine.ResolutionTicks))}");
                conditions.Add($"{stamp} <= {engine.AddTime(parameters, "s1", Highest(new KeyBound(stamps.To, true), engine.ResolutionTicks))}");
            }
            var orderColumns = statement.OrderColumns.Select(column => engine.Column(RowAlias, column)).ToList();
            if (statement.After is OrderKey after)
            {
                var values = AddOrderKey(parameters, engine, "a", statement, after);
                conditions.Add($"{orderColumns[0]} >= {values[0]}");
                conditions.Add(Lexicographic(orderColumns, values, ">", ">", 0));
            }
            if (statement.Through is OrderKey through)
            {
                var values = AddOrderKey(parameters, engine, "t", statement, through);
                conditions.Add($"{orderColumns[0]} <= {values[0]}");
                conditions.Add(Lexicographic(orderColumns, values, "<", "<=", 0));
            }
            if (joinedKeys != null && engine.BoundsJoinedKeys)
            {
                AddKeys(conditions, parameters, engine, PartitionKey(engine, table), joinedKeys);
            }
            if (conditions.Count > 0)
            {
                text.Append(" WHERE ").Append(string.Join(" AND ", conditions));
            }
            text.Append(" ORDER BY ").Append(string.Join(", ", orderColumns));
            if (statement.Limit != null)
            {
                text.Append(engine.Limit);
            }
            if (statement.Shape == ReadShape.Paged && statement.Keys != null)
            {
                text.Append(engine.CompiledForItsPeriod);
            }
            text.Append(';');
            return new AdapterReadCommand(text.ToString(), parameters);
        }

        /// <summary>
        /// The count's SQL on the engine: the rows a location statement over the same keys and stamps returns, counted by
        /// stamp, as two columns, the stamp and its rows.
        /// </summary>
        public static AdapterReadCommand BuildCount(LocationCountStatement count, DataAccessProviderType providerType)
        {
            ArgumentNullException.ThrowIfNull(count);
            var engine = Engine.For(providerType);
            var table = count.Table;
            var stamp = Stamp(engine, table);
            var parameters = new DynamicParameters();
            parameters.Add("stamps", StampValuesJson(count.StampValues, engine), DbType.String);
            var conditions = new List<string> { engine.IsProcessed(engine.Column(RowAlias, "LongLatProcessed")) };
            AddKeys(conditions, parameters, engine, PartitionKey(engine, table), count.Keys);
            var text = $"SELECT {stamp}, {engine.CountRows} FROM {engine.StampValuesJoin(engine.Table(table.TableName), stamp)} WHERE {string.Join(" AND ", conditions)} GROUP BY {stamp};";
            return new AdapterReadCommand(text, parameters);
        }

        // The key range's ends, each inclusive at the engine's resolution.
        static void AddKeys(List<string> conditions, DynamicParameters parameters, Engine engine, string key, KeyRange keys)
        {
            if (keys.From is KeyBound from)
            {
                conditions.Add($"{key} >= {engine.AddTime(parameters, "k0", Lowest(from, engine.ResolutionTicks))}");
            }
            if (keys.To is KeyBound to)
            {
                conditions.Add($"{key} <= {engine.AddTime(parameters, "k1", Highest(to, engine.ResolutionTicks))}");
            }
        }

        static string PartitionKey(Engine engine, TableDeclaration table) =>
            engine.Column(RowAlias, table.PartitionKey ?? throw new ArgumentException($"{table.TableName} has no partition key."));

        static string Stamp(Engine engine, TableDeclaration table) =>
            engine.Column(RowAlias, table.StampColumn ?? throw new ArgumentException($"{table.TableName} has no stamp column."));

        /// <summary>
        /// The lowest key a bound admits at the engine's resolution, in ticks.
        /// </summary>
        internal static DateTime Lowest(KeyBound bound, long resolutionTicks) =>
            bound.Inclusive ? Ceiling(bound.Value, resolutionTicks) : Floor(bound.Value, resolutionTicks).AddTicks(resolutionTicks);

        /// <summary>
        /// The highest key a bound admits at the engine's resolution, in ticks.
        /// </summary>
        internal static DateTime Highest(KeyBound bound, long resolutionTicks) =>
            bound.Inclusive ? Floor(bound.Value, resolutionTicks) : Ceiling(bound.Value, resolutionTicks).AddTicks(-resolutionTicks);

        static DateTime Floor(DateTime value, long resolutionTicks) => value.AddTicks(-(value.Ticks % resolutionTicks));

        static DateTime Ceiling(DateTime value, long resolutionTicks) => value.Ticks % resolutionTicks == 0 ? value : Floor(value, resolutionTicks).AddTicks(resolutionTicks);

        // (c0, c1, ..., cn) compared with (v0, v1, ..., vn): c0 strict v0, or c0 = v0 and the rest compared, the last
        // column compared with the last operator.
        static string Lexicographic(IReadOnlyList<string> columns, IReadOnlyList<string> values, string strict, string last, int index)
        {
            if (index == columns.Count - 1)
            {
                return $"{columns[index]} {last} {values[index]}";
            }
            return $"({columns[index]} {strict} {values[index]} OR ({columns[index]} = {values[index]} AND {Lexicographic(columns, values, strict, last, index + 1)}))";
        }

        static List<string> AddOrderKey(DynamicParameters parameters, Engine engine, string prefix, ReadStatement statement, OrderKey orderKey)
        {
            if (orderKey.Values.Count != statement.OrderColumns.Count)
            {
                throw new ArgumentException($"An order key of {orderKey.Values.Count} values doesn't bound a statement ordered by {statement.OrderColumns.Count} columns.", nameof(orderKey));
            }
            var names = new List<string>();
            for (var index = 0; index < orderKey.Values.Count; index++)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"{prefix}{index}");
                switch (orderKey.Values[index])
                {
                    case DateTime time:
                        names.Add(engine.AddTime(parameters, name, time));
                        break;
                    case long number:
                        parameters.Add(name, number, DbType.Int64);
                        names.Add("@" + name);
                        break;
                    case Guid id:
                        parameters.Add(name, id, DbType.Guid);
                        names.Add("@" + name);
                        break;
                    default:
                        throw new ArgumentException($"An order key value of type {orderKey.Values[index]?.GetType().Name ?? "null"} isn't a time, a long or a uuid.", nameof(orderKey));
                }
            }
            return names;
        }

        // The device ranges as JSON, each bound inclusive at the engine's resolution, and the lowest and highest key it
        // holds, or null when it holds none. The ranges of devices wholly before After's or after Through's are left out:
        // the order bounds would drop their rows anyway.
        static (string Json, KeyRange? Keys) DeviceRangesJson(ReadStatement statement, Engine engine)
        {
            var firstDevice = statement.After?.Values[0] is long afterDevice ? afterDevice : long.MinValue;
            var lastDevice = statement.Through?.Values[0] is long throughDevice ? throughDevice : long.MaxValue;
            var json = new StringBuilder("[");
            var keys = new JoinedKeys();
            foreach (var range in statement.DeviceRanges)
            {
                if (range.DeviceId < firstDevice || range.DeviceId > lastDevice)
                {
                    continue;
                }
                if (range.Keys.From is not KeyBound from || range.Keys.To is not KeyBound to)
                {
                    throw new ArgumentException($"Device {range.DeviceId}'s range isn't bounded at both ends.", nameof(statement));
                }
                if (json.Length > 1)
                {
                    json.Append(',');
                }
                var low = Lowest(from, engine.ResolutionTicks);
                var high = Highest(to, engine.ResolutionTicks);
                keys.Add(low, high);
                json.Append(CultureInfo.InvariantCulture, $"{{\"d\":{range.DeviceId},\"f\":\"{engine.JsonTime(low)}\",\"t\":\"{engine.JsonTime(high)}\"}}");
            }
            return (json.Append(']').ToString(), keys.Range);
        }

        // The listed keys as JSON, each with its key range inclusive at the engine's resolution, and the lowest and
        // highest key it holds, or null when it holds none.
        static (string Json, KeyRange? Keys) ListedKeysJson(ReadStatement statement, Engine engine)
        {
            var listedKeys = statement.ListedKeys ?? throw new ArgumentException("A key-list statement has keys.", nameof(statement));
            var json = new StringBuilder("[");
            var keys = new JoinedKeys();
            foreach (var listed in listedKeys)
            {
                if (listed.Keys.From is not KeyBound from || listed.Keys.To is not KeyBound to)
                {
                    throw new ArgumentException($"Key {listed.Id}'s range isn't bounded at both ends.", nameof(statement));
                }
                if (json.Length > 1)
                {
                    json.Append(',');
                }
                var low = Lowest(from, engine.ResolutionTicks);
                var high = Highest(to, engine.ResolutionTicks);
                keys.Add(low, high);
                json.Append(CultureInfo.InvariantCulture, $"{{\"i\":\"{listed.Id:D}\",\"f\":\"{engine.JsonTime(low)}\",\"t\":\"{engine.JsonTime(high)}\"}}");
            }
            return (json.Append(']').ToString(), keys.Range);
        }

        // The lowest and highest of the keys written into a JSON list, each already at the engine's resolution, so the
        // closed range of the two is never narrower than an entry.
        sealed class JoinedKeys
        {
            DateTime? lowest;
            DateTime? highest;

            public void Add(DateTime low, DateTime high)
            {
                lowest = lowest == null || low < lowest ? low : lowest;
                highest = highest == null || high > highest ? high : highest;
            }

            public KeyRange? Range => lowest is DateTime low && highest is DateTime high ? KeyRange.Closed(low, high) : null;
        }

        // The whole calendar months a key range reaches, closed: from the first instant of its lowest key's month to the
        // last, at the engine's resolution, of its highest key's month. Device ranges are bounded by these, not by their
        // keys, so the bound prunes partitions without steering the planner onto the partition key's index.
        static KeyRange WholeMonths(KeyRange keys, long resolutionTicks)
        {
            if (keys.From is not KeyBound from || keys.To is not KeyBound to)
            {
                throw new ArgumentException("A range of joined keys is bounded at both ends.", nameof(keys));
            }
            var low = Lowest(from, resolutionTicks);
            var high = Highest(to, resolutionTicks);
            var highMonth = new DateTime(high.Year, high.Month, 1, 0, 0, 0, high.Kind);
            // The last month a DateTime holds has no next month to end before.
            var last = highMonth.Year == DateTime.MaxValue.Year && highMonth.Month == DateTime.MaxValue.Month
                ? Highest(new KeyBound(DateTime.MaxValue, true), resolutionTicks)
                : Highest(new KeyBound(highMonth.AddMonths(1), false), resolutionTicks);
            return KeyRange.Closed(new DateTime(low.Year, low.Month, 1, 0, 0, 0, low.Kind), last);
        }

        // A reference statement's stamp ranges as JSON, closed, at the engine's resolution.
        static string StampRangesJson(ReadStatement statement, Engine engine)
        {
            var ranges = statement.StampRanges ?? throw new ArgumentException("A reference statement has stamp ranges.", nameof(statement));
            var json = new StringBuilder("[");
            foreach (var range in ranges)
            {
                if (json.Length > 1)
                {
                    json.Append(',');
                }
                json.Append(CultureInfo.InvariantCulture, $"{{\"f\":\"{engine.JsonTime(Lowest(new KeyBound(range.From, true), engine.ResolutionTicks))}\",\"t\":\"{engine.JsonTime(Highest(new KeyBound(range.To, true), engine.ResolutionTicks))}\"}}");
            }
            return json.Append(']').ToString();
        }

        // The exact stamps as JSON.
        static string StampValuesJson(IReadOnlyList<DateTime> stamps, Engine engine)
        {
            var json = new StringBuilder("[");
            foreach (var stamp in stamps)
            {
                if (json.Length > 1)
                {
                    json.Append(',');
                }
                json.Append(CultureInfo.InvariantCulture, $"{{\"v\":\"{engine.JsonTime(stamp)}\"}}");
            }
            return json.Append(']').ToString();
        }

        sealed class Engine
        {
            static readonly Engine PostgreSql = new(DataAccessProviderType.PostgreSQL);
            static readonly Engine SqlServer = new(DataAccessProviderType.SQLServer);

            readonly DataAccessProviderType providerType;

            Engine(DataAccessProviderType providerType)
            {
                this.providerType = providerType;
            }

            public static Engine For(DataAccessProviderType providerType) => providerType switch
            {
                DataAccessProviderType.PostgreSQL => PostgreSql,
                DataAccessProviderType.SQLServer => SqlServer,
                _ => throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.")
            };

            bool IsSqlServer => providerType == DataAccessProviderType.SQLServer;

            /// <summary>The finest step the engine's date-time columns keep, in ticks.</summary>
            public long ResolutionTicks => IsSqlServer ? 1 : 10;

            public string Quote(string name) => IsSqlServer ? $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]" : $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

            public string Table(string name) => IsSqlServer ? $"[dbo].{Quote(name)}" : $"public.{Quote(name)}";

            public string Column(string alias, string name) => $"{alias}.{Quote(name)}";

            public string AddTime(DynamicParameters parameters, string name, DateTime value)
            {
                parameters.AddDateTime(name, value);
                return "@" + name;
            }

            public string JsonTime(DateTime value) => value.ToString(IsSqlServer ? "yyyy-MM-dd'T'HH:mm:ss.fffffff" : "yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

            public string CountRows => IsSqlServer ? "COUNT_BIG(*)" : "count(*)";

            /// <summary>The row limit's clause at the select list's start: SQL Server's.</summary>
            public string Top => IsSqlServer ? "TOP (@limit) " : string.Empty;

            /// <summary>The row limit's clause after the order: PostgreSQL's.</summary>
            public string Limit => IsSqlServer ? string.Empty : " LIMIT @limit";

            // A period's page compiled for its own values, on SQL Server. An export's period is one partition, which a
            // plan cached for every period can't know: its seek spans the partitions the parameters could reach, and an
            // index whose first column isn't the partition key, as a location table's (LongLatProcessed, partition key,
            // id) isn't, gives no order across them, so every row from the page's start to the period's end is sorted
            // before the page is taken. Compiled for its values, the seek is on the one partition, in the index's order,
            // and stops at the page's end; the compile costs little beside the page. A repair's slice, an hour or an
            // upsert table's key window, can cross a boundary, and then sorts as before, within the slice. PostgreSQL
            // plans each statement for its values.
            public string CompiledForItsPeriod => IsSqlServer ? " OPTION (RECOMPILE)" : string.Empty;

            public string IsProcessed(string column) => IsSqlServer ? $"{column} = 1" : $"{column} = true";

            /// <summary>Whether device ranges and key lists also get a plain range over the keys they join: PostgreSQL's.</summary>
            public bool BoundsJoinedKeys => IsSqlServer == false;

            // The ranges joined to the table device by device, through its (DeviceId, partition key) index. The loop join
            // hint also fixes the join order, and FORCESEEK makes each range a seek: the index doesn't cover a row, so the
            // optimizer may judge a scan cheaper than the lookups, and the loop then scans once per range. Every table the
            // shape reads (the device feeds) has the index; without it the hint seeks the partition key's index instead,
            // more slowly. The publisher's start-up check (SeekIndexCheck) runs this statement and warns when the index is
            // missing; a change to the hint or the index it relies on goes there too.
            public string DeviceRangesJoin(string table, string key)
            {
                var device = Column(RowAlias, "DeviceId");
                return IsSqlServer
                    ? $"OPENJSON(@ranges) WITH ([d] bigint '$.d', [f] datetime2(7) '$.f', [t] datetime2(7) '$.t') AS {RangeAlias} INNER LOOP JOIN {table} AS {RowAlias} WITH (FORCESEEK) ON {device} = {RangeAlias}.[d] AND {key} >= {RangeAlias}.[f] AND {key} <= {RangeAlias}.[t]"
                    : $"jsonb_to_recordset(@ranges::jsonb) AS {RangeAlias}(d bigint, f timestamp, t timestamp) JOIN {table} AS {RowAlias} ON {device} = {RangeAlias}.d AND {key} >= {RangeAlias}.f AND {key} <= {RangeAlias}.t";
            }

            // The keys joined to the table one by one, each a seek on the primary key, (id, partition key).
            public string ListedKeysJoin(string table, string key)
            {
                var id = Column(RowAlias, "id");
                return IsSqlServer
                    ? $"OPENJSON(@keys) WITH ([i] uniqueidentifier '$.i', [f] datetime2(7) '$.f', [t] datetime2(7) '$.t') AS {RangeAlias} INNER LOOP JOIN {table} AS {RowAlias} ON {id} = {RangeAlias}.[i] AND {key} >= {RangeAlias}.[f] AND {key} <= {RangeAlias}.[t]"
                    : $"jsonb_to_recordset(@keys::jsonb) AS {RangeAlias}(i uuid, f timestamp, t timestamp) JOIN {table} AS {RowAlias} ON {id} = {RangeAlias}.i AND {key} >= {RangeAlias}.f AND {key} <= {RangeAlias}.t";
            }

            // The stamp ranges joined to the table one by one, each a seek on the stamp index. The ranges are disjoint, so
            // no row comes twice.
            public string StampRangesJoin(string table, string stamp)
            {
                return IsSqlServer
                    ? $"OPENJSON(@ranges) WITH ([f] datetime2(7) '$.f', [t] datetime2(7) '$.t') AS {RangeAlias} INNER LOOP JOIN {table} AS {RowAlias} ON {stamp} >= {RangeAlias}.[f] AND {stamp} <= {RangeAlias}.[t]"
                    : $"jsonb_to_recordset(@ranges::jsonb) AS {RangeAlias}(f timestamp, t timestamp) JOIN {table} AS {RowAlias} ON {stamp} >= {RangeAlias}.f AND {stamp} <= {RangeAlias}.t";
            }

            // The stamps hashed and joined to the rows of the keys: a page of intents can hold thousands of stamps, too
            // many to probe one by one. They're distinct, so no row comes twice. On SQL Server FORCESEEK reads the keys
            // through the table's (LongLatProcessed, partition key, id) index: the index doesn't hold the stamp, so the
            // optimizer may judge a scan cheaper than the lookups, and the scan reads the whole partition for each slice.
            // The seek costs what the slice holds, lookups included, so in a month's first days, while the partition
            // holds less, the scan would be the cheaper by tens of milliseconds a slice; later, the seek by far more.
            // Both location tables have the index; without it SQL Server can't build the plan and fails the statement with
            // error 8622. The publisher's start-up check (SeekIndexCheck) runs the read and its count over empty input and
            // refuses to start when either fails so; a change to the hint or the index it relies on goes there too.
            public string StampValuesJoin(string table, string stamp)
            {
                return IsSqlServer
                    ? $"OPENJSON(@stamps) WITH ([v] datetime2(7) '$.v') AS {StampAlias} INNER HASH JOIN {table} AS {RowAlias} WITH (FORCESEEK) ON {stamp} = {StampAlias}.[v]"
                    : $"jsonb_to_recordset(@stamps::jsonb) AS {StampAlias}(v timestamp) JOIN {table} AS {RowAlias} ON {stamp} = {StampAlias}.v";
            }
        }
    }
}
