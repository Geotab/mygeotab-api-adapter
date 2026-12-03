using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database.Models;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="LocationBatchProceduresDatabaseTests"/> one at a time, and no other tests alongside
    /// them, because each marks every unprocessed location row in the database processed inside its transaction.
    /// </summary>
    [CollectionDefinition(nameof(LocationBatchProceduresDatabaseTestCollection), DisableParallelization = true)]
    public class LocationBatchProceduresDatabaseTestCollection
    {
    }

    /// <summary>
    /// Runs spStatusData2WithLagLeadLongLatBatch and spFaultData2WithLagLeadLongLatBatch against real databases, as
    /// StatusDataLocationService2 and FaultDataLocationService2 call them, and checks that each engine returns, with each
    /// record, its device's first and last log record from the oldest unprocessed record of any device on
    /// (DeviceLogRecords2MinDateTime and DeviceLogRecords2MaxDateTime) as well as the batch's (LogRecords2MinDateTime and
    /// LogRecords2MaxDateTime). A record with no lag log record that is later than the batch's first log record but
    /// earlier than its own device's first log record in that range is then told apart by the services, which give it the
    /// reason TargetEntityDateTimeBelowMinDbLogRecord2DateTimeForDevice; without the device's first log record they can't,
    /// and give it LagLeadDbLogRecord2InfoNotFound instead.
    /// <para>
    /// Opt-in: the scratch adapter database (version 5.3.0.0 or later) that MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names; without one, a test is skipped. Each test runs on its
    /// own connection inside one transaction that is always rolled back, so it leaves no rows behind: in it, every other
    /// unprocessed StatusDataLocations2 and FaultDataLocations2 row is marked processed, so that the batch holds only the
    /// test's records, and the test's diagnostic, devices (ids 995000001 and 995000002), log records and status data or
    /// fault data records are written. The database's partitions must cover the last few days: on PostgreSQL, a test is skipped,
    /// naming the remedy, when they don't (<see cref="PartitionCoverage"/>).
    /// </para>
    /// </summary>
    [Collection(nameof(LocationBatchProceduresDatabaseTestCollection))]
    public class LocationBatchProceduresDatabaseTests
    {
        const int CommandTimeoutSeconds = 120;
        const string StatusData = "StatusData";
        const string FaultData = "FaultData";
        const long DeviceAId = 995000001;
        const long DeviceBId = 995000002;
        const long FirstLogRecordId = 995000000001;
        const long FirstEntityId = 995000000101;
        const string DiagnosticGeotabId = "aLocationBatchTestDiagnostic";
        // The shipped defaults of the services' MaxDaysPerBatch, MaxBatchSize and BufferMinutes settings.
        const int MaxDaysPerBatch = 2;
        const int MaxBatchSize = 100000;
        const int BufferMinutes = 1440;

        // The SQL that the services' BuildSpStatusData2WithLagLeadLongLatBatchSql and BuildSpFaultData2WithLagLeadLongLatBatchSql produce.
        const string StatusDataBatchSql_Postgres = @"SELECT * FROM public.""spStatusData2WithLagLeadLongLatBatch""(@MaxDaysPerBatch::integer, @MaxBatchSize::integer, @BufferMinutes::integer);";
        const string StatusDataBatchSql_SQLServer = "EXEC [dbo].[spStatusData2WithLagLeadLongLatBatch] @MaxDaysPerBatch = @MaxDaysPerBatch, @MaxBatchSize = @MaxBatchSize, @BufferMinutes = @BufferMinutes;";
        const string FaultDataBatchSql_Postgres = @"SELECT * FROM public.""spFaultData2WithLagLeadLongLatBatch""(@MaxDaysPerBatch::integer, @MaxBatchSize::integer, @BufferMinutes::integer);";
        const string FaultDataBatchSql_SQLServer = "EXEC [dbo].[spFaultData2WithLagLeadLongLatBatch] @MaxDaysPerBatch = @MaxDaysPerBatch, @MaxBatchSize = @MaxBatchSize, @BufferMinutes = @BufferMinutes;";

        /// <summary>
        /// The columns of a returned record that these tests check, from either entity's model.
        /// </summary>
        sealed record BatchRow(long DeviceId, DateTime EntityDateTime, DateTime? LagDateTime, DateTime? LeadDateTime, DateTime? LogRecords2MinDateTime, DateTime? LogRecords2MaxDateTime, DateTime? DeviceLogRecords2MinDateTime, DateTime? DeviceLogRecords2MaxDateTime, double? LagLatitude, double? LagLongitude, double? LeadLatitude, double? LeadLongitude);

        /// <summary>
        /// A connection to the scratch database with a transaction that is rolled back on disposal.
        /// </summary>
        sealed class Scratch : IAsyncDisposable
        {
            public DbConnection Connection { get; private init; }
            public DbTransaction Transaction { get; private init; }
            public bool IsPostgreSql { get; private init; }

            public static async Task<Scratch> OpenAsync(string provider)
            {
                var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip(provider);
                DbConnection connection = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                var scratch = new Scratch { Connection = connection, Transaction = transaction, IsPostgreSql = provider == "PostgreSQL" };
                try
                {
                    // The tests write rows three days back (their "day"), through the next day.
                    await PartitionCoverage.SkipUnlessPostgreSqlPartitionsCoverAsync(connection, transaction, DateTime.UtcNow.Date.AddDays(-3), DateTime.UtcNow.Date.AddDays(-1));
                }
                catch
                {
                    await scratch.DisposeAsync();
                    throw;
                }
                return scratch;
            }

            public Task<int> ExecuteAsync(string postgreSql, string sqlServer, object parameters = null) =>
                Connection.ExecuteAsync(IsPostgreSql ? postgreSql : sqlServer, parameters, Transaction, CommandTimeoutSeconds);

            public async Task<List<T>> QueryAsync<T>(string postgreSql, string sqlServer, object parameters = null) =>
                (await Connection.QueryAsync<T>(IsPostgreSql ? postgreSql : sqlServer, parameters, Transaction, CommandTimeoutSeconds)).ToList();

            public async ValueTask DisposeAsync()
            {
                await Transaction.RollbackAsync();
                await Transaction.DisposeAsync();
                await Connection.DisposeAsync();
            }
        }

        /// <summary>
        /// Writes the test's records, inside the transaction: device A has log records at 10:00, 10:10 and 10:20 and one
        /// record at 10:05; device B has log records at 12:00 and 12:10 and one record at 11:00 - after the batch's first log
        /// record, but before device B's first. Every other unprocessed location row is marked processed first. Dates are
        /// whole seconds, which SQL Server's datetime (the type Dapper sends a DateTime as) holds exactly.
        /// </summary>
        static async Task WriteTestRecordsAsync(Scratch scratch, string entity, Func<int, int, DateTime> at)
        {
            var stamp = at(9, 0);
            await scratch.ExecuteAsync(
                @"UPDATE public.""StatusDataLocations2"" SET ""LongLatProcessed"" = true WHERE ""LongLatProcessed"" = false;
                  UPDATE public.""FaultDataLocations2"" SET ""LongLatProcessed"" = true WHERE ""LongLatProcessed"" = false;",
                @"UPDATE dbo.StatusDataLocations2 SET LongLatProcessed = 1 WHERE LongLatProcessed = 0;
                  UPDATE dbo.FaultDataLocations2 SET LongLatProcessed = 1 WHERE LongLatProcessed = 0;");

            // StatusData2 and FaultData2 rows need a DiagnosticIds2 row, which needs a Diagnostics2 row; a fresh database has neither.
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""Diagnostics2"" (""GeotabId"", ""GeotabGUIDString"", ""HasShimId"", ""DiagnosticName"", ""DiagnosticSourceId"", ""DiagnosticSourceName"", ""DiagnosticUnitOfMeasureId"", ""DiagnosticUnitOfMeasureName"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@GeotabId, @GeotabId, false, 'Location batch test diagnostic', 'SourceTestId', 'Test', 'UnitOfMeasureNoneId', 'None', 1, @Stamp);
                  INSERT INTO public.""DiagnosticIds2"" (""GeotabGUIDString"", ""GeotabId"", ""HasShimId"", ""RecordLastChangedUtc"") VALUES (@GeotabId, @GeotabId, false, @Stamp);",
                @"INSERT INTO dbo.Diagnostics2 (GeotabId, GeotabGUIDString, HasShimId, DiagnosticName, DiagnosticSourceId, DiagnosticSourceName, DiagnosticUnitOfMeasureId, DiagnosticUnitOfMeasureName, EntityStatus, RecordLastChangedUtc) VALUES (@GeotabId, @GeotabId, 0, N'Location batch test diagnostic', N'SourceTestId', N'Test', N'UnitOfMeasureNoneId', N'None', 1, @Stamp);
                  INSERT INTO dbo.DiagnosticIds2 (GeotabGUIDString, GeotabId, HasShimId, RecordLastChangedUtc) VALUES (@GeotabId, @GeotabId, 0, @Stamp);",
                new { GeotabId = DiagnosticGeotabId, Stamp = stamp });
            var diagnosticId = (await scratch.QueryAsync<long>(
                @"SELECT id FROM public.""DiagnosticIds2"" WHERE ""GeotabId"" = @GeotabId;",
                "SELECT id FROM dbo.DiagnosticIds2 WHERE GeotabId = @GeotabId;", new { GeotabId = DiagnosticGeotabId })).Single();

            await scratch.ExecuteAsync(
                @"INSERT INTO public.""Devices2"" (id, ""GeotabId"", ""DeviceType"", ""Name"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@Id, @GeotabId, 'GO9', @Name, 1, @Stamp);",
                "INSERT INTO dbo.Devices2 (id, GeotabId, DeviceType, Name, EntityStatus, RecordLastChangedUtc) VALUES (@Id, @GeotabId, N'GO9', @Name, 1, @Stamp);",
                new[]
                {
                    new { Id = DeviceAId, GeotabId = "bLocationBatchA", Name = "Location batch test device A", Stamp = stamp },
                    new { Id = DeviceBId, GeotabId = "bLocationBatchB", Name = "Location batch test device B", Stamp = stamp }
                });

            var logRecords = new[] { (DeviceAId, at(10, 0)), (DeviceAId, at(10, 10)), (DeviceAId, at(10, 20)), (DeviceBId, at(12, 0)), (DeviceBId, at(12, 10)) }
                .Select((logRecord, index) => new { Id = FirstLogRecordId + index, GeotabId = $"lb{FirstLogRecordId + index}", DateTime = logRecord.Item2, DeviceId = logRecord.Item1, Latitude = 43.0 + index * 0.001, Longitude = -79.0 - index * 0.001 })
                .ToList();
            await WriteLogRecordsAsync(scratch, logRecords);

            var records = new[] { (DeviceAId, at(10, 5)), (DeviceBId, at(11, 0)) }
                .Select((record, index) => new { Id = FirstEntityId + index, GeotabId = $"eb{FirstEntityId + index}", DateTime = record.Item2, DeviceId = record.Item1, DiagnosticId = diagnosticId })
                .ToList();
            if (entity == StatusData)
            {
                await scratch.ExecuteAsync(
                    @"INSERT INTO public.""StatusData2"" (id, ""GeotabId"", ""Data"", ""DateTime"", ""DeviceId"", ""DiagnosticId"", ""RecordCreationTimeUtc"") VALUES (@Id, @GeotabId, 1, @DateTime, @DeviceId, @DiagnosticId, @DateTime);
                      INSERT INTO public.""StatusDataLocations2"" (id, ""DeviceId"", ""DateTime"", ""LongLatProcessed"", ""RecordLastChangedUtc"") VALUES (@Id, @DeviceId, @DateTime, false, @DateTime);",
                    @"INSERT INTO dbo.StatusData2 (id, GeotabId, Data, DateTime, DeviceId, DiagnosticId, RecordCreationTimeUtc) VALUES (@Id, @GeotabId, 1, @DateTime, @DeviceId, @DiagnosticId, @DateTime);
                      INSERT INTO dbo.StatusDataLocations2 (id, DeviceId, DateTime, LongLatProcessed, RecordLastChangedUtc) VALUES (@Id, @DeviceId, @DateTime, 0, @DateTime);",
                    records);
            }
            else
            {
                await scratch.ExecuteAsync(
                    @"INSERT INTO public.""FaultData2"" (id, ""GeotabId"", ""ControllerId"", ""Count"", ""DateTime"", ""DeviceId"", ""DiagnosticId"", ""FailureModeId"", ""RecordCreationTimeUtc"") VALUES (@Id, @GeotabId, 'ControllerNoneId', 1, @DateTime, @DeviceId, @DiagnosticId, 'NoFailureModeId', @DateTime);
                      INSERT INTO public.""FaultDataLocations2"" (id, ""DeviceId"", ""DateTime"", ""LongLatProcessed"", ""RecordLastChangedUtc"") VALUES (@Id, @DeviceId, @DateTime, false, @DateTime);",
                    @"INSERT INTO dbo.FaultData2 (id, GeotabId, ControllerId, Count, DateTime, DeviceId, DiagnosticId, FailureModeId, RecordCreationTimeUtc) VALUES (@Id, @GeotabId, N'ControllerNoneId', 1, @DateTime, @DeviceId, @DiagnosticId, N'NoFailureModeId', @DateTime);
                      INSERT INTO dbo.FaultDataLocations2 (id, DeviceId, DateTime, LongLatProcessed, RecordLastChangedUtc) VALUES (@Id, @DeviceId, @DateTime, 0, @DateTime);",
                    records);
            }
        }

        /// <summary>
        /// Writes log records (each with Id, GeotabId, DateTime, DeviceId, Latitude and Longitude), inside the transaction,
        /// with the EntityMetadata2 row (EntityType 1) LogRecordProcessor2 writes with each; PostgreSQL's function finds each
        /// record's lag and lead log records through them.
        /// </summary>
        static async Task WriteLogRecordsAsync<T>(Scratch scratch, IReadOnlyList<T> logRecords)
        {
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""LogRecords2"" (id, ""GeotabId"", ""DateTime"", ""DeviceId"", ""Latitude"", ""Longitude"", ""Speed"", ""RecordCreationTimeUtc"") VALUES (@Id, @GeotabId, @DateTime, @DeviceId, @Latitude, @Longitude, 50, @DateTime);",
                "INSERT INTO dbo.LogRecords2 (id, GeotabId, DateTime, DeviceId, Latitude, Longitude, Speed, RecordCreationTimeUtc) VALUES (@Id, @GeotabId, @DateTime, @DeviceId, @Latitude, @Longitude, 50, @DateTime);",
                logRecords);
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""EntityMetadata2"" (""DeviceId"", ""DateTime"", ""EntityType"", ""EntityId"", ""IsDeleted"", ""RecordCreationTimeUtc"") VALUES (@DeviceId, @DateTime, 1, @Id, false, @DateTime);",
                "INSERT INTO dbo.EntityMetadata2 (DeviceId, DateTime, EntityType, EntityId, IsDeleted, RecordCreationTimeUtc) VALUES (@DeviceId, @DateTime, 1, @Id, 0, @DateTime);",
                logRecords);
        }

        /// <summary>
        /// Calls the entity's batch procedure or function with the services' SQL and shipped defaults, inside the
        /// transaction, and maps its records into the services' model.
        /// </summary>
        static async Task<List<BatchRow>> RunBatchAsync(Scratch scratch, string entity)
        {
            var parameters = new { MaxDaysPerBatch, MaxBatchSize, BufferMinutes };
            if (entity == StatusData)
            {
                var statusDataRows = await scratch.QueryAsync<DbStatusData2WithLagLeadLongLat>(StatusDataBatchSql_Postgres, StatusDataBatchSql_SQLServer, parameters);
                return statusDataRows.Select(row => new BatchRow(row.DeviceId, row.StatusDataDateTime, row.LagDateTime, row.LeadDateTime, row.LogRecords2MinDateTime, row.LogRecords2MaxDateTime, row.DeviceLogRecords2MinDateTime, row.DeviceLogRecords2MaxDateTime, row.LagLatitude, row.LagLongitude, row.LeadLatitude, row.LeadLongitude)).ToList();
            }
            var faultDataRows = await scratch.QueryAsync<DbFaultData2WithLagLeadLongLat>(FaultDataBatchSql_Postgres, FaultDataBatchSql_SQLServer, parameters);
            return faultDataRows.Select(row => new BatchRow(row.DeviceId, row.FaultDataDateTime, row.LagDateTime, row.LeadDateTime, row.LogRecords2MinDateTime, row.LogRecords2MaxDateTime, row.DeviceLogRecords2MinDateTime, row.DeviceLogRecords2MaxDateTime, row.LagLatitude, row.LagLongitude, row.LeadLatitude, row.LeadLongitude)).ToList();
        }

        [Theory]
        [InlineData("PostgreSQL", StatusData)]
        [InlineData("PostgreSQL", FaultData)]
        [InlineData("SQLServer", StatusData)]
        [InlineData("SQLServer", FaultData)]
        public async Task TheBatch_ReturnsEachDevicesFirstAndLastLogRecord_SoARecordBeforeItsDevicesFirstLogRecordCanBeToldApart(string provider, string entity)
        {
            await using var scratch = await Scratch.OpenAsync(provider);
            // A few days back, in the partitions a recently built scratch database has; unspecified, as both engines store it.
            var day = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-3), DateTimeKind.Unspecified);
            DateTime At(int hour, int minute) => day.AddHours(hour).AddMinutes(minute);
            await WriteTestRecordsAsync(scratch, entity, At);

            var rows = await RunBatchAsync(scratch, entity);

            Assert.Equal(new[] { DeviceAId, DeviceBId }, rows.Select(row => row.DeviceId).OrderBy(id => id));
            var deviceA = rows.Single(row => row.DeviceId == DeviceAId);
            var deviceB = rows.Single(row => row.DeviceId == DeviceBId);

            // Device A's record has log records either side of it.
            Assert.Equal(At(10, 5), deviceA.EntityDateTime);
            Assert.Equal(At(10, 0), deviceA.LagDateTime);
            Assert.Equal(At(10, 10), deviceA.LeadDateTime);
            Assert.True(deviceA.DeviceLogRecords2MinDateTime.HasValue, $"{provider}'s {entity} batch returned no DeviceLogRecords2MinDateTime (null) for device A's record, so the location service can't tell a record before its device's first log record.");
            Assert.True(deviceA.DeviceLogRecords2MaxDateTime.HasValue, $"{provider}'s {entity} batch returned no DeviceLogRecords2MaxDateTime (null) for device A's record.");
            // Both engines look for each device's first and last log record from the oldest unprocessed record of any
            // device (device A's, at 10:05) on, so device A's first is 10:10, and so is the batch's.
            Assert.Equal(At(10, 10), deviceA.DeviceLogRecords2MinDateTime);
            Assert.Equal(At(10, 20), deviceA.DeviceLogRecords2MaxDateTime);

            // Device B's record is after the batch's first log record but before its own device's first, so it has no lag
            // log record, and the service's condition for TargetEntityDateTimeBelowMinDbLogRecord2DateTimeForDevice holds.
            // Its lead isn't checked: the engines differ (PostgreSQL returns the device's first log record after it, SQL
            // Server none), and without a lag the service doesn't interpolate either way.
            Assert.Equal(At(11, 0), deviceB.EntityDateTime);
            Assert.Null(deviceB.LagDateTime);
            Assert.Equal(At(10, 10), deviceB.LogRecords2MinDateTime);
            Assert.True(deviceB.DeviceLogRecords2MinDateTime.HasValue, $"{provider}'s {entity} batch returned no DeviceLogRecords2MinDateTime (null) for device B's record, so the location service can't tell that it is before its device's first log record.");
            Assert.True(deviceB.DeviceLogRecords2MaxDateTime.HasValue, $"{provider}'s {entity} batch returned no DeviceLogRecords2MaxDateTime (null) for device B's record.");
            Assert.Equal(At(12, 0), deviceB.DeviceLogRecords2MinDateTime);
            Assert.Equal(At(12, 10), deviceB.DeviceLogRecords2MaxDateTime);
            Assert.True(deviceB.EntityDateTime >= deviceB.LogRecords2MinDateTime && deviceB.EntityDateTime < deviceB.DeviceLogRecords2MinDateTime,
                $"Device B's record ({deviceB.EntityDateTime:yyyy-MM-dd HH:mm:ss}) should be at or after the batch's first log record ({deviceB.LogRecords2MinDateTime:yyyy-MM-dd HH:mm:ss}) and before its device's first ({deviceB.DeviceLogRecords2MinDateTime:yyyy-MM-dd HH:mm:ss}).");
        }

        /// <summary>
        /// Two log records of one device at one DateTime, with different ids, as both engines store them: two at device A's
        /// record's own DateTime (10:05), and a second one at its next log record's (10:10). The batch still returns exactly
        /// one row for each record, and device A's takes its lag from one of the two at 10:05 and its lead from one of the two
        /// at 10:10.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL", StatusData)]
        [InlineData("PostgreSQL", FaultData)]
        [InlineData("SQLServer", StatusData)]
        [InlineData("SQLServer", FaultData)]
        public async Task TheBatch_WithTwoLogRecordsOfADeviceAtOneDateTime_ReturnsOneRowForEachRecord_LocatedByOneOfThem(string provider, string entity)
        {
            await using var scratch = await Scratch.OpenAsync(provider);
            // A few days back, in the partitions a recently built scratch database has; unspecified, as both engines store it.
            var day = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-3), DateTimeKind.Unspecified);
            DateTime At(int hour, int minute) => day.AddHours(hour).AddMinutes(minute);
            await WriteTestRecordsAsync(scratch, entity, At);
            // Ids after WriteTestRecordsAsync's five; positions unlike theirs. Device A's existing log record at 10:10 is its
            // second (index 1).
            var sameDateTime = new[] { (DeviceAId, At(10, 5), 44.0, -80.0), (DeviceAId, At(10, 5), 44.1, -80.1), (DeviceAId, At(10, 10), 44.2, -80.2) }
                .Select((logRecord, index) => new { Id = FirstLogRecordId + 10 + index, GeotabId = $"lb{FirstLogRecordId + 10 + index}", DateTime = logRecord.Item2, DeviceId = logRecord.Item1, Latitude = logRecord.Item3, Longitude = logRecord.Item4 })
                .ToList();
            await WriteLogRecordsAsync(scratch, sameDateTime);

            var rows = await RunBatchAsync(scratch, entity);

            Assert.Equal(new[] { DeviceAId, DeviceBId }, rows.Select(row => row.DeviceId).OrderBy(id => id));
            var deviceA = rows.Single(row => row.DeviceId == DeviceAId);
            Assert.Equal(At(10, 5), deviceA.EntityDateTime);
            Assert.Equal(At(10, 5), deviceA.LagDateTime);
            Assert.Contains((deviceA.LagLatitude, deviceA.LagLongitude), new (double?, double?)[] { (44.0, -80.0), (44.1, -80.1) });
            Assert.Equal(At(10, 10), deviceA.LeadDateTime);
            Assert.Contains((deviceA.LeadLatitude, deviceA.LeadLongitude), new (double?, double?)[] { (43.0 + 1 * 0.001, -79.0 - 1 * 0.001), (44.2, -80.2) });
        }
    }
}
