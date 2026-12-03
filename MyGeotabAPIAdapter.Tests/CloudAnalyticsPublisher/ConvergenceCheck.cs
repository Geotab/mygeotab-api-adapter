using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The rows of a table a convergence check compares: those of the scenario's own range of one column on both sides,
    /// or the whole table; for a location table, only the rows located, as the publisher reads them.
    /// </summary>
    sealed record ConvergenceScope(string Column, long From, long To)
    {
        /// <summary>The whole table, as a table exported whole is compared.</summary>
        public static ConvergenceScope WholeTable { get; } = new(null, 0, 0);

        /// <summary>The rows whose <paramref name="column"/> lies in [<paramref name="from"/>, <paramref name="to"/>].</summary>
        public static ConvergenceScope Range(string column, long from, long to) => new(column, from, to);
    }

    /// <summary>
    /// The check that the lake converges to the database, as the consumer contract's dedupe rule reads it: over every data
    /// file under a table's folder, per merge key, the rows with the highest (generation, position) win, and a tie at the
    /// top must carry identical content. The kept rows must equal the table as the database holds it, key for key and
    /// column for column. The lake is read through DuckDB, never the writer's own library; the database by plain ADO and
    /// the test's own conversions (<see cref="PublishedValues"/>), never the publisher's reader.
    /// </summary>
    static class ConvergenceCheck
    {
        const int DifferencesShown = 20;

        /// <summary>
        /// Asserts that <paramref name="table"/>'s published rows in <paramref name="lakeRoot"/> converge to its rows in the
        /// database, within <paramref name="scope"/>, and returns the number of rows compared.
        /// </summary>
        public static Task<int> AssertConvergedAsync(DbConnection admin, string provider, string lakeRoot, TableDeclaration table, ConvergenceScope scope)
        {
            var folder = Path.Combine(lakeRoot, table.TableName);
            var hasFiles = Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.parquet", SearchOption.AllDirectories).Any();
            return AssertConvergedAsync(admin, provider, hasFiles ? Path.Combine(folder, "**", "*.parquet") : null, null, table, scope);
        }

        /// <summary>
        /// Asserts the same over the published files that <paramref name="files"/> matches, a DuckDB glob that may span
        /// several roots under one prefix (null when there are none): the rows of <paramref name="source"/> alone when it's
        /// given, merged by source and key, as a consumer merges the sources under one prefix.
        /// </summary>
        public static async Task<int> AssertConvergedAsync(DbConnection admin, string provider, string files, string source, TableDeclaration table, ConvergenceScope scope)
        {
            var columns = table.Columns;
            var keyOrdinals = table.MergeKey.Select(key => columns.ToList().FindIndex(column => column.Name == key)).ToArray();
            Assert.DoesNotContain(-1, keyOrdinals);
            var location = table.TableClass == PublishedTableClass.Location;

            // The database, as it holds the table.
            string Q(string name) => Quote(provider, name);
            var filters = new List<string>();
            if (scope.Column != null)
            {
                filters.Add($"{Q(scope.Column)} BETWEEN {scope.From} AND {scope.To}");
            }
            if (location)
            {
                filters.Add($"{Q("LongLatProcessed")} = {(provider == "SQLServer" ? "1" : "true")}");
            }
            var where = filters.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", filters);
            var database = new Dictionary<string, object[]>(StringComparer.Ordinal);
            await using (var command = admin.CreateCommand())
            {
                command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => Q(column.Name)))} FROM {TableName(provider, table.TableName)}{where};";
                await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                while (await reader.ReadAsync(TestContext.Current.CancellationToken))
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    var row = columns.Select((column, ordinal) => PublishedValues.AsPublished(column.Type, values[ordinal])).ToArray();
                    database.Add(Key(row, keyOrdinals), row);
                }
            }

            // The lake, deduplicated as a consumer does.
            var lake = new Dictionary<string, object[]>(StringComparer.Ordinal);
            var differences = new List<string>();
            if (files != null)
            {
                var lakeFilters = new List<string>();
                if (scope.Column != null)
                {
                    lakeFilters.Add($"\"{scope.Column}\" BETWEEN {scope.From} AND {scope.To}");
                }
                if (source != null)
                {
                    lakeFilters.Add($"\"{PublisherColumns.Source}\" = '{source.Replace("'", "''")}'");
                }
                var lakeFilter = lakeFilters.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", lakeFilters);
                var partitionBy = string.Join(", ", (source == null ? table.MergeKey : table.MergeKey.Prepend(PublisherColumns.Source)).Select(key => $"\"{key}\""));
                var sql = $"SELECT {PublishedValues.DuckDbSelectList(columns)} FROM read_parquet({ParquetReadBack.Literal(files)}, hive_partitioning = false){lakeFilter} " +
                    $"QUALIFY rank() OVER (PARTITION BY {partitionBy} ORDER BY \"{PublisherColumns.Generation}\" DESC, \"{PublisherColumns.Position}\" DESC) = 1";
                foreach (var read in ParquetReadBack.Query(sql))
                {
                    var row = columns.Select((column, ordinal) => PublishedValues.AsRead(column.Type, read[ordinal])).ToArray();
                    var key = Key(row, keyOrdinals);
                    if (lake.TryGetValue(key, out var tied))
                    {
                        if (tied.SequenceEqual(row, PublishedValues.Comparer) == false)
                        {
                            differences.Add($"key {key}: two rows tie at the top with different content: {Describe(columns, tied, row)}");
                        }
                        continue;
                    }
                    lake.Add(key, row);
                }
            }

            foreach (var (key, row) in database.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (lake.TryGetValue(key, out var published) == false)
                {
                    differences.Add($"key {key}: in the database, not in the lake");
                }
                else if (row.SequenceEqual(published, PublishedValues.Comparer) == false)
                {
                    differences.Add($"key {key}: {Describe(columns, row, published)}");
                }
            }
            foreach (var key in lake.Keys.Where(key => database.ContainsKey(key) == false).Order(StringComparer.Ordinal))
            {
                differences.Add($"key {key}: in the lake, not in the database");
            }
            Assert.True(differences.Count == 0, $"{provider} {table.TableName} doesn't converge ({differences.Count} difference(s), {database.Count} database row(s), {lake.Count} kept from the lake); the first {DifferencesShown}:{Environment.NewLine}{string.Join(Environment.NewLine, differences.Take(DifferencesShown))}");
            return database.Count;
        }

        static string Key(object[] row, int[] keyOrdinals) => string.Join("|", keyOrdinals.Select(ordinal => PublishedValues.Show(row[ordinal])));

        // The columns whose values differ, the database's (or the first tied row's) value first.
        static string Describe(IReadOnlyList<ColumnDeclaration> columns, object[] expected, object[] actual) =>
            string.Join("; ", columns.Select((column, ordinal) => (column, ordinal))
                .Where(pair => PublishedValues.Comparer.Equals(expected[pair.ordinal], actual[pair.ordinal]) == false)
                .Select(pair => $"{pair.column.Name} {PublishedValues.Show(expected[pair.ordinal])} vs {PublishedValues.Show(actual[pair.ordinal])}"));
    }
}
