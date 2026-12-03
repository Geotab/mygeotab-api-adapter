using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The engine types the boundary generator has values for.
    /// </summary>
    enum BoundaryKind
    {
        Int64,
        Int32,
        Int16,
        Byte,
        Boolean,
        Double,
        Single,
        Text,
        Uuid,
        Bytes,
        Timestamp
    }

    /// <summary>
    /// A column of an adapter table as the engine's catalog holds it: its type in the generator's terms, its length when
    /// it's a bounded string, whether it takes NULL, and whether the database assigns it (an IDENTITY, or a sequence's
    /// default).
    /// </summary>
    sealed record CatalogColumn(string Name, BoundaryKind Kind, int? Length, bool Nullable, bool Assigned);

    /// <summary>
    /// Boundary values for the columns of the adapter's tables, by the engine's own column types, read from its catalog
    /// rather than the publisher's declarations, so a column a later release adds is either given values or fails the
    /// generator, never left out. Each type's list holds its extremes, zero and a negative; NULL where the column takes
    /// it; empty, longest and multi-byte strings (with a surrogate pair); empty and large binaries; uuids at both ends;
    /// timestamps at the scripts' sentinel dates, at the engine's limits, with a seventh digit and just before 1970; and
    /// for floating types the signed zero where the engine keeps it, and NaN and the infinities where it stores them.
    /// </summary>
    static class BoundaryValues
    {
        /// <summary>A negative that no sentinel row of the scripts uses (they take -1 to -3).</summary>
        public const long Negative = -42;

        /// <summary>The length of an unbounded string's longest value.</summary>
        public const int UnboundedLength = 10_000;

        /// <summary>The length of the large binary.</summary>
        public const int LargeBinaryLength = 70_000;

        /// <summary>The scripts' sentinel dates.</summary>
        public static readonly DateTime SentinelFrom = new(1912, 6, 23), SentinelTo = new(2099, 12, 31);

        // The pieces strings are made of: ASCII, then characters of two and three UTF-8 bytes, then a surrogate pair.
        static readonly string[] Pieces = ["a", "\u00e9", "\u2713", "\u65e5", "\U0001F600"];

        // A string with the characters a reader most often mangles.
        const string Special = "tab\t newline\n quote' backslash\\ \u00e9\u2713\u65e5\u672c \U0001F600 end";

        /// <summary>
        /// Returns <paramref name="table"/>'s columns from the engine's catalog, in their order, failing on a type the
        /// generator has no values for.
        /// </summary>
        public static async Task<List<CatalogColumn>> ReadCatalogAsync(DbConnection admin, string provider, string table)
        {
            List<CatalogColumn> columns;
            if (provider == "SQLServer")
            {
                var rows = await admin.QueryAsync<(string Name, string Type, short MaxLength, bool Nullable, bool Identity, bool Computed)>(
                    "SELECT c.name, t.name, c.max_length, c.is_nullable, c.is_identity, c.is_computed FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(@Table) ORDER BY c.column_id;",
                    new { Table = $"dbo.{table}" });
                columns = rows.Select(row =>
                {
                    Assert.False(row.Computed, $"{table}.{row.Name} is computed: the generator has no values for it.");
                    var kind = row.Type switch
                    {
                        "bigint" => BoundaryKind.Int64,
                        "int" => BoundaryKind.Int32,
                        "smallint" => BoundaryKind.Int16,
                        "tinyint" => BoundaryKind.Byte,
                        "bit" => BoundaryKind.Boolean,
                        "float" => BoundaryKind.Double,
                        "real" => BoundaryKind.Single,
                        "nvarchar" => BoundaryKind.Text,
                        "uniqueidentifier" => BoundaryKind.Uuid,
                        "varbinary" => BoundaryKind.Bytes,
                        "datetime2" => BoundaryKind.Timestamp,
                        _ => throw new NotSupportedException($"SQL Server {table}.{row.Name} is {row.Type}: the generator has no values for it.")
                    };
                    // nvarchar's max_length is in bytes, two per UTF-16 unit; -1 is nvarchar(max).
                    int? length = kind == BoundaryKind.Text && row.MaxLength != -1 ? row.MaxLength / 2 : null;
                    return new CatalogColumn(row.Name, kind, length, row.Nullable, row.Identity);
                }).ToList();
            }
            else
            {
                var rows = await admin.QueryAsync<(string Name, string Type, int? Length, string Nullable, string Identity, string Default)>(
                    "SELECT CAST(column_name AS text), CAST(data_type AS text), CAST(character_maximum_length AS integer), CAST(is_nullable AS text), CAST(is_identity AS text), CAST(column_default AS text) " +
                    "FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @Table ORDER BY ordinal_position;",
                    new { Table = table });
                columns = rows.Select(row =>
                {
                    var kind = row.Type switch
                    {
                        "bigint" => BoundaryKind.Int64,
                        "integer" => BoundaryKind.Int32,
                        "smallint" => BoundaryKind.Int16,
                        "boolean" => BoundaryKind.Boolean,
                        "double precision" => BoundaryKind.Double,
                        "real" => BoundaryKind.Single,
                        "text" or "character varying" => BoundaryKind.Text,
                        "uuid" => BoundaryKind.Uuid,
                        "bytea" => BoundaryKind.Bytes,
                        "timestamp without time zone" => BoundaryKind.Timestamp,
                        _ => throw new NotSupportedException($"PostgreSQL {table}.{row.Name} is {row.Type}: the generator has no values for it.")
                    };
                    var assigned = row.Identity == "YES" || (row.Default ?? string.Empty).StartsWith("nextval(", StringComparison.Ordinal);
                    return new CatalogColumn(row.Name, kind, row.Length, row.Nullable == "YES", assigned);
                }).ToList();
            }
            Assert.True(columns.Count > 0, $"{provider} has no table {table}.");
            return columns;
        }

        /// <summary>
        /// Whether the engine stores -0.0 as such in a float and in a real column, probed through a temporary table.
        /// </summary>
        public static async Task<(bool Double, bool Single)> KeepsNegativeZeroAsync(DbConnection admin, string provider)
        {
            var parameters = new DynamicParameters();
            parameters.Add("Double", -0.0d, DbType.Double);
            parameters.Add("Single", -0.0f, DbType.Single);
            var (storedDouble, storedSingle) = provider == "SQLServer"
                ? await admin.QuerySingleAsync<(double, float)>("DECLARE @Probe TABLE (d float, s real); INSERT INTO @Probe VALUES (@Double, @Single); SELECT d, s FROM @Probe;", parameters)
                : await admin.QuerySingleAsync<(double, float)>("CREATE TEMPORARY TABLE gcap_zero_probe (d double precision, s real); INSERT INTO gcap_zero_probe VALUES (@Double, @Single); SELECT d, s FROM gcap_zero_probe;", parameters);
            if (provider != "SQLServer")
            {
                await admin.ExecuteAsync("DROP TABLE gcap_zero_probe;");
            }
            return (BitConverter.DoubleToInt64Bits(storedDouble) == BitConverter.DoubleToInt64Bits(-0.0d), BitConverter.SingleToInt32Bits(storedSingle) == BitConverter.SingleToInt32Bits(-0.0f));
        }

        /// <summary>
        /// The boundary values of <paramref name="column"/> on <paramref name="provider"/>, NULL last where it takes NULL.
        /// </summary>
        public static List<object> Cases(string provider, CatalogColumn column, (bool Double, bool Single) keepsNegativeZero)
        {
            // NaN, the infinities and the subnormals are stored by PostgreSQL only; SQL Server refuses them.
            var postgreSql = provider == "PostgreSQL";
            List<object> cases = column.Kind switch
            {
                BoundaryKind.Int64 => [long.MinValue, long.MaxValue, 0L, Negative],
                BoundaryKind.Int32 => [int.MinValue, int.MaxValue, 0, (int)Negative],
                BoundaryKind.Int16 => [short.MinValue, short.MaxValue, (short)0, (short)Negative],
                BoundaryKind.Byte => [byte.MinValue, byte.MaxValue],
                BoundaryKind.Boolean => [true, false],
                BoundaryKind.Double =>
                [
                    0d, double.MinValue, double.MaxValue, 2.2250738585072014E-308, -1.5d,
                    .. keepsNegativeZero.Double ? new object[] { -0.0d } : [],
                    .. postgreSql ? new object[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon } : [],
                ],
                BoundaryKind.Single =>
                [
                    0f, float.MinValue, float.MaxValue, 1.17549435E-38f, -1.5f,
                    .. keepsNegativeZero.Single ? new object[] { -0.0f } : [],
                    .. postgreSql ? new object[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon } : [],
                ],
                BoundaryKind.Text => [string.Empty, Longest(provider, column.Length), Fit(provider, Special, column.Length), "a"],
                BoundaryKind.Uuid => [Guid.Empty, new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff"), new Guid("0a1b2c3d-4e5f-4061-8273-94a5b6c7d8e9")],
                BoundaryKind.Bytes => [Array.Empty<byte>(), Enumerable.Range(0, LargeBinaryLength).Select(index => (byte)(index * 31 + 7)).ToArray(), new byte[] { 0x00, 0xff }],
                BoundaryKind.Timestamp =>
                [
                    SentinelFrom, SentinelTo, DateTime.MaxValue, DateTime.MinValue, new DateTime(2026, 10, 26, 12, 34, 56).AddTicks(1_234_567),
                    new DateTime(1970, 1, 1), new DateTime(1969, 12, 31, 23, 59, 59).AddTicks(9_999_999),
                ],
                _ => throw new NotSupportedException(column.Kind.ToString())
            };
            if (column.Nullable)
            {
                cases.Add(null);
            }
            return cases;
        }

        /// <summary>
        /// An ordinary value of <paramref name="column"/>'s type for row <paramref name="row"/>, past its boundary values:
        /// distinct per row, so a unique column stays unique, and short enough for the narrowest string column.
        /// </summary>
        public static object Ordinary(CatalogColumn column, int row) => column.Kind switch
        {
            BoundaryKind.Int64 => 1_000_000L + row,
            BoundaryKind.Int32 => 1_000 + row,
            BoundaryKind.Int16 => (short)(100 + row),
            BoundaryKind.Byte => (byte)(10 + row),
            BoundaryKind.Boolean => row % 2 == 0,
            BoundaryKind.Double => row + 0.25d,
            BoundaryKind.Single => row + 0.5f,
            BoundaryKind.Text => Fit("PostgreSQL", $"p{row}", column.Length),
            BoundaryKind.Uuid => new Guid(row, (short)0x4a11, (short)0x4b22, [0x8c, 0x33, 0, 0, 0, 0, 0, 0x5e]),
            BoundaryKind.Bytes => new[] { (byte)row },
            BoundaryKind.Timestamp => new DateTime(2026, 10, 1).AddMinutes(row),
            _ => throw new NotSupportedException(column.Kind.ToString())
        };

        // The longest string the column takes: its length, or UnboundedLength, counted as the engine counts it (UTF-16
        // units on SQL Server, characters on PostgreSQL), made of the pieces in turn, a surrogate pair never split.
        static string Longest(string provider, int? length)
        {
            var target = length ?? UnboundedLength;
            var text = new StringBuilder();
            var used = 0;
            for (var index = 0; ; index++)
            {
                var piece = Pieces[index % Pieces.Length];
                var size = Size(provider, piece);
                if (used + size > target)
                {
                    break;
                }
                text.Append(piece);
                used += size;
            }
            text.Append('z', target - used);
            return text.ToString();
        }

        // The text cut to the column's length, a surrogate pair never split.
        static string Fit(string provider, string text, int? length)
        {
            if (length == null)
            {
                return text;
            }
            var fitted = new StringBuilder();
            var used = 0;
            for (var index = 0; index < text.Length; index += char.IsSurrogatePair(text, index) ? 2 : 1)
            {
                var element = char.IsSurrogatePair(text, index) ? text.Substring(index, 2) : text.Substring(index, 1);
                if (used + Size(provider, element) > length)
                {
                    break;
                }
                fitted.Append(element);
                used += Size(provider, element);
            }
            return fitted.ToString();
        }

        static int Size(string provider, string element) => provider == "SQLServer" ? element.Length : char.ConvertToUtf32(element, 0) > 0xFFFF ? 1 : element.Length;
    }
}
