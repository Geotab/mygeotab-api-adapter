using Dapper;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using Npgsql;
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="DIGQueueByteColumnRangeDatabaseTests"/> one at a time, because they share one database.
    /// </summary>
    [CollectionDefinition(nameof(DIGQueueByteColumnRangeDatabaseTestCollection), DisableParallelization = true)]
    public class DIGQueueByteColumnRangeDatabaseTestCollection
    {
    }

    /// <summary>
    /// The Geotab DIG Adapter reads eight queue columns into <see cref="byte"/> properties: Q_BluetoothRecords.DataType,
    /// Q_DriverChangeRecords.KeyType, Q_J1708FaultRecords' MessageId, FailureModeIdentifier and OccurrenceCount, and
    /// Q_J1939FaultRecords' FailureModeIdentifier, OccurrenceCount and SourceAddress. The integrator's application writes
    /// these tables. A value outside 0-255 in one of them cannot be read into a byte, so the claim read of its batch fails,
    /// and the adapter stops. SQL Server holds the columns as tinyint, which refuses such a value at INSERT; these tests
    /// check that PostgreSQL, which holds them as smallint, refuses it too, and that both engines still accept, and the
    /// adapter still reads, the values at either end of the range.
    /// <para>
    /// Opt-in, because each test needs a database it may change: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch database holding the
    /// current gda schema. Without a connection string, a test is skipped. A test refuses to run if a service tracking
    /// row carries an AdapterVersion, which the adapter sets when it starts, so it has used the database, or if the queue
    /// table it uses holds any row it did not write. A test deletes the rows it wrote, from the queue table and its fail
    /// table, when it ends.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGQueueByteColumnRangeDatabaseTestCollection))]
    public class DIGQueueByteColumnRangeDatabaseTests
    {
        // As TelemetryDataService passes them to the claim procedures by default.
        const int BatchSize = 1000;
        const int StaleThresholdMinutes = 30;
        const int MaxClaimAttempts = 10;
        // Unspecified, so that PostgreSQL stores it as-is in a timestamp without time zone.
        static readonly DateTime RecordTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        /// <summary>
        /// A queue table with byte columns: its INSERT, with a parameter for every column it needs, and the values that make
        /// a valid row.
        /// </summary>
        sealed record QueueTable(string Name, string ClaimProcedure, string[] ByteColumns, string[] OtherColumns, Func<Dictionary<string, object>> OtherValues)
        {
            public string FailTable => Name + "Fail";

            public string InsertSql(string provider)
            {
                var columns = OtherColumns.Concat(ByteColumns).ToArray();
                var columnList = provider == "PostgreSQL"
                    ? string.Join(", ", columns.Select(column => $"\"{column}\""))
                    : string.Join(", ", columns.Select(column => $"[{column}]"));
                var parameterList = string.Join(", ", columns.Select(column => "@" + column));
                return provider == "PostgreSQL"
                    ? $"INSERT INTO gda.\"{Name}\" ({columnList}) VALUES ({parameterList});"
                    : $"INSERT INTO [gda].[{Name}] ({columnList}) VALUES ({parameterList});";
            }
        }

        static readonly QueueTable Bluetooth = new("Q_BluetoothRecords", "spClaimQBluetoothRecordsBatch",
            new[] { "DataType" },
            new[] { "ThirdPartyId", "DateTime", "Address", "Data" },
            () => new() { ["DateTime"] = RecordTime, ["Address"] = "00:11:22:33:44:55", ["Data"] = 1.5f });

        static readonly QueueTable DriverChange = new("Q_DriverChangeRecords", "spClaimQDriverChangeRecordsBatch",
            new[] { "KeyType" },
            new[] { "ThirdPartyId", "DateTime", "DriverId" },
            () => new() { ["DateTime"] = RecordTime, ["DriverId"] = new byte[] { 1, 2, 3, 4 } });

        static readonly QueueTable J1708Fault = new("Q_J1708FaultRecords", "spClaimQJ1708FaultRecordsBatch",
            new[] { "MessageId", "FailureModeIdentifier", "OccurrenceCount" },
            new[] { "ThirdPartyId", "DateTime", "FaultStateActive" },
            () => new() { ["DateTime"] = RecordTime, ["FaultStateActive"] = true });

        static readonly QueueTable J1939Fault = new("Q_J1939FaultRecords", "spClaimQJ1939FaultRecordsBatch",
            new[] { "FailureModeIdentifier", "OccurrenceCount", "SourceAddress" },
            new[] { "ThirdPartyId", "DateTime", "SuspectParameterNumber", "FaultStateActive" },
            () => new() { ["DateTime"] = RecordTime, ["SuspectParameterNumber"] = 520192, ["FaultStateActive"] = true });

        static readonly QueueTable[] Tables = { Bluetooth, DriverChange, J1708Fault, J1939Fault };

        static QueueTable Table(string name) => Tables.Single(table => table.Name == name);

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

        /// <summary>
        /// Refuses a database the adapter has used, or a queue table holding rows of others; deletes the rows this test wrote,
        /// from the queue table and its fail table, when disposed.
        /// </summary>
        sealed class TestRows : IAsyncDisposable
        {
            readonly string provider;
            readonly string connectionString;
            readonly QueueTable table;
            public string ThirdPartyId { get; } = "byterange-" + Guid.NewGuid().ToString("N")[..16];

            TestRows(string provider, string connectionString, QueueTable table)
            {
                this.provider = provider;
                this.connectionString = connectionString;
                this.table = table;
            }

            public static async Task<TestRows> StartAsync(string provider, string connectionString, QueueTable table)
            {
                using var connection = OpenConnection(provider, connectionString);
                var rowsWithAdapterVersion = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    @"SELECT COUNT(*) FROM gda.""OServiceTracking"" WHERE ""AdapterVersion"" IS NOT NULL;",
                    "SELECT COUNT(*) FROM [gda].[OServiceTracking] WHERE AdapterVersion IS NOT NULL;"));
                Assert.True(rowsWithAdapterVersion == 0, $"{rowsWithAdapterVersion} service tracking row(s) carry an AdapterVersion, so the adapter has used the database. Point the tests at a scratch database.");
                var queuedRows = await connection.ExecuteScalarAsync<long>(Sql(provider,
                    $@"SELECT COUNT(*) FROM gda.""{table.Name}"";",
                    $"SELECT COUNT(*) FROM [gda].[{table.Name}];"));
                Assert.True(queuedRows == 0, $"gda.{table.Name} holds {queuedRows} row(s), which a claim in this test would take. Point the tests at a scratch database with an empty queue.");
                return new TestRows(provider, connectionString, table);
            }

            public async ValueTask DisposeAsync()
            {
                using var connection = OpenConnection(provider, connectionString);
                foreach (var name in new[] { table.Name, table.FailTable })
                {
                    await connection.ExecuteAsync(Sql(provider,
                        $@"DELETE FROM gda.""{name}"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                        $"DELETE FROM [gda].[{name}] WHERE ThirdPartyId = @ThirdPartyId;"), new { ThirdPartyId });
                }
            }
        }

        /// <summary>
        /// Inserts a row, as the integrator's application would, with every byte column at <paramref name="byteValue"/>
        /// except <paramref name="column"/>, if given, at <paramref name="columnValue"/>. The values are sent as int, so
        /// that the database, not the client, decides whether they fit.
        /// </summary>
        static async Task InsertAsync(DbConnection connection, string provider, QueueTable table, string thirdPartyId, int byteValue, CancellationToken cancellationToken, string column = null, int columnValue = 0)
        {
            var parameters = new DynamicParameters();
            foreach (var (name, value) in table.OtherValues())
            {
                parameters.Add(name, value);
            }
            parameters.Add("ThirdPartyId", thirdPartyId);
            foreach (var byteColumn in table.ByteColumns)
            {
                parameters.Add(byteColumn, byteColumn == column ? columnValue : byteValue, System.Data.DbType.Int32);
            }
            await connection.ExecuteAsync(new CommandDefinition(table.InsertSql(provider), parameters, cancellationToken: cancellationToken));
        }

        /// <summary>
        /// Claims a batch as TelemetryDataService.GetBatchFromQueueAsync does: the same statement, through
        /// <see cref="BaseRepository{T}.QueryAsync"/> on a standalone connection.
        /// </summary>
        static async Task<List<T>> ClaimAsync<T>(string provider, string connectionString, QueueTable table) where T : class
        {
            var context = CreateContext(provider, connectionString);
            var repo = new BaseRepository<T>(context);
            var sql = Sql(provider,
                $@"SELECT * FROM gda.""{table.ClaimProcedure}""(@BatchSize::integer, @StaleThresholdMinutes::integer, @MaxClaimAttempts::integer);",
                $"EXEC [gda].[{table.ClaimProcedure}] @BatchSize = @BatchSize, @StaleThresholdMinutes = @StaleThresholdMinutes, @MaxClaimAttempts = @MaxClaimAttempts;");
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var records = await repo.QueryAsync(sql, new { BatchSize, StaleThresholdMinutes, MaxClaimAttempts }, cancellationTokenSource, true, context);
            return records.ToList();
        }

        public static TheoryData<string, string, string, int> OutOfRangeCases()
        {
            var data = new TheoryData<string, string, string, int>();
            foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
            {
                foreach (var table in Tables)
                {
                    foreach (var column in table.ByteColumns)
                    {
                        data.Add(provider, table.Name, column, 256);
                        data.Add(provider, table.Name, column, -1);
                    }
                }
            }
            return data;
        }

        public static TheoryData<string, string> TableCases()
        {
            var data = new TheoryData<string, string>();
            foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
            {
                foreach (var table in Tables)
                {
                    data.Add(provider, table.Name);
                }
            }
            return data;
        }

        [Theory(Timeout = 60000)]
        [MemberData(nameof(OutOfRangeCases))]
        public async Task OutOfRangeValue_IsRefusedAtInsert(string provider, string tableName, string column, int value)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            var table = Table(tableName);
            await using var rows = await TestRows.StartAsync(provider, connectionString, table);
            using var connection = OpenConnection(provider, connectionString);

            var exception = await Record.ExceptionAsync(() => InsertAsync(connection, provider, table, rows.ThirdPartyId, 1, TestContext.Current.CancellationToken, column, value));

            var stored = await connection.ExecuteScalarAsync<long>(Sql(provider,
                $@"SELECT COUNT(*) FROM gda.""{table.Name}"" WHERE ""ThirdPartyId"" = @ThirdPartyId;",
                $"SELECT COUNT(*) FROM [gda].[{table.Name}] WHERE ThirdPartyId = @ThirdPartyId;"), new { rows.ThirdPartyId });
            Assert.True(exception != null && stored == 0,
                $"{table.Name}.{column} = {value} was stored ({stored} row(s)); the adapter reads this column into a byte, so it cannot read the row, and its claim read stops the adapter.");
            if (provider == "PostgreSQL")
            {
                var postgresException = Assert.IsType<PostgresException>(exception);
                Assert.True(postgresException.SqlState == PostgresErrorCodes.CheckViolation && postgresException.ConstraintName == $"{table.Name}_{column}_check",
                    $"Expected a check violation of {table.Name}_{column}_check; got SQLSTATE {postgresException.SqlState}, constraint {postgresException.ConstraintName}: {postgresException.MessageText}");
            }
            else
            {
                // Arithmetic overflow converting the int parameter to tinyint.
                var sqlException = Assert.IsType<SqlException>(exception);
                Assert.True(sqlException.Number == 220, $"Expected error 220 (arithmetic overflow for tinyint); got {sqlException.Number}: {sqlException.Message}");
            }
        }

        [Theory(Timeout = 60000)]
        [MemberData(nameof(TableCases))]
        public async Task ValuesAtEitherEndOfTheRange_AreStoredAndClaimedIntact(string provider, string tableName)
        {
            var connectionString = DigConnectionStringOrSkip(provider);
            var table = Table(tableName);
            await using var rows = await TestRows.StartAsync(provider, connectionString, table);
            using (var connection = OpenConnection(provider, connectionString))
            {
                await InsertAsync(connection, provider, table, rows.ThirdPartyId, 0, TestContext.Current.CancellationToken);
                await InsertAsync(connection, provider, table, rows.ThirdPartyId, 255, TestContext.Current.CancellationToken);
            }

            List<byte[]> claimed = tableName switch
            {
                "Q_BluetoothRecords" => (await ClaimAsync<DbGdaQBluetoothRecord>(provider, connectionString, table)).Select(r => new[] { r.DataType }).ToList(),
                "Q_DriverChangeRecords" => (await ClaimAsync<DbGdaQDriverChangeRecord>(provider, connectionString, table)).Select(r => new[] { r.KeyType }).ToList(),
                "Q_J1708FaultRecords" => (await ClaimAsync<DbGdaQJ1708FaultRecord>(provider, connectionString, table)).Select(r => new[] { r.MessageId, r.FailureModeIdentifier, r.OccurrenceCount }).ToList(),
                "Q_J1939FaultRecords" => (await ClaimAsync<DbGdaQJ1939FaultRecord>(provider, connectionString, table)).Select(r => new[] { r.FailureModeIdentifier, r.OccurrenceCount, r.SourceAddress }).ToList(),
                _ => throw new ArgumentOutOfRangeException(nameof(tableName))
            };

            var found = string.Join("; ", claimed.Select(values => string.Join(",", values)));
            var expected = $"{string.Join(",", table.ByteColumns.Select(_ => "0"))}; {string.Join(",", table.ByteColumns.Select(_ => "255"))}";
            Assert.True(found == expected, $"Claimed from {table.Name} ({string.Join(",", table.ByteColumns)}): expected {expected}; found {found}.");
        }
    }
}
