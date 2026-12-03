using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The generated Snowflake SQL: equal to the committed golden file (<c>MYGEOTABAPIADAPTER_WRITE_GOLDEN_FILES=1</c>
    /// rewrites it, for review); a statement per published table in order, then the publication log's; every declared
    /// column and the publisher's four, each with its Snowflake type and none NOT NULL; only Trips2's <c>Start</c>
    /// quoted; and names Snowflake couldn't store unquoted, or that collide once upper-cased, refused.
    /// </summary>
    public sealed class SnowflakeTableSqlTests
    {
        const string CreateTable = "CREATE TABLE IF NOT EXISTS ";

        static readonly Dictionary<ParquetType, string> SnowflakeTypes = new()
        {
            [ParquetType.Int64] = "NUMBER(38,0)",
            [ParquetType.Int32] = "NUMBER(38,0)",
            [ParquetType.Int16] = "NUMBER(38,0)",
            [ParquetType.Double] = "FLOAT",
            [ParquetType.Float] = "FLOAT",
            [ParquetType.String] = "VARCHAR",
            [ParquetType.Uuid] = "VARCHAR",
            [ParquetType.Bytes] = "BINARY",
            [ParquetType.Boolean] = "BOOLEAN",
            [ParquetType.Timestamp] = "TIMESTAMP_LTZ",
        };

        static string GoldenFilePath()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) == false)
            {
                directory = directory.Parent;
            }
            Assert.True(directory != null, $"Could not find MyGeotabAPIAdapter.sln above {AppContext.BaseDirectory}.");
            return Path.Combine(directory.FullName, "MyGeotabAPIAdapter.CloudAnalyticsPublisher", "docs", "snowflake-create-tables.sql");
        }

        /// <summary>
        /// Parses the SQL into its statements, checking its shape: comment and blank lines outside the statements, each
        /// statement's column lines indented, a comma after every one but the last.
        /// </summary>
        static List<(string Table, List<string> Columns)> Statements(string sql)
        {
            var statements = new List<(string Table, List<string> Columns)>();
            List<string> lines = null;
            foreach (var line in sql.Split('\n'))
            {
                if (line.StartsWith(CreateTable, StringComparison.Ordinal))
                {
                    Assert.Null(lines);
                    Assert.EndsWith(" (", line);
                    lines = [];
                    statements.Add((line[CreateTable.Length..^2], lines));
                }
                else if (line == ");")
                {
                    Assert.NotNull(lines);
                    Assert.NotEmpty(lines);
                    Assert.All(lines.Take(lines.Count - 1), column => Assert.EndsWith(",", column));
                    Assert.DoesNotContain(",", lines[^1]);
                    for (var index = 0; index < lines.Count - 1; index++)
                    {
                        lines[index] = lines[index][..^1];
                    }
                    lines = null;
                }
                else if (lines != null)
                {
                    Assert.StartsWith("    ", line);
                    lines.Add(line[4..]);
                }
                else
                {
                    Assert.True(line.Length == 0 || line.StartsWith("-- ", StringComparison.Ordinal) || line == "--", $"A line outside a statement: '{line}'.");
                }
            }
            Assert.Null(lines);
            return statements;
        }

        [Fact]
        public void Generate_EqualsTheGoldenFile_WithLfLineEndings()
        {
            var generated = SnowflakeTableSql.Generate();
            var path = GoldenFilePath();
            if (Environment.GetEnvironmentVariable("MYGEOTABAPIADAPTER_WRITE_GOLDEN_FILES") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, generated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            Assert.True(File.Exists(path), $"{path} is missing: run the tests with MYGEOTABAPIADAPTER_WRITE_GOLDEN_FILES=1 to write it, then review it.");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), generated);
            Assert.DoesNotContain("\r", generated);
            Assert.EndsWith(");\n", generated);
        }

        [Fact]
        public void EveryPublishedTable_HasAStatement_InOrder_ThenThePublicationLog()
        {
            Assert.Equal(TableDeclarations.All.Select(declaration => declaration.TableName).Append("publication_log"), Statements(SnowflakeTableSql.Generate()).Select(statement => statement.Table));
        }

        [Fact]
        public void EveryDeclaredColumn_AndThePublishers_HasItsSnowflakeType_AndNoneIsNotNull()
        {
            var sql = SnowflakeTableSql.Generate();
            var statements = Statements(sql).ToDictionary(statement => statement.Table, statement => statement.Columns);
            string[] publishers = ["_publisher_generation NUMBER(38,0)", "_publisher_position NUMBER(38,0)", "_publisher_kind VARCHAR", "_publisher_source VARCHAR"];
            foreach (var declaration in TableDeclarations.All)
            {
                var expected = declaration.Columns.Select(column => $"{(column.Name == "Start" ? "\"START\"" : column.Name)} {SnowflakeTypes[column.Type]}").Concat(publishers);
                Assert.Equal(expected, statements[declaration.TableName]);
            }
            Assert.Equal(new[] { "log_number NUMBER(38,0)", "event_number NUMBER(38,0)", "event VARCHAR", "recorded_utc TIMESTAMP_LTZ", "generation NUMBER(38,0)", "generation_token VARCHAR", "source VARCHAR", "table_name VARCHAR", "kind VARCHAR", "schema_version NUMBER(38,0)", "file_path VARCHAR", "position_first NUMBER(38,0)", "position_last NUMBER(38,0)", "row_count NUMBER(38,0)", "key_from TIMESTAMP_LTZ", "key_to TIMESTAMP_LTZ", "reason VARCHAR", "detail VARCHAR" }, statements["publication_log"]);
            Assert.Equal(402 + 29 * 4 + 18, statements.Values.Sum(columns => columns.Count));
            Assert.DoesNotContain("NOT NULL", sql, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void OnlyTrips2sStart_IsQuoted()
        {
            var quoted = TableDeclarations.All.SelectMany(declaration => declaration.Columns.Select(column => (declaration.TableName, column.Name))).Where(pair => SnowflakeTableSql.Identifier(pair.Name) != pair.Name).ToList();
            Assert.Equal(new[] { ("Trips2", "Start") }, quoted);
            Assert.All(PublisherColumns.All.Concat(PublicationLog.Columns), column => Assert.Equal(column.Name, SnowflakeTableSql.Identifier(column.Name)));
            Assert.All(TableDeclarations.All.Select(declaration => declaration.TableName).Append(PublicationLog.TableName), name => Assert.Equal(name, SnowflakeTableSql.Identifier(name)));
            var sql = SnowflakeTableSql.Generate();
            Assert.Equal(2, sql.Count(character => character == '"'));
            Assert.Contains("\n    \"START\" TIMESTAMP_LTZ,\n", sql);
        }

        [Theory]
        [InlineData("Start", "\"START\"")]
        [InlineData("start", "\"START\"")]
        [InlineData("START", "\"START\"")]
        [InlineData("Order", "\"ORDER\"")]
        [InlineData("current_date", "\"CURRENT_DATE\"")]
        [InlineData("Constraint", "\"CONSTRAINT\"")]
        [InlineData("StartTime", "StartTime")]
        [InlineData("DateTime", "DateTime")]
        [InlineData("id", "id")]
        [InlineData("_publisher_kind", "_publisher_kind")]
        public void Identifier_QuotesOnlyKeywords_UpperCased(string name, string expected)
        {
            Assert.Equal(expected, SnowflakeTableSql.Identifier(name));
        }

        [Fact]
        public void EveryKeyword_IsQuotedUpperCased_InAnyCase_AndUnderTurkishCasing()
        {
            // Snowflake's SQL reference listed 92 reserved and limited keywords when this was written (2026-10-21).
            Assert.Equal(92, SnowflakeTableSql.Keywords.Count);
            Assert.All(SnowflakeTableSql.Keywords, keyword => Assert.Equal($"\"{keyword}\"", SnowflakeTableSql.Identifier(keyword.ToLowerInvariant())));
            var original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
                Assert.Equal("\"IN\"", SnowflakeTableSql.Identifier("in"));
                Assert.Equal("\"ILIKE\"", SnowflakeTableSql.Identifier("ilike"));
                Assert.Equal(SnowflakeTableSql.Generate(), WithCulture(CultureInfo.InvariantCulture, SnowflakeTableSql.Generate));
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        static string WithCulture(CultureInfo culture, Func<string> generate)
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = culture;
                return generate();
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("1st")]
        [InlineData("a b")]
        [InlineData("a-b")]
        [InlineData("a\"b")]
        [InlineData("a$b")]
        public void Identifier_RefusesANameSnowflakeCouldntStoreUnquoted(string name)
        {
            Assert.Throws<ArgumentException>(() => SnowflakeTableSql.Identifier(name));
        }

        [Fact]
        public void Identifier_RefusesANonAsciiLetter()
        {
            Assert.Throws<ArgumentException>(() => SnowflakeTableSql.Identifier("Caf" + (char)0xE9));
        }

        [Fact]
        public void ColumnsThatCollideOnceUpperCased_AreRefused()
        {
            var twice = TableDeclarations.LogRecords2 with { Columns = [.. TableDeclarations.LogRecords2.Columns, new ColumnDeclaration("ID", ParquetType.Int64)] };
            Assert.Contains("two columns named 'ID'", Assert.Throws<InvalidOperationException>(() => SnowflakeTableSql.Generate([twice])).Message);
            var publishers = TableDeclarations.LogRecords2 with { Columns = [.. TableDeclarations.LogRecords2.Columns, new ColumnDeclaration("_PUBLISHER_KIND", ParquetType.String)] };
            Assert.Contains("two columns named '_publisher_kind'", Assert.Throws<InvalidOperationException>(() => SnowflakeTableSql.Generate([publishers])).Message);
        }

        [Fact]
        public void ATableOrColumnNameSnowflakeCouldntStoreUnquoted_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => SnowflakeTableSql.Generate([TableDeclarations.LogRecords2 with { TableName = "Log Records" }]));
            Assert.Throws<ArgumentException>(() => SnowflakeTableSql.Generate([TableDeclarations.LogRecords2 with { Columns = [new ColumnDeclaration("Date-Time", ParquetType.Timestamp)] }]));
        }
    }
}
