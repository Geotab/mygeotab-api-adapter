using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Text.Json;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Where a run reads on from (<c>gcap.ExportRun.ResumeAfter</c>): the last key of its last published chunk, in the
    /// paging order it was read in. The order is kept with the key, so a release that pages the table another way refuses
    /// the point rather than misreading it.
    /// </summary>
    /// <param name="OrderColumns">The paging key the run read in.</param>
    /// <param name="After">The last key read.</param>
    public sealed record RunResumePoint(IReadOnlyList<string> OrderColumns, OrderKey After)
    {
        const string Subject = "A run's resume point";
        static readonly string[] Fields = ["version", "order", "after"];

        /// <summary>
        /// The layout this release writes and reads.
        /// </summary>
        public const int LayoutVersion = 1;

        /// <summary>
        /// The point as compact JSON.
        /// </summary>
        public string ToJson()
        {
            RunReadBounds.ValidateKey(OrderColumns, After, "A run's resume point");
            return StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", LayoutVersion);
                RunReadBounds.WriteColumns(writer, OrderColumns);
                StoredJson.WriteOrderKey(writer, "after", After);
                writer.WriteEndObject();
            });
        }

        /// <summary>
        /// Reads a point this release wrote.
        /// </summary>
        /// <exception cref="InvalidDataException">It isn't one.</exception>
        public static RunResumePoint Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            RunReadBounds.RequireLayout(root, LayoutVersion, Subject);
            var point = new RunResumePoint(RunReadBounds.ReadColumns(root, Subject), StoredJson.ReadOrderKey(root, "after", Subject));
            try
            {
                RunReadBounds.CheckKey(point.OrderColumns, point.After, Subject);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException(exception.Message, exception);
            }
            return point;
        }

        /// <summary>
        /// The key to read after, in <paramref name="orderColumns"/>, the order the run reads in now.
        /// </summary>
        /// <exception cref="InvalidDataException">The point was read in another order.</exception>
        public OrderKey AfterIn(IReadOnlyList<string> orderColumns)
        {
            return OrderColumns.SequenceEqual(orderColumns, StringComparer.Ordinal)
                ? After
                : throw new InvalidDataException($"{Subject} was read in the order ({string.Join(", ", OrderColumns)}), and this release reads the table in ({string.Join(", ", orderColumns)}).");
        }
    }

    /// <summary>
    /// What a run's chunk holds, kept in its pending file row so a rebuild needs nothing else: its table, run and kind, an
    /// export's or a repair's period, a repair's stamps, the order it was read in, and its explicit range in that order,
    /// from just after the previous chunk's last key through its own. A rebuild reads exactly that range, so a row
    /// inserted since can't push one of the chunk's rows out past the run's resume point; one inserted inside the range is
    /// read too, which is harmless.
    /// </summary>
    /// <param name="TableName">The run's table.</param>
    /// <param name="RunNumber">The run's number.</param>
    /// <param name="Kind">An export's, a snapshot's or a repair's.</param>
    /// <param name="PeriodStart">An export's period's start, the date in the chunk's name; null for the others.</param>
    /// <param name="Period">What an export's period reads, from inclusive, to exclusive, or a repair's, from inclusive, to
    /// exclusive or through its last key; null for a snapshot, and for a repair of an unpartitioned table.</param>
    /// <param name="OrderColumns">The paging key the run read in.</param>
    /// <param name="After">The previous chunk's last key in the period, or the run's resume point; null from the start.</param>
    /// <param name="Through">The chunk's own last key.</param>
    /// <param name="Stamps">A repair's stamps; null for the others.</param>
    public sealed record RunReadBounds(string TableName, int RunNumber, OutputKind Kind, DateTime? PeriodStart, KeyRange? Period, IReadOnlyList<string> OrderColumns, OrderKey? After, OrderKey Through, StampRange? Stamps = null)
    {
        /// <summary>
        /// The layout this release writes and reads.
        /// </summary>
        public const int LayoutVersion = 2;

        const string Subject = "A run chunk's read bounds";
        static readonly string[] Fields = ["version", "table", "run", "kind", "period_start", "period_from", "period_to", "period_to_inclusive", "stamp_from", "stamp_to", "order", "after", "through"];

        /// <summary>
        /// The bounds as compact JSON. Times keep all seven digits, so a key bounds its own row exactly.
        /// </summary>
        public string ToJson()
        {
            Validate();
            return StoredJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", LayoutVersion);
                writer.WriteString("table", TableName);
                writer.WriteNumber("run", RunNumber);
                writer.WriteString("kind", Kind.ToOutputName());
                StoredJson.WriteTime(writer, "period_start", PeriodStart);
                StoredJson.WriteTime(writer, "period_from", Period?.From?.Value);
                StoredJson.WriteTime(writer, "period_to", Period?.To?.Value);
                if (Period?.To is KeyBound to)
                {
                    writer.WriteBoolean("period_to_inclusive", to.Inclusive);
                }
                else
                {
                    writer.WriteNull("period_to_inclusive");
                }
                StoredJson.WriteTime(writer, "stamp_from", Stamps?.From);
                StoredJson.WriteTime(writer, "stamp_to", Stamps?.To);
                WriteColumns(writer, OrderColumns);
                if (After is OrderKey after)
                {
                    StoredJson.WriteOrderKey(writer, "after", after);
                }
                else
                {
                    writer.WriteNull("after");
                }
                StoredJson.WriteOrderKey(writer, "through", Through);
                writer.WriteEndObject();
            });
        }

        /// <summary>
        /// Reads bounds this release wrote.
        /// </summary>
        /// <exception cref="InvalidDataException">They aren't.</exception>
        public static RunReadBounds Parse(string json)
        {
            ArgumentNullException.ThrowIfNull(json);
            using var document = StoredJson.Parse(json, Subject);
            var root = document.RootElement;
            StoredJson.RequireFields(root, Fields, Subject);
            RequireLayout(root, LayoutVersion, Subject);
            var kindName = StoredJson.String(root, "kind", Subject);
            var kind = kindName == OutputKind.Export.ToOutputName() ? OutputKind.Export
                : kindName == OutputKind.Snapshot.ToOutputName() ? OutputKind.Snapshot
                : kindName == OutputKind.Repair.ToOutputName() ? OutputKind.Repair
                : throw new InvalidDataException($"{Subject}' kind {kindName} isn't a run's this release reads in chunks.");
            var from = StoredJson.NullableTime(root, "period_from", Subject);
            var to = StoredJson.NullableTime(root, "period_to", Subject);
            bool? toInclusive = root.GetProperty("period_to_inclusive").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => throw new InvalidDataException($"{Subject}' period_to_inclusive isn't true, false or null."),
            };
            if ((to == null) != (toInclusive == null))
            {
                throw new InvalidDataException($"{Subject} say whether a period's end is inclusive exactly when the period has an end.");
            }
            KeyRange? period = from == null && to == null ? null : new KeyRange(from is DateTime start ? new KeyBound(start, true) : null, to is DateTime end ? new KeyBound(end, toInclusive!.Value) : null);
            var stampFrom = StoredJson.NullableTime(root, "stamp_from", Subject);
            var stampTo = StoredJson.NullableTime(root, "stamp_to", Subject);
            if ((stampFrom == null) != (stampTo == null))
            {
                throw new InvalidDataException($"{Subject} have one end of a stamp range.");
            }
            var bounds = new RunReadBounds(
                StoredJson.String(root, "table", Subject),
                StoredJson.Int32(root, "run", Subject),
                kind,
                StoredJson.NullableTime(root, "period_start", Subject),
                period,
                ReadColumns(root, Subject),
                root.GetProperty("after").ValueKind == JsonValueKind.Null ? null : StoredJson.ReadOrderKey(root, "after", Subject),
                StoredJson.ReadOrderKey(root, "through", Subject),
                stampFrom is DateTime lowest ? new StampRange(lowest, stampTo!.Value) : null);
            try
            {
                bounds.Validate();
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"{Subject} are inconsistent: {exception.Message}", exception);
            }
            return bounds;
        }

        /// <summary>
        /// The statement that reads the chunk's rows again: its period and a repair's stamps, in its order, after its lower
        /// key through its own.
        /// </summary>
        public ReadStatement Statement(TableDeclaration table)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (string.Equals(table.TableName, TableName, StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"The bounds are {TableName}'s, not {table.TableName}'s.", nameof(table));
            }
            return ReadStatement.ForPage(table, OrderColumns, Period, After, null, Stamps) with { Through = Through };
        }

        /// <summary>
        /// Checks that the bounds name a run's chunk: an export's has its period, starting inclusive at or after its start
        /// and ending exclusive; a snapshot's none; a repair's its stamps, and a period starting inclusive and ending, or
        /// none; only a repair's have stamps; and both keys fit the order.
        /// </summary>
        /// <exception cref="ArgumentException">They don't.</exception>
        public void Validate()
        {
            if (string.IsNullOrEmpty(TableName) || RunNumber < 1)
            {
                throw new ArgumentException("A run chunk's bounds name no run.");
            }
            switch (Kind)
            {
                case OutputKind.Export:
                    if (PeriodStart is not DateTime start || Period?.From is not KeyBound from || from.Inclusive == false || from.Value < start || Period.To is KeyBound { Inclusive: true })
                    {
                        throw new ArgumentException("An export chunk's period starts, inclusive, at or after the period's start, and ends exclusive.");
                    }
                    break;
                case OutputKind.Snapshot:
                    if (PeriodStart != null || Period != null)
                    {
                        throw new ArgumentException("A snapshot chunk reads its whole table, with no period.");
                    }
                    break;
                case OutputKind.Repair:
                    if (PeriodStart != null || (Period != null && (Period.From is not KeyBound { Inclusive: true } || Period.To == null)))
                    {
                        throw new ArgumentException("A repair chunk's name has no period, and its period starts, inclusive, and ends.");
                    }
                    if (Stamps is not StampRange stamps || stamps.To < stamps.From)
                    {
                        throw new ArgumentException("A repair chunk reads within its stamps.");
                    }
                    break;
                default:
                    throw new ArgumentException($"A {Kind.ToOutputName()} file isn't a run chunk this release reads.");
            }
            if (Kind != OutputKind.Repair && Stamps != null)
            {
                throw new ArgumentException($"Only a repair chunk reads within stamps, not this {Kind.ToOutputName()} chunk.");
            }
            CheckKey(OrderColumns, Through, "A run chunk's last key");
            if (After is OrderKey after)
            {
                CheckKey(OrderColumns, after, "A run chunk's lower key");
            }
        }

        internal static void ValidateKey(IReadOnlyList<string> orderColumns, OrderKey key, string subject)
        {
            ArgumentNullException.ThrowIfNull(orderColumns);
            ArgumentNullException.ThrowIfNull(key);
            CheckKey(orderColumns, key, subject);
        }

        internal static void CheckKey(IReadOnlyList<string> orderColumns, OrderKey key, string subject)
        {
            if (orderColumns.Count == 0 || key.Values.Count != orderColumns.Count)
            {
                throw new ArgumentException($"{subject} has {key.Values.Count} value(s) for an order of {orderColumns.Count} column(s).");
            }
        }

        internal static void WriteColumns(Utf8JsonWriter writer, IReadOnlyList<string> columns)
        {
            writer.WriteStartArray("order");
            foreach (var column in columns)
            {
                writer.WriteStringValue(column);
            }
            writer.WriteEndArray();
        }

        internal static IReadOnlyList<string> ReadColumns(JsonElement root, string subject)
        {
            var columns = new List<string>();
            foreach (var element in StoredJson.Array(root, "order", subject))
            {
                StoredJson.RequireKind(element, JsonValueKind.String, $"{subject}'s order column");
                columns.Add(element.GetString()!);
            }
            return columns;
        }

        // Each stored form has its own layout version, which the caller passes.
        internal static void RequireLayout(JsonElement root, int layoutVersion, string subject)
        {
            var version = StoredJson.Int32(root, "version", subject);
            if (version != layoutVersion)
            {
                throw new InvalidDataException($"{subject} has layout {version}, which this release doesn't read.");
            }
        }
    }
}
