using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Services;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using BinaryData = Geotab.Checkmate.ObjectModel.BinaryData;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A feed record that MyGeotab sends again after it was stored, on a scratch adapter database, opt-in per engine: the
    /// adapter's own services (<see cref="AdapterServiceHost"/>), with the real persisters, the real stored record reader and
    /// the batch manifest switched on. The write of the batch that brings the record again fails on the engine's own
    /// duplicate key (on SQL Server, after the transaction retry policy's retries of a primary key violation); the
    /// processor skips the records already stored and writes the rest of the batch, with its manifest entry and feed
    /// version. Log records that differ from a stored one, or from each other, only in id are not a duplicate key on
    /// either engine: they are all stored.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class StoredFeedRecordDatabaseTests
    {
        // The test's device, diagnostic and records, under ids no other test uses.
        const long DeviceId = 0x41580A;
        const long OtherDeviceId = 0x41580F;
        const long FaultDataX = 0x41580B0001;
        const long FaultDataY = 0x41580B0002;
        const long StatusDataX = 0x41580C0001;
        const long StatusDataY = 0x41580C0002;
        const long FirstLogRecordId = 0x41580D000000;
        static readonly Guid DiagnosticGuid = new("41580d1a-0000-4000-8000-000000000001");
        static readonly Guid UnitOfMeasureGuid = new("41580d1a-0000-4000-8000-0000000000a1");
        static readonly Guid RecordX = new("41580e1a-0000-4000-8000-000000000001");
        static readonly Guid RecordY = new("41580e1a-0000-4000-8000-000000000002");

        const string DeviceName = "stored feed record 41580 device";
        const string OtherDeviceName = "stored feed record 41580 other device";
        const string DiagnosticName = "stored feed record 41580 diagnostic";
        const string MachineName = "stored-feed-record-host";

        static readonly DateTime T1 = ReadPlanScenario.At(3, 0);

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string Quote(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);

        static string TableName(string provider, string name) => AdapterTablesDatabaseSupport.TableName(provider, name);

        static string GcapTableName(string provider, string name) => provider == "SQLServer" ? $"[gcap].[{name}]" : $"gcap.\"{name}\"";

        /// <summary>
        /// A FaultData record sent again, changed, after it was stored: skipped, its stored row, location row and metadata
        /// row kept as they are; the other record of its batch is written, and the batch's feed version saved.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task FaultDataProcessor2_ARecordSentAgainAfterItWasStored_IsSkipped(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:FaultData:EnableFaultDataFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAndDiagnosticAsync(adapter);
                adapter.Feeder<FaultData>().Enqueue([FaultDataOf(FaultDataX, T1)], 1);
                await adapter.Service<FaultDataProcessor2>().StepAsync();
                var changed = FaultDataOf(FaultDataX, T1);
                changed.DismissDateTime = T1.AddHours(1);
                adapter.Feeder<FaultData>().Enqueue([changed, FaultDataOf(FaultDataY, T1.AddMinutes(1))], 2);
                await adapter.Service<FaultDataProcessor2>().StepAsync();

                Assert.Equal(new[] { FaultDataX, FaultDataY }, await ReadIdsAsync(admin, provider, "FaultData2"));
                Assert.Equal(0, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {TableName(provider, "FaultData2")} WHERE {Quote(provider, "DismissDateTime")} IS NOT NULL AND {Quote(provider, "DeviceId")} = @Device;", new { Device = DeviceId }, cancellationToken: Token)));
                Assert.Equal(new[] { FaultDataX, FaultDataY }, await ReadIdsAsync(admin, provider, "FaultDataLocations2"));
                Assert.Equal(new[] { FaultDataX, FaultDataY }, await ReadIdsAsync(admin, provider, "EntityMetadata2", "EntityId"));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "FaultDataProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 1) }, await ReadManifestEntriesAsync(admin, provider, "FaultData2", lastManifestId));
            });
        }

        /// <summary>
        /// A StatusData record sent again, changed, after it was stored: skipped, as for FaultData.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task StatusDataProcessor2_ARecordSentAgainAfterItWasStored_IsSkipped(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:StatusData:EnableStatusDataFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAndDiagnosticAsync(adapter);
                adapter.Feeder<StatusData>().Enqueue([StatusDataOf(StatusDataX, T1, 1)], 1);
                await adapter.Service<StatusDataProcessor2>().StepAsync();
                adapter.Feeder<StatusData>().Enqueue([StatusDataOf(StatusDataX, T1, 2), StatusDataOf(StatusDataY, T1.AddMinutes(1), 3)], 2);
                await adapter.Service<StatusDataProcessor2>().StepAsync();

                Assert.Equal(new[] { StatusDataX, StatusDataY }, await ReadIdsAsync(admin, provider, "StatusData2"));
                Assert.Equal(1d, await admin.ExecuteScalarAsync<double>(new CommandDefinition($"SELECT {Quote(provider, "Data")} FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = StatusDataX }, cancellationToken: Token)));
                Assert.Equal(new[] { StatusDataX, StatusDataY }, await ReadIdsAsync(admin, provider, "StatusDataLocations2"));
                Assert.Equal(new[] { StatusDataX, StatusDataY }, await ReadIdsAsync(admin, provider, "EntityMetadata2", "EntityId"));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "StatusDataProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 1) }, await ReadManifestEntriesAsync(admin, provider, "StatusData2", lastManifestId));
            });
        }

        /// <summary>
        /// A whole batch sent again (the state that a write committed although it was reported as failed leaves for the
        /// retry): nothing is written, and the batch's feed version is saved, without a manifest entry. The lookup reads the
        /// 2,500 records in three commands.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecordProcessor2_AWholeBatchSentAgain_WritesNothing_AndSavesTheFeedVersion(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:LogRecord:EnableLogRecordFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                adapter.Feeder<LogRecord>().Enqueue(LogRecordsOf(0, 2500), 1);
                await adapter.Service<LogRecordProcessor2>().StepAsync();
                adapter.Feeder<LogRecord>().Enqueue(LogRecordsOf(0, 2500), 2);
                await adapter.Service<LogRecordProcessor2>().StepAsync();

                Assert.Equal(2500, await CountAsync(admin, provider, "LogRecords2"));
                Assert.Equal(2500, await CountAsync(admin, provider, "EntityMetadata2"));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "LogRecordProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 2500) }, await ReadManifestEntriesAsync(admin, provider, "LogRecords2", lastManifestId));
            });
        }

        /// <summary>
        /// A batch whose first 1,200 records are stored and whose other 1,300 are new: the 1,300 are written, with a manifest
        /// entry for them alone. The lookup's three commands find stored records in two of them.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecordProcessor2_ABatchHalfStored_WritesTheOtherHalf(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:LogRecord:EnableLogRecordFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                adapter.Feeder<LogRecord>().Enqueue(LogRecordsOf(0, 1200), 1);
                await adapter.Service<LogRecordProcessor2>().StepAsync();
                adapter.Feeder<LogRecord>().Enqueue(LogRecordsOf(0, 2500), 2);
                await adapter.Service<LogRecordProcessor2>().StepAsync();

                Assert.Equal(2500, await CountAsync(admin, provider, "LogRecords2"));
                Assert.Equal(2500, await CountAsync(admin, provider, "EntityMetadata2"));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "LogRecordProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1200), (2, 1300) }, await ReadManifestEntriesAsync(admin, provider, "LogRecords2", lastManifestId));
            });
        }

        /// <summary>
        /// The engine's own duplicate key error, from the persister's bulk insert in a unit of work, is a duplicate key to
        /// <see cref="DuplicateKeyExceptionHelper"/>: PostgreSQL's 23505, SQL Server's 2627 (the primary key) and, for the
        /// same id at another DateTime, 2601 (the unique index on id).
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DuplicateKeyExceptionHelper_RecognisesTheEnginesOwnDuplicateKeyError(string provider)
        {
            await RunAsync(provider, null, async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                var persister = new GenericEntityPersister<DbLogRecord2>(new EntityPersistenceLogger());
                using (var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    using var cancellationTokenSource = new CancellationTokenSource();
                    await persister.PersistEntitiesToDatabaseAsync(context, [LogRowOf(FirstLogRecordId, T1)], cancellationTokenSource, Logging.LogLevel.Info);
                    await unitOfWork.CommitAsync();
                }

                var duplicate = await CaptureFailedWriteAsync(context, persister, LogRowOf(FirstLogRecordId, T1));
                if (provider == "PostgreSQL")
                {
                    var postgresException = UnitOfWork.ExceptionAndNestedExceptions(duplicate).OfType<PostgresException>().FirstOrDefault();
                    Assert.True(postgresException != null, $"Not a PostgresException: {duplicate}");
                    Assert.Equal(PostgresErrorCodes.UniqueViolation, postgresException.SqlState);
                }
                else
                {
                    var sqlException = UnitOfWork.ExceptionAndNestedExceptions(duplicate).OfType<SqlException>().FirstOrDefault();
                    Assert.True(sqlException != null, $"Not a SqlException: {duplicate}");
                    Assert.Equal(2627, sqlException.Number);
                }
                Assert.True(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(duplicate), $"Not classified as a duplicate key: {duplicate}");

                if (provider == "SQLServer")
                {
                    var otherDateTime = await CaptureFailedWriteAsync(context, persister, LogRowOf(FirstLogRecordId, T1.AddMinutes(1)));
                    var sqlException = UnitOfWork.ExceptionAndNestedExceptions(otherDateTime).OfType<SqlException>().FirstOrDefault();
                    Assert.True(sqlException != null, $"Not a SqlException: {otherDateTime}");
                    Assert.Equal(2601, sqlException.Number);
                    Assert.True(DuplicateKeyExceptionHelper.IsDuplicateKeyViolationException(otherDateTime), $"Not classified as a duplicate key: {otherDateTime}");
                }
            });
        }

        /// <summary>
        /// On SQL Server, a FaultData record sent again with another DateTime fails on the unique index on id (2601), which
        /// the transaction retry policy doesn't retry: it is skipped, keeping the row first stored.
        /// </summary>
        [Theory]
        [InlineData("SQLServer")]
        public async Task FaultDataProcessor2_ARecordSentAgainWithAnotherDateTime_IsSkipped_OnSqlServer(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:FaultData:EnableFaultDataFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAndDiagnosticAsync(adapter);
                adapter.Feeder<FaultData>().Enqueue([FaultDataOf(FaultDataX, T1)], 1);
                await adapter.Service<FaultDataProcessor2>().StepAsync();
                adapter.Feeder<FaultData>().Enqueue([FaultDataOf(FaultDataX, T1.AddMinutes(5)), FaultDataOf(FaultDataY, T1.AddMinutes(1))], 2);
                await adapter.Service<FaultDataProcessor2>().StepAsync();

                Assert.Equal(new[] { FaultDataX, FaultDataY }, await ReadIdsAsync(admin, provider, "FaultData2"));
                Assert.Equal(T1, await admin.ExecuteScalarAsync<DateTime>(new CommandDefinition($"SELECT {Quote(provider, "DateTime")} FROM {TableName(provider, "FaultData2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = FaultDataX }, cancellationToken: Token)));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 1) }, await ReadManifestEntriesAsync(admin, provider, "FaultData2", lastManifestId));
            });
        }

        /// <summary>
        /// An Audit record sent again after it was stored: skipped; the other record of its batch is written. AuditLogs2
        /// has no index on id alone, so the lookup reads by id within the records' DateTime range on both engines.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AuditLogProcessor2_ARecordSentAgainAfterItWasStored_IsSkipped(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:AuditLog:EnableAuditLogFeed", async (adapter, admin, lastManifestId) =>
            {
                adapter.Feeder<Audit>().Enqueue([AuditOf(RecordX, T1, "first")], 1);
                await adapter.Service<AuditLogProcessor2>().StepAsync();
                adapter.Feeder<Audit>().Enqueue([AuditOf(RecordX, T1, "changed"), AuditOf(RecordY, T1.AddMinutes(1), "second")], 2);
                await adapter.Service<AuditLogProcessor2>().StepAsync();

                Assert.Equal(new[] { "first", "second" }, await ReadAuditCommentsAsync(admin, provider));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "AuditLogProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 1) }, await ReadManifestEntriesAsync(admin, provider, "AuditLogs2", lastManifestId));
            });
        }

        /// <summary>
        /// A BinaryData record sent again after it was stored: skipped; the other record of its batch is written. BinaryData2
        /// has no index on id alone, so the lookup reads by id within the records' DateTime range on both engines.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task BinaryDataProcessor2_ARecordSentAgainAfterItWasStored_IsSkipped(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:BinaryData:EnableBinaryDataFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                adapter.Feeder<BinaryData>().Enqueue([BinaryDataOf(RecordX, T1, 0x01)], 1);
                await adapter.Service<BinaryDataProcessor2>().StepAsync();
                adapter.Feeder<BinaryData>().Enqueue([BinaryDataOf(RecordX, T1, 0x02), BinaryDataOf(RecordY, T1.AddMinutes(1), 0x03)], 2);
                await adapter.Service<BinaryDataProcessor2>().StepAsync();

                Assert.Equal(new[] { RecordX, RecordY }, (await admin.QueryAsync<Guid>(new CommandDefinition($"SELECT {Quote(provider, "id")} FROM {TableName(provider, "BinaryData2")} WHERE {Quote(provider, "DeviceId")} = @Device ORDER BY {Quote(provider, "DateTime")};", new { Device = DeviceId }, cancellationToken: Token))).ToArray());
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "BinaryDataProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 1) }, await ReadManifestEntriesAsync(admin, provider, "BinaryData2", lastManifestId));
            });
        }

        /// <summary>
        /// LogRecords with a stored record's device and DateTime but other ids: neither engine's index on (DeviceId, DateTime)
        /// is unique, so every record is stored, the stored one keeps its values, and the batch has its manifest entry and
        /// feed version. The DateTime has sub-second ticks; beside the record at the stored one's device and DateTime, the
        /// batch holds a near miss on each: the same device a tick later, and another device at the same DateTime.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecordProcessor2_ARecordWithAStoredRecordsDeviceAndDateTimeButAnotherId_AndItsNearMisses_AreAllStored(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:LogRecord:EnableLogRecordFeed", async (adapter, admin, lastManifestId) =>
            {
                var at = T1.AddTicks(1234567);
                await StepInDeviceAsync(adapter, OtherDeviceOf());
                adapter.Feeder<LogRecord>().Enqueue([LogRecordOf(FirstLogRecordId, at, 50)], 1);
                await adapter.Service<LogRecordProcessor2>().StepAsync();
                adapter.Feeder<LogRecord>().Enqueue([LogRecordOf(FirstLogRecordId + 1, at, 60), LogRecordOf(FirstLogRecordId + 2, at.AddTicks(1), 70), LogRecordOf(FirstLogRecordId + 3, at, 80, OtherDeviceOf())], 2);
                await adapter.Service<LogRecordProcessor2>().StepAsync();

                Assert.Equal(new[] { FirstLogRecordId, FirstLogRecordId + 1, FirstLogRecordId + 2 }, await ReadIdsAsync(admin, provider, "LogRecords2"));
                Assert.Equal(new[] { FirstLogRecordId, FirstLogRecordId + 1, FirstLogRecordId + 2 }, await ReadIdsAsync(admin, provider, "EntityMetadata2", "EntityId"));
                Assert.Equal(new[] { FirstLogRecordId + 3 }, await ReadIdsAsync(admin, provider, "LogRecords2", device: OtherDeviceId));
                Assert.Equal(new[] { FirstLogRecordId + 3 }, await ReadIdsAsync(admin, provider, "EntityMetadata2", "EntityId", OtherDeviceId));
                Assert.Equal(50d, await admin.ExecuteScalarAsync<double>(new CommandDefinition($"SELECT {Quote(provider, "Speed")} FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = FirstLogRecordId }, cancellationToken: Token)));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "LogRecordProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 1), (2, 3) }, await ReadManifestEntriesAsync(admin, provider, "LogRecords2", lastManifestId));
            });
        }

        /// <summary>
        /// Two LogRecords of one batch with the same device and DateTime but different ids, nothing stored: both are stored,
        /// with the rest of the batch.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecordProcessor2_TwoRecordsOfABatchWithTheSameDeviceAndDateTime_AreBothStored(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:LogRecord:EnableLogRecordFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                adapter.Feeder<LogRecord>().Enqueue([LogRecordOf(FirstLogRecordId + 1, T1, 50), LogRecordOf(FirstLogRecordId, T1, 60), LogRecordOf(FirstLogRecordId + 2, T1.AddSeconds(1), 70)], 1);
                await adapter.Service<LogRecordProcessor2>().StepAsync();

                var expected = new[] { FirstLogRecordId, FirstLogRecordId + 1, FirstLogRecordId + 2 };
                Assert.Equal(expected, await ReadIdsAsync(admin, provider, "LogRecords2"));
                Assert.Equal(expected, await ReadIdsAsync(admin, provider, "EntityMetadata2", "EntityId"));
                Assert.Equal(1, await ReadSavedFeedVersionAsync(admin, provider, "LogRecordProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 3) }, await ReadManifestEntriesAsync(admin, provider, "LogRecords2", lastManifestId));
            });
        }

        /// <summary>
        /// A batch of 2,500 LogRecords with new ids at the devices and DateTimes of 2,500 stored ones, and one more record:
        /// all of them are stored.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LogRecordProcessor2_ABatchAtTheDevicesAndDateTimesOfStoredRecords_WithOtherIds_IsAllStored(string provider)
        {
            await RunAsync(provider, "AppSettings:Feeds:LogRecord:EnableLogRecordFeed", async (adapter, admin, lastManifestId) =>
            {
                await StepInDeviceAsync(adapter);
                adapter.Feeder<LogRecord>().Enqueue(LogRecordsOf(0, 2500), 1);
                await adapter.Service<LogRecordProcessor2>().StepAsync();
                var batch = Enumerable.Range(0, 2500).Select(index => LogRecordOf(FirstLogRecordId + 10000 + index, T1.AddSeconds(index), 60)).ToList();
                batch.Add(LogRecordOf(FirstLogRecordId + 20000, T1.AddSeconds(3000), 70));
                adapter.Feeder<LogRecord>().Enqueue(batch, 2);
                await adapter.Service<LogRecordProcessor2>().StepAsync();

                Assert.Equal(5001, await CountAsync(admin, provider, "LogRecords2"));
                Assert.Equal(5001, await CountAsync(admin, provider, "EntityMetadata2"));
                Assert.Equal(2, await ReadSavedFeedVersionAsync(admin, provider, "LogRecordProcessor2"));
                Assert.Equal(new (long?, int)[] { (1, 2500), (2, 2501) }, await ReadManifestEntriesAsync(admin, provider, "LogRecords2", lastManifestId));
            });
        }

        /// <summary>
        /// Runs <paramref name="body"/> with the adapter's services started on the opt-in database, the batch manifest
        /// switched on and the feed <paramref name="feedSetting"/> names enabled, giving it the last manifest id before it.
        /// Before and after it, deletes the test's rows; after it, deletes the gcap rows the services wrote and puts the
        /// tracking rows back.
        /// </summary>
        static async Task RunAsync(string provider, string feedSetting, Func<AdapterServiceHost, DbConnection, long, Task> body)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true",
            };
            if (feedSetting != null)
            {
                settings[feedSetting] = "true";
            }

            await DeleteTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var lastManifestId = await LastIdAsync(admin, provider, "BatchManifest");
            var lastWriterGapId = await LastIdAsync(admin, provider, "WriterGap");
            try
            {
                await using var adapter = AdapterServiceHost.Create(connectionInfo, settings, MachineName);
                await adapter.StartAdapterAsync();
                await body(adapter, admin, lastManifestId);
            }
            finally
            {
                // Each step runs even if one before it fails.
                try
                {
                    await DeleteTestRowsAsync(admin, provider);
                }
                finally
                {
                    try
                    {
                        string Q(string name) => Quote(provider, name);
                        var text = $"DELETE FROM {GcapTableName(provider, "BatchManifest")} WHERE {Q("id")} > @LastManifestId; DELETE FROM {GcapTableName(provider, "WriterGap")} WHERE {Q("id")} > @LastWriterGapId; DELETE FROM {GcapTableName(provider, "WriterStatus")} WHERE {Q("MachineName")} = @Machine;";
                        await admin.ExecuteAsync(new CommandDefinition(text, new { LastManifestId = lastManifestId, LastWriterGapId = lastWriterGapId, Machine = MachineName }, cancellationToken: CancellationToken.None));
                    }
                    finally
                    {
                        await AdapterTablesDatabaseSupport.RestoreRowsAsync(admin, provider, "OServiceTracking2", tracking);
                    }
                }
            }
        }

        static async Task StepInDeviceAsync(AdapterServiceHost adapter, params Device[] otherDevices)
        {
            adapter.Cacher<Device>().Stage([DeviceOf(), .. otherDevices]);
            await adapter.Service<DeviceProcessor2>().StepAsync();
        }

        static async Task StepInDeviceAndDiagnosticAsync(AdapterServiceHost adapter)
        {
            await StepInDeviceAsync(adapter);
            adapter.Cacher<Diagnostic>().Stage([DiagnosticOf()]);
            await adapter.Service<DiagnosticProcessor2>().StepAsync();
        }

        /// <summary>The test's own failed write: a unit of work whose write throws, rolled back; returns the exception.</summary>
        static async Task<Exception> CaptureFailedWriteAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, GenericEntityPersister<DbLogRecord2> persister, DbLogRecord2 row)
        {
            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            using var cancellationTokenSource = new CancellationTokenSource();
            try
            {
                await persister.PersistEntitiesToDatabaseAsync(context, [row], cancellationTokenSource, Logging.LogLevel.Info);
            }
            catch (Exception exception)
            {
                await unitOfWork.RollBackAsync();
                return exception;
            }
            await unitOfWork.RollBackAsync();
            throw new InvalidOperationException($"The write of the LogRecord with id {row.id} at {row.DateTime:O} did not fail.");
        }

        /// <summary>A Geotab device with the test's id, or with the given one.</summary>
        static Device DeviceOf(long id = DeviceId, string serialNumber = "G94158000001", string name = DeviceName)
        {
            var device = Device.FromSerialNumber(serialNumber);
            device.Id = Id.Create(id);
            device.Name = name;
            device.ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
            device.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            device.Groups = [];
            return device;
        }

        /// <summary>The test's second Geotab device.</summary>
        static Device OtherDeviceOf() => DeviceOf(OtherDeviceId, "G94158000002", OtherDeviceName);

        /// <summary>The test's Geotab diagnostic.</summary>
        static Diagnostic DiagnosticOf() => new DataDiagnostic
        {
            Id = Id.Create(DiagnosticGuid),
            Name = DiagnosticName,
            Code = 41580,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(UnitOfMeasureGuid), "stored feed record 41580 unit"),
            Controller = NoController.Value,
        };

        static FaultData FaultDataOf(long id, DateTime dateTime) => new()
        {
            Id = Id.Create(id),
            Device = DeviceOf(),
            Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) },
            DateTime = dateTime,
            FaultState = FaultState.Active,
            Count = 1,
            AmberWarningLamp = false,
            MalfunctionLamp = false,
            ProtectWarningLamp = false,
            RedStopLamp = false,
        };

        static StatusData StatusDataOf(long id, DateTime dateTime, double data) => new()
        {
            Id = Id.Create(id),
            Device = DeviceOf(),
            Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) },
            DateTime = dateTime,
            Data = data,
        };

        // Records from the index'th on, one a second.
        static List<LogRecord> LogRecordsOf(int first, int count) => Enumerable.Range(first, count)
            .Select(index => new LogRecord { Id = Id.Create(FirstLogRecordId + index), Device = DeviceOf(), DateTime = T1.AddSeconds(index), Latitude = 43.6, Longitude = -79.4, Speed = 50 })
            .ToList();

        static LogRecord LogRecordOf(long id, DateTime dateTime, float speed, Device device = null) => new() { Id = Id.Create(id), Device = device ?? DeviceOf(), DateTime = dateTime, Latitude = 43.6, Longitude = -79.4, Speed = speed };

        static DbLogRecord2 LogRowOf(long id, DateTime dateTime) => new()
        {
            id = id,
            GeotabId = Id.Create(id).ToString(),
            DateTime = dateTime,
            DeviceId = DeviceId,
            Latitude = 43.6,
            Longitude = -79.4,
            Speed = 50,
            DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Insert,
            RecordCreationTimeUtc = DateTime.UtcNow,
        };

        static Audit AuditOf(Guid id, DateTime dateTime, string comment) => new()
        {
            Id = Id.Create(id),
            Name = "stored feed record 41580",
            Comment = comment,
            UserName = "stored-feed-record@example.com",
            DateTime = dateTime,
        };

        static BinaryData BinaryDataOf(Guid id, DateTime dateTime, byte data) => new(Id.Create(id), [data], BinaryDataType.ThirdPartyData, DeviceOf(), dateTime, NoController.Value);

        static async Task<long[]> ReadIdsAsync(DbConnection admin, string provider, string table, string idColumn = "id", long device = DeviceId) => (await admin.QueryAsync<long>(new CommandDefinition(
            $"SELECT {Quote(provider, idColumn)} FROM {TableName(provider, table)} WHERE {Quote(provider, "DeviceId")} = @Device ORDER BY {Quote(provider, idColumn)};", new { Device = device }, cancellationToken: Token))).ToArray();

        static Task<long> CountAsync(DbConnection admin, string provider, string table) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {TableName(provider, table)} WHERE {Quote(provider, "DeviceId")} = @Device;", new { Device = DeviceId }, cancellationToken: Token));

        static async Task<string[]> ReadAuditCommentsAsync(DbConnection admin, string provider) => (await admin.QueryAsync<string>(new CommandDefinition(
            provider == "PostgreSQL"
                ? $"SELECT \"Comment\" FROM {TableName(provider, "AuditLogs2")} WHERE \"id\" = ANY(@Ids) ORDER BY \"DateTime\";"
                : $"SELECT [Comment] FROM {TableName(provider, "AuditLogs2")} WHERE [id] IN @Ids ORDER BY [DateTime];",
            new { Ids = new[] { RecordX, RecordY } }, cancellationToken: Token))).ToArray();

        static Task<long> ReadSavedFeedVersionAsync(DbConnection admin, string provider, string serviceId) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT {Quote(provider, "LastProcessedFeedVersion")} FROM {TableName(provider, "OServiceTracking2")} WHERE {Quote(provider, "ServiceId")} = @ServiceId;", new { ServiceId = serviceId }, cancellationToken: Token));

        static Task<long> LastIdAsync(DbConnection admin, string provider, string gcapTable) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COALESCE(MAX({Quote(provider, "id")}), 0) FROM {GcapTableName(provider, gcapTable)};", cancellationToken: Token));

        // The table's manifest entries written since the test began, oldest first: each one's feed version and
        // row count.
        static async Task<List<(long? FeedVersion, int RecordCount)>> ReadManifestEntriesAsync(DbConnection admin, string provider, string table, long lastManifestId)
        {
            string Q(string name) => Quote(provider, name);
            return (await admin.QueryAsync<(long? FeedVersion, int RecordCount)>(new CommandDefinition(
                $"SELECT {Q("FeedVersion")}, {Q("RecordCount")} FROM {GcapTableName(provider, "BatchManifest")} WHERE {Q("TableName")} = @Table AND {Q("id")} > @LastManifestId ORDER BY {Q("id")};",
                new { Table = table, LastManifestId = lastManifestId }, cancellationToken: Token))).ToList();
        }

        // The test's rows and every row the services wrote for them, in an order the foreign keys allow: the records'
        // locations, metadata and rows of each device, then the diagnostic's id and the diagnostic, then the devices.
        static async Task DeleteTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var records = $"DELETE FROM {TableName(provider, "FaultDataLocations2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "StatusDataLocations2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "EntityMetadata2")} WHERE {Q("DeviceId")} = @Device; "
                + $"DELETE FROM {TableName(provider, "FaultData2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "StatusData2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "LogRecords2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "BinaryData2")} WHERE {Q("DeviceId")} = @Device;";
            foreach (var device in new[] { DeviceId, OtherDeviceId })
            {
                await admin.ExecuteAsync(new CommandDefinition(records, new { Device = device }, cancellationToken: CancellationToken.None));
            }
            var text = $"DELETE FROM {TableName(provider, "DiagnosticIds2")} WHERE {Q("GeotabGUIDString")} = @Diagnostic; DELETE FROM {TableName(provider, "Diagnostics2")} WHERE {Q("GeotabGUIDString")} = @Diagnostic; "
                + $"DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} = @Device; DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} = @OtherDevice;";
            await admin.ExecuteAsync(new CommandDefinition(text, new { Device = DeviceId, OtherDevice = OtherDeviceId, Diagnostic = DiagnosticGuid.ToString() }, cancellationToken: CancellationToken.None));
            var audits = provider == "PostgreSQL"
                ? $"DELETE FROM {TableName(provider, "AuditLogs2")} WHERE \"id\" = ANY(@Ids);"
                : $"DELETE FROM {TableName(provider, "AuditLogs2")} WHERE [id] IN @Ids;";
            await admin.ExecuteAsync(new CommandDefinition(audits, new { Ids = new[] { RecordX, RecordY } }, cancellationToken: CancellationToken.None));
        }
    }
}
