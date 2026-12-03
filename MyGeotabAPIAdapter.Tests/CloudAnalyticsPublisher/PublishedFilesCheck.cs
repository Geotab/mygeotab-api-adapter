using MyGeotabAPIAdapter.CloudAnalyticsPublisher;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The published files against what describes them. Each data file's schema, every attribute DuckDB reports, equals
    /// the schema its declaration makes in a file of no rows, so it never depends on the engine the rows came from, and
    /// two engines' files of a table have the same schema. Its footer holds exactly the keys a data file's footer holds,
    /// each the value the publisher, the table and the file's log event give it. And each <c>file</c> event of the
    /// publication log matches its file: its row count, its partition-key range the file's statistics of that column,
    /// its last position the highest <c>_publisher_position</c>, its first at most the lowest. The files are read
    /// together, a few DuckDB queries in all.
    /// </summary>
    static class PublishedFilesCheck
    {
        const string SchemaColumns = "name, type, type_length, repetition_type, num_children, converted_type, scale, precision, field_id, CAST(logical_type AS VARCHAR)";

        /// <summary>
        /// Asserts the above for every data file of every table the world's publisher wrote, and returns how many files it
        /// checked, failing if there are none. <paramref name="scratch"/> takes the reference files.
        /// </summary>
        public static int AssertFilesMatchTheirLog(ConvergenceWorld world, string scratch)
        {
            var publisher = world.Publisher;
            var files = TableDeclarations.All.SelectMany(table => publisher.PublishedPaths(table.TableName).Select(path => (Table: table, Path: path))).ToList();
            Assert.True(files.Count > 0, "The publisher wrote no data files to check.");
            return AssertFilesMatchTheirLog(publisher.LocalRoot, world.Provider, publisher.SourceName, scratch, publisher.Query(OutputNames.PublicationLogFolder, FileEventsSql), files, new Dictionary<string, PendingDataFile>(StringComparer.Ordinal));
        }

        /// <summary>
        /// The <c>file</c> events' columns this check reads, from the publication log files <c>{0}</c> names.
        /// </summary>
        public const string FileEventsSql = "SELECT file_path, table_name, kind, position_first, position_last, row_count, epoch_us(key_from), epoch_us(key_to), generation, generation_token FROM read_parquet({0}) WHERE event = 'file'";

        /// <summary>
        /// A data file of a cycle a kill left pending, as <c>gcap.PendingFile</c> records it.
        /// </summary>
        public sealed record PendingDataFile(long RowCount, long ByteSize, string Sha256);

        /// <summary>
        /// Asserts the above for <paramref name="files"/>, below <paramref name="lakeRoot"/>, against the log's
        /// <paramref name="events"/> (<see cref="FileEventsSql"/>'s rows): every event's file is there, and a file no event
        /// names must be one of a pending cycle's (<paramref name="pending"/>, by path below the root), which a publisher
        /// killed between a data file's upload and its log's leaves: its schema is checked, and its rows, size and SHA-256
        /// are the ones recorded. Returns how many files it checked.
        /// </summary>
        public static int AssertFilesMatchTheirLog(string lakeRoot, string provider, string sourceName, string scratch, IReadOnlyList<object[]> events, IReadOnlyList<(TableDeclaration Table, string Path)> files, IReadOnlyDictionary<string, PendingDataFile> pending)
        {
            var byPath = new Dictionary<string, object[]>(StringComparer.Ordinal);
            foreach (var logEvent in events)
            {
                Assert.True(byPath.TryAdd((string)logEvent[0], logEvent), $"Two file events name {logEvent[0]}.");
            }
            var onDisk = files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
            var missing = byPath.Keys.Where(path => onDisk.Contains(path) == false).Order(StringComparer.Ordinal).ToList();
            Assert.True(missing.Count == 0, $"The log names files that aren't there: {string.Join(", ", missing.Take(10))}.");
            var unlogged = files.Where(file => byPath.ContainsKey(file.Path) == false).Select(file => file.Path).Order(StringComparer.Ordinal).ToList();
            var strays = unlogged.Where(path => pending.ContainsKey(path) == false).ToList();
            Assert.True(strays.Count == 0, $"Files that neither the log nor a pending cycle names: {string.Join(", ", strays.Take(10))}.");
            if (files.Count == 0)
            {
                return 0;
            }

            // Each file by the name DuckDB gives it back, and the files' schemas, footers, rows and statistics, read together.
            string Full(string path) => Path.Combine(lakeRoot, path).Replace('\\', '/');
            var all = List(files.Select(file => Full(file.Path)));
            var schemas = Schemas(all);
            var references = Schemas(List(TableDeclarations.All.Select(table => Reference(table, scratch).Replace('\\', '/'))));
            var footers = ParquetReadBack.Query($"SELECT file_name, decode(key), decode(value) FROM parquet_kv_metadata({all})")
                .GroupBy(row => (string)row[0], StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToDictionary(row => (string)row[1], row => (string)row[2], StringComparer.Ordinal), StringComparer.Ordinal);
            var rowCounts = ParquetReadBack.Query($"SELECT file_name, num_rows FROM parquet_file_metadata({all})").ToDictionary(row => (string)row[0], row => (long)row[1], StringComparer.Ordinal);
            var keyed = files.Where(file => file.Table.PartitionKey != null).ToList();
            var statistics = keyed.Count == 0 ? [] : ParquetReadBack.Query(
                    $"SELECT m.file_name, min(epoch_us(CAST(m.stats_min_value AS TIMESTAMPTZ))), max(epoch_us(CAST(m.stats_max_value AS TIMESTAMPTZ))) FROM parquet_metadata({List(keyed.Select(file => Full(file.Path)))}) m " +
                    $"JOIN (VALUES {string.Join(", ", keyed.Select(file => $"({ParquetReadBack.Literal(Full(file.Path))}, '{file.Table.PartitionKey}')"))}) AS k(file_name, path_in_schema) USING (file_name, path_in_schema) GROUP BY m.file_name")
                .ToDictionary(row => (string)row[0], row => ((long?)row[1], (long?)row[2]), StringComparer.Ordinal);
            var positions = files.GroupBy(file => file.Table.TableName, StringComparer.Ordinal)
                .SelectMany(group => ParquetReadBack.Query($"SELECT filename, min(\"{PublisherColumns.Position}\"), max(\"{PublisherColumns.Position}\") FROM read_parquet({List(group.Select(file => Full(file.Path)))}, filename = true) GROUP BY filename"))
                .ToDictionary(row => (string)row[0], row => ((long?)row[1], (long?)row[2]), StringComparer.Ordinal);

            var adapterVersions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (table, path) in files)
            {
                var file = Full(path);
                if (byPath.TryGetValue(path, out var logEvent) == false)
                {
                    var recorded = pending[path];
                    Assert.Equal(references[Reference(table, scratch).Replace('\\', '/')], schemas[file]);
                    var bytes = File.ReadAllBytes(Path.Combine(lakeRoot, path));
                    var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                    Assert.True((rowCounts[file], (long)bytes.Length, sha256) == (recorded.RowCount, recorded.ByteSize, recorded.Sha256),
                        $"{path}, a pending cycle's file: {rowCounts[file]} rows, {bytes.Length} bytes, SHA-256 {sha256}; recorded {recorded.RowCount}, {recorded.ByteSize}, {recorded.Sha256}.");
                    continue;
                }
                var (kind, positionFirst, positionLast, rowCount, keyFrom, keyTo) = ((string)logEvent[2], (long?)logEvent[3], (long?)logEvent[4], (long)logEvent[5], (long?)logEvent[6], (long?)logEvent[7]);
                Assert.Equal(table.TableName, (string)logEvent[1]);

                Assert.Equal(references[Reference(table, scratch).Replace('\\', '/')], schemas[file]);

                var footer = footers[file];
                string[] keys =
                [
                    "publisher.version", "publisher.layout_version", "adapter.database_version", "source.engine", "source.name", "table", "table.schema_version",
                    "kind", "generation", "generation_token", "position_first", "position_last", .. kind == "stream" ? Array.Empty<string>() : ["run"],
                ];
                Assert.Equal(keys.Order(StringComparer.Ordinal), footer.Keys.Order(StringComparer.Ordinal));
                Assert.Equal(PublisherService.PublisherVersion, footer["publisher.version"]);
                Assert.Equal("1", footer["publisher.layout_version"]);
                Assert.Equal(provider, footer["source.engine"]);
                Assert.Equal(sourceName, footer["source.name"]);
                Assert.Equal(table.TableName, footer["table"]);
                Assert.Equal(table.SchemaVersion.ToString(CultureInfo.InvariantCulture), footer["table.schema_version"]);
                Assert.Equal(kind, footer["kind"]);
                Assert.Equal(Convert.ToString(logEvent[8], CultureInfo.InvariantCulture), footer["generation"]);
                Assert.Equal((string)logEvent[9], footer["generation_token"]);
                Assert.Equal(Convert.ToString(positionFirst, CultureInfo.InvariantCulture), footer["position_first"]);
                Assert.Equal(Convert.ToString(positionLast, CultureInfo.InvariantCulture), footer["position_last"]);
                adapterVersions.Add(footer["adapter.database_version"]);

                Assert.Equal(rowCount, rowCounts[file]);
                var (lowest, highest) = positions[file];
                Assert.True(positionLast == highest && positionFirst <= lowest, $"{path}: the log's positions {positionFirst}..{positionLast}, the rows' {lowest}..{highest}.");
                if (table.PartitionKey == null)
                {
                    Assert.True(keyFrom == null && keyTo == null, $"{path}: an unpartitioned table's file with a key range in the log.");
                }
                else
                {
                    Assert.True((keyFrom, keyTo) == statistics[file], $"{path}: the log's key range {keyFrom}..{keyTo}, the file's statistics {statistics[file]}.");
                }
            }
            Assert.True(byPath.Count == 0 || (adapterVersions.Count == 1 && adapterVersions.Single().Length > 0), $"The files name adapter database versions {string.Join(", ", adapterVersions)}.");
            return files.Count;
        }

        // The paths as a DuckDB list.
        static string List(IEnumerable<string> paths) => "[" + string.Join(", ", paths.Select(ParquetReadBack.Literal)) + "]";

        // Each file's schema elements, in order, every attribute but the file's name.
        static Dictionary<string, List<string>> Schemas(string files) =>
            ParquetReadBack.Query($"SELECT file_name, {SchemaColumns} FROM parquet_schema({files})")
                .GroupBy(row => (string)row[0], StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(row => string.Join("|", row.Skip(1).Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)))).ToList(), StringComparer.Ordinal);

        // A file of no rows of the table, from its declaration alone.
        static string Reference(TableDeclaration table, string scratch)
        {
            var path = Path.Combine(scratch, $"reference_{table.TableName}.parquet");
            if (File.Exists(path) == false)
            {
                Directory.CreateDirectory(scratch);
                var identity = new OutputFileIdentity("5.2.0.0", "5.3.0.0", MyGeotabAPIAdapter.Database.ConnectionInfo.DataAccessProviderType.PostgreSQL, "fleet_db", 20261021150000, "00ff00ff00ff", OutputKind.Snapshot, 1, 1, 1);
                using var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, table, identity);
                writer.Close();
            }
            return path;
        }
    }
}
