using Dapper;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="DIGInvalidRecordsCursorDatabaseTests"/> one at a time, because they share one row.
    /// </summary>
    [CollectionDefinition(nameof(DIGInvalidRecordsCursorDatabaseTestCollection), DisableParallelization = true)]
    public class DIGInvalidRecordsCursorDatabaseTestCollection
    {
    }

    /// <summary>
    /// DIG's API declares the invalid record set's NextResultKey as a 64-bit integer, and the adapter stores the last one it
    /// received in gda.DIGInvalidRecordsCursor.NextResultKey, so that retrieval resumes there. These tests check that the
    /// column holds, and the adapter writes and reads back, a key beyond the 32-bit range, and that the column keeps its
    /// default of 0, which the adapter reads as "start from the beginning".
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if a service tracking row
    /// carries an AdapterVersion, which the adapter sets when it starts, so it has used the database. A test puts the
    /// cursor row back as it found it when it ends.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGInvalidRecordsCursorDatabaseTestCollection))]
    public class DIGInvalidRecordsCursorDatabaseTests
    {
        static string DigConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch database holding the gda schema to run this test.");
            }
            return connectionString;
        }

        sealed class CursorRow
        {
            public int Id { get; set; }
            public long NextResultKey { get; set; }
            public DateTime LastUpdatedUtc { get; set; }
        }

        /// <summary>
        /// Refuses a database the adapter has used; puts the cursor row back as it found it when disposed.
        /// </summary>
        sealed class CursorRestorer : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly CursorRow original;

            CursorRestorer(string provider, string connectionString, CursorRow original)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                this.original = original;
            }

            public static async Task<CursorRestorer> CaptureAsync(string provider, string connectionString)
            {
                using var connection = OpenConnection(provider, connectionString);
                var rowsWithAdapterVersion = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""OServiceTracking"" WHERE ""AdapterVersion"" IS NOT NULL;",
                    "SELECT COUNT(*) FROM [gda].[OServiceTracking] WHERE AdapterVersion IS NOT NULL;"));
                Assert.True(rowsWithAdapterVersion == 0, $"{rowsWithAdapterVersion} service tracking row(s) carry an AdapterVersion, so the adapter has used the database. Point the tests at a scratch database.");
                var rows = (await ReadRowsAsync(provider, connectionString)).ToList();
                Assert.True(rows.Count == 1, $"gda.DIGInvalidRecordsCursor holds {rows.Count} row(s); the schema scripts seed exactly one.");
                return new CursorRestorer(provider, connectionString, rows[0]);
            }

            public async ValueTask DisposeAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                await connection.ExecuteAsync(Sql(provider,
                    @"UPDATE gda.""DIGInvalidRecordsCursor"" SET ""NextResultKey"" = @NextResultKey, ""LastUpdatedUtc"" = @LastUpdatedUtc WHERE ""id"" = @Id;",
                    "UPDATE [gda].[DIGInvalidRecordsCursor] SET NextResultKey = @NextResultKey, LastUpdatedUtc = @LastUpdatedUtc WHERE id = @Id;"),
                    new { original.NextResultKey, original.LastUpdatedUtc, original.Id });
            }
        }

        static async Task<IEnumerable<CursorRow>> ReadRowsAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.QueryAsync<CursorRow>(Sql(provider,
                @"SELECT ""id"" AS ""Id"", ""NextResultKey"", ""LastUpdatedUtc"" FROM gda.""DIGInvalidRecordsCursor"";",
                "SELECT id AS Id, NextResultKey, LastUpdatedUtc FROM [gda].[DIGInvalidRecordsCursor];"));
        }

        public static TheoryData<string, long> ProvidersAndKeys()
        {
            var data = new TheoryData<string, long>();
            foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
            {
                data.Add(provider, (long)int.MaxValue + 1);   // the first key past int.MaxValue
                data.Add(provider, 4294967296L);              // past uint.MaxValue
                data.Add(provider, long.MaxValue);            // the most DIG can send
            }
            return data;
        }

        public static TheoryData<string> Providers() => new() { "PostgreSQL", "SQLServer" };

        /// <summary>
        /// The column holds a key beyond the 32-bit range, written as a 64-bit parameter and read back unchanged.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(ProvidersAndKeys))]
        public async Task Column_StoresAKeyBeyondTheInt32Range(string provider, long key)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var restorer = await CursorRestorer.CaptureAsync(provider, connectionString);

            using (var connection = OpenConnection(provider, connectionString))
            {
                await connection.ExecuteAsync(new CommandDefinition(Sql(provider,
                    @"UPDATE gda.""DIGInvalidRecordsCursor"" SET ""NextResultKey"" = @Key WHERE ""id"" = 1;",
                    "UPDATE [gda].[DIGInvalidRecordsCursor] SET NextResultKey = @Key WHERE id = 1;"),
                    new { Key = key }, cancellationToken: TestContext.Current.CancellationToken));
            }

            var row = Assert.Single(await ReadRowsAsync(provider, connectionString));
            Assert.Equal(key, row.NextResultKey);
        }

        /// <summary>
        /// The write the service makes: the cursor entity is updated through <see cref="GenericEntityPersister{T}"/>, which
        /// copies the entity through a staging table that takes its column types from the cursor table (a bulk copy), and
        /// read back through <see cref="BaseRepository{T}"/>, as the service loads it. A key beyond the 32-bit range comes
        /// back unchanged.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(ProvidersAndKeys))]
        public async Task Persister_StoresAKeyBeyondTheInt32Range_AndTheRepositoryReadsItBack(string provider, long key)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            await using var restorer = await CursorRestorer.CaptureAsync(provider, connectionString);
            var context = CreateContext(provider, connectionString);
            var persister = new GenericEntityPersister<DbGdaDIGInvalidRecordsCursor>(new EntityPersistenceLogger());

            using (var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase))
            using (var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                var cursor = new DbGdaDIGInvalidRecordsCursor
                {
                    id = 1,
                    NextResultKey = key,
                    LastUpdatedUtc = DateTime.UtcNow,
                    DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update,
                };
                await persister.PersistEntitiesToDatabaseAsync(context, new List<DbGdaDIGInvalidRecordsCursor> { cursor }, cancellationTokenSource, MyGeotabAPIAdapter.Logging.LogLevel.Debug);
                await unitOfWork.CommitAsync();
            }

            using (var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase))
            using (var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                var repository = new BaseRepository<DbGdaDIGInvalidRecordsCursor>(context);
                var cursors = (await repository.GetAllAsync(cancellationTokenSource)).ToList();
                Assert.Equal(key, Assert.Single(cursors).NextResultKey);
            }

            // And as the database holds it, apart from the entity mapping.
            var row = Assert.Single(await ReadRowsAsync(provider, connectionString));
            Assert.Equal(key, row.NextResultKey);
        }

        /// <summary>
        /// The column is a 64-bit integer, not nullable, with a default of 0, on both install paths' schema; on SQL Server
        /// the default keeps its name, DF_DIGInvalidRecordsCursor_NextResultKey.
        /// </summary>
        [Theory(Timeout = 60000)]
        [MemberData(nameof(Providers))]
        public async Task Column_IsBigintNotNullWithDefaultZero(string provider)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            using var connection = OpenConnection(provider, connectionString);
            if (provider == "PostgreSQL")
            {
                var column = await connection.QuerySingleAsync<(string DataType, string IsNullable, string ColumnDefault)>(new CommandDefinition(
                    @"SELECT data_type, is_nullable, column_default FROM information_schema.columns
                      WHERE table_schema = 'gda' AND table_name = 'DIGInvalidRecordsCursor' AND column_name = 'NextResultKey';",
                    cancellationToken: TestContext.Current.CancellationToken));
                Assert.Equal("bigint", column.DataType);
                Assert.Equal("NO", column.IsNullable);
                Assert.Equal("0", column.ColumnDefault);
            }
            else
            {
                var column = await connection.QuerySingleAsync<(string TypeName, bool IsNullable, string DefaultName, string DefaultDefinition)>(new CommandDefinition(
                    @"SELECT t.name, c.is_nullable, dc.name, dc.definition
                      FROM sys.columns c
                      JOIN sys.types t ON t.user_type_id = c.user_type_id
                      LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
                      WHERE c.object_id = OBJECT_ID(N'gda.DIGInvalidRecordsCursor') AND c.name = N'NextResultKey';",
                    cancellationToken: TestContext.Current.CancellationToken));
                Assert.Equal("bigint", column.TypeName);
                Assert.False(column.IsNullable);
                Assert.Equal("DF_DIGInvalidRecordsCursor_NextResultKey", column.DefaultName);
                Assert.Equal("((0))", column.DefaultDefinition);
            }
        }
    }
}
