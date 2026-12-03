using System.Text;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Generates the Snowflake SQL that creates the tables the files load into: a <c>CREATE TABLE IF NOT EXISTS</c> per
    /// published table, with the table's columns then the publisher's, and one for the publication log. It's generated
    /// from the same declarations that write the files, and the release's copy, <c>docs/snowflake-create-tables.sql</c>,
    /// is kept equal to it by a unit test.
    /// </summary>
    /// <remarks>
    /// Every column is nullable, so a file without a column that a later release adds still loads. Names are written
    /// unquoted, so Snowflake stores them in upper case, and the pipes' <c>MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE</c>
    /// matches them with the files' names. A name that is one of Snowflake's keywords is upper-cased and quoted, which
    /// names the same column.
    /// </remarks>
    public static class SnowflakeTableSql
    {
        /// <summary>
        /// Snowflake's reserved and limited keywords, as its SQL reference lists them ("Reserved and limited keywords").
        /// A name that is one of them is quoted, whatever its limitation.
        /// </summary>
        public static IReadOnlySet<string> Keywords { get; } = new HashSet<string>(StringComparer.Ordinal)
        {
            "ACCOUNT", "ALL", "ALTER", "AND", "ANY", "AS", "BETWEEN", "BY", "CASE", "CAST", "CHECK", "COLUMN", "CONNECT",
            "CONNECTION", "CONSTRAINT", "CREATE", "CROSS", "CURRENT", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP",
            "CURRENT_USER", "DATABASE", "DELETE", "DISTINCT", "DROP", "ELSE", "EXISTS", "FALSE", "FOLLOWING", "FOR", "FROM",
            "FULL", "GRANT", "GROUP", "GSCLUSTER", "HAVING", "ILIKE", "IN", "INCREMENT", "INNER", "INSERT", "INTERSECT",
            "INTO", "IS", "ISSUE", "JOIN", "LATERAL", "LEFT", "LIKE", "LOCALTIME", "LOCALTIMESTAMP", "MINUS", "NATURAL",
            "NOT", "NULL", "OF", "ON", "OR", "ORDER", "ORGANIZATION", "QUALIFY", "REGEXP", "REVOKE", "RIGHT", "RLIKE", "ROW",
            "ROWS", "SAMPLE", "SCHEMA", "SELECT", "SET", "SOME", "START", "TABLE", "TABLESAMPLE", "THEN", "TO", "TRIGGER",
            "TRUE", "TRY_CAST", "UNION", "UNIQUE", "UPDATE", "USING", "VALUES", "VIEW", "WHEN", "WHENEVER", "WHERE",
            "WINDOW", "WITH",
        };

        static readonly string[] Header =
        [
            "-- The Snowflake tables that the Cloud Analytics Publisher's files load into: one per published table, then the",
            "-- publication log. Run it in the database and schema that your pipes load into, before you create the pipes.",
            "--",
            "-- It's generated from the publisher's table declarations, the same ones that write the files, and a unit test",
            "-- keeps it equal to them, so don't edit it by hand.",
            "--",
            "-- Every column is nullable, so a file without a column that a later release adds still loads. Names are",
            "-- unquoted, so Snowflake stores them in upper case, and the pipes' MATCH_BY_COLUMN_NAME = CASE_INSENSITIVE",
            "-- matches them with the files' names. A name that's a Snowflake keyword is quoted in upper case, which names the",
            "-- same column. Timestamps are TIMESTAMP_LTZ because the files hold UTC instants: a plain TIMESTAMP column is",
            "-- TIMESTAMP_NTZ by default, and a value loaded into one may be converted through the session's time zone.",
        ];

        /// <summary>
        /// Returns the SQL for every published table, in <see cref="TableDeclarations.All"/>'s order, then the
        /// publication log's.
        /// </summary>
        public static string Generate()
        {
            return Generate(TableDeclarations.All);
        }

        /// <summary>
        /// Returns the SQL for <paramref name="declarations"/>, in order, then the publication log's. Lines end in LF.
        /// </summary>
        public static string Generate(IReadOnlyList<TableDeclaration> declarations)
        {
            var sql = new StringBuilder();
            foreach (var line in Header)
            {
                sql.Append(line).Append('\n');
            }
            foreach (var declaration in declarations)
            {
                AppendTable(sql, declaration.TableName, declaration.Columns.Select(column => (column.Name, column.Type)).Concat(PublisherColumns.All.Select(column => (column.Name, column.Type))).ToList());
            }
            AppendTable(sql, PublicationLog.TableName, PublicationLog.Columns.Select(column => (column.Name, column.Type)).ToList());
            return sql.ToString();
        }

        /// <summary>
        /// Returns the Snowflake type a column of <paramref name="type"/> loads into, with
        /// <c>USE_LOGICAL_TYPE = TRUE</c>.
        /// </summary>
        public static string ColumnType(ParquetType type)
        {
            return type switch
            {
                ParquetType.Int64 or ParquetType.Int32 or ParquetType.Int16 => "NUMBER(38,0)",
                ParquetType.Double or ParquetType.Float => "FLOAT",
                ParquetType.String or ParquetType.Uuid => "VARCHAR",
                ParquetType.Bytes => "BINARY",
                ParquetType.Boolean => "BOOLEAN",
                ParquetType.Timestamp => "TIMESTAMP_LTZ",
                _ => throw new NotSupportedException($"The '{type}' ParquetType is not supported.")
            };
        }

        /// <summary>
        /// Returns <paramref name="name"/> as the SQL names it: as it is, or upper-cased and quoted if it's one of
        /// <see cref="Keywords"/>. Both name the column Snowflake stores in upper case. A name that couldn't be written
        /// unquoted (ASCII letters, digits and underscores, not starting with a digit) is refused.
        /// </summary>
        public static string Identifier(string name)
        {
            if (string.IsNullOrEmpty(name) || (char.IsAsciiLetter(name[0]) || name[0] == '_') == false || name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') == false)
            {
                throw new ArgumentException($"'{name}' is not a name Snowflake can store unquoted: it must be ASCII letters, digits and underscores, starting with a letter or an underscore.", nameof(name));
            }
            var upper = name.ToUpperInvariant();
            return Keywords.Contains(upper) ? $"\"{upper}\"" : name;
        }

        static void AppendTable(StringBuilder sql, string tableName, IReadOnlyList<(string Name, ParquetType Type)> columns)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                if (names.Add(column.Name) == false)
                {
                    throw new InvalidOperationException($"Table {tableName} has two columns named '{column.Name}' once Snowflake upper-cases them.");
                }
            }
            sql.Append('\n').Append("CREATE TABLE IF NOT EXISTS ").Append(Identifier(tableName)).Append(" (\n");
            for (var index = 0; index < columns.Count; index++)
            {
                sql.Append("    ").Append(Identifier(columns[index].Name)).Append(' ').Append(ColumnType(columns[index].Type));
                sql.Append(index < columns.Count - 1 ? ",\n" : "\n");
            }
            sql.Append(");\n");
        }
    }
}
