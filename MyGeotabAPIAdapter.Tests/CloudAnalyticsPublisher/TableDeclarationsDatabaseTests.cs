using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The 29 declarations against each engine (the start-up check's column comparison is in
    /// <see cref="StartupChecksDatabaseTests"/>): each paging key leads the index runs page through, and every table's
    /// declared columns, read by name, bind to the conversion and make a file whose schema is the declaration's. Opt-in:
    /// see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class TableDeclarationsDatabaseTests : IDisposable
    {
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public TableDeclarationsDatabaseTests()
        {
            Directory.CreateDirectory(directory);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        sealed class CatalogIndex
        {
            public string TableName { get; set; }
            public string IndexName { get; set; }
            public bool IsPrimary { get; set; }
            public bool IsClustered { get; set; }
            public string Keys { get; set; }
        }

        const string PostgreSqlIndexes =
            "SELECT CAST(t.relname AS text) AS \"TableName\", CAST(ic.relname AS text) AS \"IndexName\", i.indisprimary AS \"IsPrimary\", false AS \"IsClustered\", " +
            "string_agg(CAST(a.attname AS text), ',' ORDER BY k.ord) AS \"Keys\" " +
            "FROM pg_index i JOIN pg_class t ON t.oid = i.indrelid JOIN pg_class ic ON ic.oid = i.indexrelid " +
            "JOIN pg_namespace n ON n.oid = t.relnamespace AND n.nspname = 'public' " +
            "CROSS JOIN LATERAL unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord) " +
            "JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum " +
            "WHERE CAST(t.relname AS text) = ANY(@TableNames) AND k.ord <= i.indnkeyatts " +
            "GROUP BY t.relname, ic.relname, i.indisprimary;";

        const string SqlServerIndexes =
            "SELECT t.name AS [TableName], i.name AS [IndexName], i.is_primary_key AS [IsPrimary], CAST(CASE WHEN i.type = 1 THEN 1 ELSE 0 END AS bit) AS [IsClustered], " +
            "STRING_AGG(CAST(c.name AS nvarchar(128)), ',') WITHIN GROUP (ORDER BY ic.key_ordinal) AS [Keys] " +
            "FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id " +
            "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0 " +
            "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
            "WHERE SCHEMA_NAME(t.schema_id) = N'dbo' AND t.name IN @TableNames " +
            "GROUP BY t.name, i.name, i.is_primary_key, i.type;";

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PagingKeys_LeadTheIndexRunsPageThrough(string provider)
        {
            var providerType = GcapDatabaseTestSupport.ProviderType(provider);
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var tableNames = TableDeclarations.All.Select(declaration => declaration.TableName).ToArray();
            var indexes = (await connection.QueryAsync<CatalogIndex>(new CommandDefinition(providerType == DataAccessProviderType.PostgreSQL ? PostgreSqlIndexes : SqlServerIndexes, new { TableNames = tableNames }, cancellationToken: TestContext.Current.CancellationToken)))
                .ToLookup(index => index.TableName, StringComparer.Ordinal);
            foreach (var declaration in TableDeclarations.All)
            {
                var pagingKey = providerType == DataAccessProviderType.PostgreSQL ? declaration.PostgreSqlPagingKey : declaration.SqlServerPagingKey;
                var tableIndexes = indexes[declaration.TableName].ToList();
                string[] indexKeys;
                if (declaration.TableClass == PublishedTableClass.Location)
                {
                    // Location rows are read and paged under LongLatProcessed, through the index that leads with it.
                    var readIndex = Assert.Single(tableIndexes, index => index.Keys == "LongLatProcessed,DateTime,id");
                    indexKeys = readIndex.Keys.Split(',')[1..];
                }
                else if (providerType == DataAccessProviderType.PostgreSQL)
                {
                    indexKeys = Assert.Single(tableIndexes, index => index.IsPrimary).Keys.Split(',');
                }
                else
                {
                    // The clustered key, or the primary key of a heap (DeviceStatusInfo2).
                    var index = tableIndexes.SingleOrDefault(candidate => candidate.IsClustered) ?? Assert.Single(tableIndexes, candidate => candidate.IsPrimary);
                    indexKeys = index.Keys.Split(',');
                }
                Assert.True(indexKeys.Take(pagingKey.Count).SequenceEqual(pagingKey, StringComparer.Ordinal), $"{provider} {declaration.TableName}: the paging key ({string.Join(", ", pagingKey)}) doesn't lead the index ({string.Join(", ", indexKeys)}).");
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryDeclaration_ReadByNameOnTheEngine_BindsAndMakesTheDeclaredSchema(string provider)
        {
            var providerType = GcapDatabaseTestSupport.ProviderType(provider);
            var postgreSql = providerType == DataAccessProviderType.PostgreSQL;
            string Quote(string name) => postgreSql ? $"\"{name}\"" : $"[{name}]";
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var identity = new OutputFileIdentity("5.2.0.0", "5.3.0.0", providerType, "fleet_db", 20261021150000, "00ff00ff00ff", OutputKind.Snapshot, 1, 1, 1);
            foreach (var declaration in TableDeclarations.All)
            {
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT {string.Join(", ", declaration.Columns.Select(column => Quote(column.Name)))} FROM {(postgreSql ? "" : "[dbo].")}{Quote(declaration.TableName)} WHERE 1 = 0";
                    await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                    var copiers = ColumnValueReader.Bind(reader, declaration);
                    Assert.Equal(declaration.Columns.Count, copiers.Length);
                }
                var path = Path.Combine(directory, $"{provider}_{declaration.TableName}.parquet");
                using (var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, declaration, identity))
                {
                    Assert.Equal(0, writer.Close().RowCount);
                }
                var schema = ParquetReadBack.Schema(path);
                Assert.Equal(declaration.Columns.Select(column => column.Name).Concat(PublisherColumns.All.Select(column => column.Name)), schema.Select(column => column.Name));
                Assert.Equal(declaration.Columns.Select(column => ExpectedPhysicalAndConverted(column.Type)), schema.Take(declaration.Columns.Count).Select(column => (column.Type, column.ConvertedType)));
                Assert.All(schema.Take(declaration.Columns.Count), column => Assert.Equal("OPTIONAL", column.Repetition));
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryTablesStoredRows_AreWrittenAsTheEngineReturnsThem(string provider)
        {
            var providerType = GcapDatabaseTestSupport.ProviderType(provider);
            var postgreSql = providerType == DataAccessProviderType.PostgreSQL;
            string Quote(string name) => postgreSql ? $"\"{name}\"" : $"[{name}]";
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var identity = new OutputFileIdentity("5.2.0.0", "5.3.0.0", providerType, "fleet_db", 20261021150000, "00ff00ff00ff", OutputKind.Snapshot, 1, 1, 1);
            var rowsCompared = 0;
            foreach (var declaration in TableDeclarations.All)
            {
                var pagingKey = postgreSql ? declaration.PostgreSqlPagingKey : declaration.SqlServerPagingKey;
                var path = Path.Combine(directory, $"{provider}_{declaration.TableName}_rows.parquet");
                var stored = new List<object[]>();
                using (var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, declaration, identity))
                {
                    await using (var command = connection.CreateCommand())
                    {
                        command.CommandText = $"SELECT {string.Join(", ", declaration.Columns.Select(column => Quote(column.Name)))} FROM {(postgreSql ? "" : "[dbo].")}{Quote(declaration.TableName)} ORDER BY {string.Join(", ", pagingKey.Select(Quote))}";
                        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
                        {
                            var values = new object[reader.FieldCount];
                            reader.GetValues(values);
                            stored.Add(values);
                            writer.Append(reader, 1);
                        }
                    }
                    Assert.Equal(stored.Count, writer.Close().RowCount);
                }
                var selectList = PublishedValues.DuckDbSelectList(declaration.Columns);
                var read = ParquetReadBack.Query($"SELECT {selectList} FROM read_parquet({ParquetReadBack.Literal(path)})");
                Assert.Equal(stored.Count, read.Count);
                for (var row = 0; row < stored.Count; row++)
                {
                    var expected = declaration.Columns.Select((column, ordinal) => PublishedValues.AsPublished(column.Type, stored[row][ordinal])).ToArray();
                    Assert.True(expected.SequenceEqual(read[row], PublishedValues.Comparer), $"{provider} {declaration.TableName} row {row + 1}: expected [{string.Join(", ", expected)}], read [{string.Join(", ", read[row])}].");
                }
                rowsCompared += stored.Count;
            }
            // The scratch databases hold the adapter's seeded rows: Devices2, Rules2 and Zones2 one each, Users2,
            // DefectSeverities2 and RepairStatuses2 three each, with negative ids and the sentinel dates.
            Assert.True(rowsCompared >= 12, $"Only {rowsCompared} stored rows were compared.");
        }

        static (string, string) ExpectedPhysicalAndConverted(ParquetType type)
        {
            return type switch
            {
                ParquetType.Int64 => ("INT64", null),
                ParquetType.Int32 => ("INT32", null),
                ParquetType.Int16 => ("INT32", "INT_16"),
                ParquetType.Boolean => ("BOOLEAN", null),
                ParquetType.Double => ("DOUBLE", null),
                ParquetType.Float => ("FLOAT", null),
                ParquetType.String or ParquetType.Uuid => ("BYTE_ARRAY", "UTF8"),
                ParquetType.Bytes => ("BYTE_ARRAY", null),
                ParquetType.Timestamp => ("INT64", "TIMESTAMP_MICROS"),
                _ => throw new NotSupportedException(type.ToString())
            };
        }
    }
}
