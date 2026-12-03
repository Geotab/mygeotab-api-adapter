using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The walking skeleton end to end on each engine: LogRecords2 rows inserted in a transaction that's rolled back, read
    /// by name with the declaration's column list as the publisher reads them, written through the real reader, and read
    /// back through DuckDB equal to what the database returned, times floored to whole microseconds. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class ParquetTableWriterDatabaseTests : IDisposable
    {
        readonly string directory = Path.Combine(Path.GetTempPath(), "gcap-parquet-tests", Guid.NewGuid().ToString("N"));

        public ParquetTableWriterDatabaseTests()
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

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecords2_ReadByNameFromTheDatabase_IsWrittenAsStored(string provider)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var postgreSql = provider == "PostgreSQL";
            string Quote(string name) => postgreSql ? $"\"{name}\"" : $"[{name}]";
            var table = postgreSql ? "\"LogRecords2\"" : "[dbo].[LogRecords2]";
            var declaration = TableDeclarations.LogRecords2;

            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var deviceId = await connection.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT MIN(id) FROM {(postgreSql ? "\"Devices2\"" : "[dbo].[Devices2]")}", transaction: transaction, cancellationToken: cancellationToken));
            (long Id, string GeotabId, DateTime DateTime, double Latitude, double Longitude, float Speed, DateTime Created)[] inserted =
            [
                (-9_000_000_003, "", new DateTime(2024, 1, 1), -90, 180, 0, new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_999)),
                (-9_000_000_002, "b1\u00e9\u2713\u65e5\u672c", new DateTime(2025, 3, 15, 12, 34, 56).AddTicks(1_234_567), 43.6532, -79.3832, 12.5f, new DateTime(2025, 3, 15, 12, 35, 0).AddTicks(1)),
                (-9_000_000_001, "z", new DateTime(2026, 12, 31, 23, 59, 59).AddTicks(9_999_990), double.MaxValue, 1E-300, float.MaxValue, new DateTime(1970, 1, 1)),
            ];
            var insert = $"INSERT INTO {table} ({string.Join(", ", declaration.Columns.Select(column => Quote(column.Name)))}) VALUES (@Id, @GeotabId, @DateTime, @DeviceId, @Latitude, @Longitude, @Speed, @Created)";
            foreach (var row in inserted)
            {
                var parameters = new DynamicParameters();
                parameters.Add("Id", row.Id, DbType.Int64);
                parameters.Add("GeotabId", row.GeotabId, DbType.String);
                parameters.Add("DateTime", row.DateTime, DbType.DateTime2);
                parameters.Add("DeviceId", deviceId, DbType.Int64);
                parameters.Add("Latitude", row.Latitude, DbType.Double);
                parameters.Add("Longitude", row.Longitude, DbType.Double);
                parameters.Add("Speed", row.Speed, DbType.Single);
                parameters.Add("Created", row.Created, DbType.DateTime2);
                await connection.ExecuteAsync(new CommandDefinition(insert, parameters, transaction, cancellationToken: cancellationToken));
            }

            var path = Path.Combine(directory, "LogRecords2.parquet");
            var identity = new OutputFileIdentity("5.2.0.0", "5.3.0.0", GcapDatabaseTestSupport.ProviderType(provider), "fleet_db", 20261021140000, "fedcba987654", OutputKind.Stream, 41, 43, null);
            var stored = new List<object[]>();
            BuiltFile built;
            using (var writer = new ParquetTableWriter(new ParquetSharpFileBuilderFactory(ParquetWriterOptions.Default), path, declaration, identity))
            {
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = $"SELECT {string.Join(", ", declaration.Columns.Select(column => Quote(column.Name)))} FROM {table} WHERE {Quote("id")} < -9000000000 ORDER BY {Quote("id")}";
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    var position = 41L;
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var values = new object[reader.FieldCount];
                        reader.GetValues(values);
                        stored.Add(values);
                        writer.Append(reader, position++);
                    }
                }
                built = writer.Close();
            }
            await transaction.RollbackAsync(cancellationToken);

            Assert.Equal(3, built.RowCount);
            Assert.Equal(ParquetReadBack.Microseconds(new DateTime(2024, 1, 1)), ParquetReadBack.Microseconds(built.KeyFrom.Value));
            var read = ParquetReadBack.Query($"SELECT id, GeotabId, epoch_us(\"DateTime\"), DeviceId, Latitude, Longitude, Speed, epoch_us(RecordCreationTimeUtc), _publisher_generation, _publisher_position, _publisher_kind, _publisher_source FROM read_parquet({ParquetReadBack.Literal(path)})");
            Assert.Equal(3, read.Count);
            for (var row = 0; row < 3; row++)
            {
                var database = stored[row];
                Assert.Equal(new object[]
                {
                    database[0], database[1], ParquetReadBack.Microseconds((DateTime)database[2]), database[3], database[4], database[5], database[6],
                    ParquetReadBack.Microseconds((DateTime)database[7]), 20261021140000L, 41L + row, "stream", "fleet_db",
                }, read[row]);
            }
            Assert.Equal(new object[] { inserted[0].Id, inserted[1].Id, inserted[2].Id }, stored.Select(values => values[0]));
            Assert.Equal(declaration.Columns.Count + PublisherColumns.All.Count, ParquetReadBack.Schema(path).Count);
            if (postgreSql == false)
            {
                // SQL Server keeps the seventh digit; the file holds the instant floored to the microsecond.
                Assert.Equal(new DateTime(2025, 3, 15, 12, 34, 56).AddTicks(1_234_567), stored[1][2]);
                Assert.Equal(ParquetReadBack.Microseconds(new DateTime(2025, 3, 15, 12, 34, 56).AddTicks(1_234_560)), read[1][2]);
            }
        }
    }
}
