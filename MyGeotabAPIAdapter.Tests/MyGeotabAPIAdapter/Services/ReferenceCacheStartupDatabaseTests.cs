using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.MyGeotabAPI;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Device and Diagnostic caches across a restart, on a scratch adapter database, opt-in per engine: the adapter's own
    /// services (<see cref="AdapterServiceHost"/>) with the adapter's own cacher and feed filterer for the cache under test in
    /// place of the stand-ins, the filterer base they use added, and MyGeotab's objects of that kind answered from the test.
    /// The feed's filterer and the processor share one cacher, as the adapter's registrations share it. After a restart, a
    /// feed processor can reach its device or diagnostic filterer before the Device or Diagnostic processor's first
    /// iteration; the filterer then initializes the shared cacher itself, and the cacher's initial refresh, with every change
    /// and deletion made in MyGeotab while the adapter was down, completes there. The processor must still write that refresh
    /// to Devices2 or Diagnostics2, or those changes wait for the next refresh, up to a day later as shipped.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class ReferenceCacheStartupDatabaseTests
    {
        // The Device test's devices and log record, under ids no other test uses.
        const long FirstDeviceId = 0x41326A;
        const long SecondDeviceId = 0x41326B;
        const long LogRecordId = 0x41326A0001;

        const string OldName = "device cache startup 41326 old name";
        const string NewName = "device cache startup 41326 new name";
        const string NewerName = "device cache startup 41326 newer name";
        const string SecondName = "device cache startup 41326 second";

        // The Diagnostic test's diagnostics, and the device and status data record of its status data service, under ids no
        // other test uses.
        static readonly Guid FirstDiagnosticGuid = new("41326d1a-0000-4000-8000-000000000001");
        static readonly Guid SecondDiagnosticGuid = new("41326d1a-0000-4000-8000-000000000002");
        static readonly Guid UnitOfMeasureGuid = new("41326d1a-0000-4000-8000-0000000000a1");
        const long StatusDataDeviceId = 0x41326C;
        const long StatusDataId = 0x41326C0001;

        const string OldDiagnosticName = "diagnostic cache startup 41326 old name";
        const string NewDiagnosticName = "diagnostic cache startup 41326 new name";
        const string NewerDiagnosticName = "diagnostic cache startup 41326 newer name";
        const string SecondDiagnosticName = "diagnostic cache startup 41326 second";
        const string StatusDataDeviceName = "diagnostic cache startup 41326 device";

        // The machine name of each test's two copies of the adapter, in the tracking rows they refresh.
        const string DeviceMachineName = "device-cache-startup-host";
        const string DiagnosticMachineName = "diagnostic-cache-startup-host";

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string Quote(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);

        static string TableName(string provider, string name) => AdapterTablesDatabaseSupport.TableName(provider, name);

        /// <summary>
        /// A first copy of the adapter writes two devices to Devices2 and stops as a crashed copy stops. While it is down,
        /// one device is renamed in MyGeotab and the other deleted. A second copy starts, and its log record service runs
        /// first: with a log record to filter, its device filterer initializes the shared Device cacher, whose initial
        /// refresh reads the renamed device alone. The Device processor's first iteration must then write that refresh:
        /// the renamed device's new name, and the deleted device marked deleted, as a refresh marks every device it didn't
        /// return. Without that, its first iteration finds the cacher initialized and updates it, which clears the refresh's
        /// objects before any are staged, and Devices2 keeps the old name and the deleted device active. After that first
        /// iteration, the processor updates the cacher again as usual: a later rename reaches Devices2 at the next update.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DeviceProcessor2_FirstIterationAfterARestartInWhichADeviceFiltererRanTheInitialRefresh_WritesWhatChangedWhileTheAdapterWasDown(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:Feeds:LogRecord:EnableLogRecordFeed"] = "true",
            };

            // Whatever an earlier run left, then what to put back afterwards: the other devices a refresh would mark deleted,
            // and every tracking row, since the services' tracker writes one for each service it starts.
            // The scratch database is assumed clean of killed earlier runs: this snapshot of active rows can't undo theirs.
            await DeleteDeviceTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var otherDevices = await ReadOtherActiveRowsAsync(admin, provider, "Devices2", "id", FirstDeviceId, SecondDeviceId);
            try
            {
                // The first copy: MyGeotab has both devices, and the Device processor writes them.
                await using (var first = AdapterServiceHost.Create(connectionInfo, settings, DeviceMachineName, UseTheAdaptersDeviceCacher([DeviceOf(FirstDeviceId, OldName), DeviceOf(SecondDeviceId, SecondName)])))
                {
                    await first.StartAdapterAsync();
                    await first.Service<DeviceProcessor2>().StepAsync();
                    Assert.Equal((OldName, 1), await ReadDeviceAsync(admin, provider, FirstDeviceId));
                    Assert.Equal((SecondName, 1), await ReadDeviceAsync(admin, provider, SecondDeviceId));
                }

                // The second copy, after the first crashed: MyGeotab has the first device renamed, and no second device.
                var laterChanges = new List<Device>();
                await using var second = AdapterServiceHost.Create(connectionInfo, settings, DeviceMachineName, UseTheAdaptersDeviceCacher([DeviceOf(FirstDeviceId, NewName)], laterChanges));
                await second.StartAdapterAsync();
                var cacher = second.Resolve<IGenericGeotabObjectCacher<Device>>();
                Assert.IsType<GenericGeotabObjectCacher<Device>>(cacher);
                Assert.False(cacher.IsInitialized);

                // The log record service first: its device filterer runs the cacher's initial refresh, which nothing writes.
                second.Feeder<LogRecord>().Enqueue([new LogRecord
                {
                    Id = Id.Create(LogRecordId),
                    Device = DeviceOf(FirstDeviceId, NewName),
                    DateTime = ReadPlanScenario.At(2, 0),
                    Latitude = 43.5,
                    Longitude = -79.6,
                    Speed = 40,
                }], 1);
                await second.Service<LogRecordProcessor2>().StepAsync();
                Assert.True(cacher.IsInitialized, "The log record service's device filterer didn't initialize the Device cacher.");
                Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
                Assert.Equal(new[] { NewName }, cacher.GeotabObjectsChangedInLastUpdate.Select(device => device.Name));
                Assert.Equal(1, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {TableName(provider, "LogRecords2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = LogRecordId }, cancellationToken: Token)));
                Assert.Equal((OldName, 1), await ReadDeviceAsync(admin, provider, FirstDeviceId));
                Assert.Equal((SecondName, 1), await ReadDeviceAsync(admin, provider, SecondDeviceId));

                // Then the Device processor's first iteration.
                await second.Service<DeviceProcessor2>().StepAsync();

                Assert.Equal((NewName, 1), await ReadDeviceAsync(admin, provider, FirstDeviceId));
                Assert.Equal((SecondName, 0), await ReadDeviceAsync(admin, provider, SecondDeviceId));

                // A later rename, at the next update: only the reference time's time of day counts: setting it one update
                // interval before the last update, plus 1 ms, makes the next update fall due 1 ms after the last one.
                laterChanges.Add(DeviceOf(FirstDeviceId, NewerName));
                cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-cacher.CacheUpdateIntervalMinutes).AddMilliseconds(1);
                await Task.Delay(20, Token);
                await second.Service<DeviceProcessor2>().StepAsync();

                Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
                Assert.Equal((NewerName, 1), await ReadDeviceAsync(admin, provider, FirstDeviceId));
                Assert.Equal((SecondName, 0), await ReadDeviceAsync(admin, provider, SecondDeviceId));
            }
            finally
            {
                // Each step runs even if one before it fails.
                try
                {
                    await DeleteDeviceTestRowsAsync(admin, provider);
                }
                finally
                {
                    try
                    {
                        await RestoreOtherRowsAsync(admin, provider, "Devices2", otherDevices);
                    }
                    finally
                    {
                        await AdapterTablesDatabaseSupport.RestoreRowsAsync(admin, provider, "OServiceTracking2", tracking);
                    }
                }
            }
        }

        /// <summary>
        /// A first copy of the adapter writes two diagnostics to Diagnostics2, and their DiagnosticIds2 rows as its merge
        /// does, and stops as a crashed copy stops. While it is down, one diagnostic is renamed in MyGeotab and the other
        /// deleted. A second copy starts, and its status data service runs first: with a status data record to filter, its
        /// diagnostic filterer initializes the shared Diagnostic cacher, whose initial refresh reads the renamed diagnostic
        /// alone. The Diagnostic processor's first iteration must then write that refresh: the renamed diagnostic's new name,
        /// and the deleted diagnostic marked deleted, as a refresh marks every diagnostic it didn't return. Without that, its
        /// first iteration finds the cacher initialized and updates it, which clears the refresh's objects before any are
        /// staged, and Diagnostics2 keeps the old name and the deleted diagnostic active. After that first iteration, the
        /// processor updates the cacher again as usual: a later rename reaches Diagnostics2 at the next update.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DiagnosticProcessor2_FirstIterationAfterARestartInWhichADiagnosticFiltererRanTheInitialRefresh_WritesWhatChangedWhileTheAdapterWasDown(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:Feeds:StatusData:EnableStatusDataFeed"] = "true",
            };

            // Whatever an earlier run left, then what to put back afterwards: the other diagnostics a refresh would mark
            // deleted, and every tracking row, since the services' tracker writes one for each service it starts.
            // The scratch database is assumed clean of killed earlier runs: this snapshot of active rows can't undo theirs.
            await DeleteDiagnosticTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var otherDiagnostics = await ReadOtherActiveRowsAsync(admin, provider, "Diagnostics2", "GeotabGUIDString", FirstDiagnosticGuid.ToString(), SecondDiagnosticGuid.ToString());
            try
            {
                // The first copy: the status data record's device, through the stand-in Device cacher as an update, which marks
                // no other device deleted; then MyGeotab has both diagnostics, and the Diagnostic processor writes them.
                await using (var first = AdapterServiceHost.Create(connectionInfo, settings, DiagnosticMachineName, UseTheAdaptersDiagnosticCacher([DiagnosticOf(FirstDiagnosticGuid, OldDiagnosticName), DiagnosticOf(SecondDiagnosticGuid, SecondDiagnosticName)])))
                {
                    await first.StartAdapterAsync();
                    first.Cacher<Device>().Stage([DeviceOf(StatusDataDeviceId, StatusDataDeviceName)]);
                    await first.Service<DeviceProcessor2>().StepAsync();
                    await first.Service<DiagnosticProcessor2>().StepAsync();
                    Assert.Equal((StatusDataDeviceName, 1), await ReadDeviceAsync(admin, provider, StatusDataDeviceId));
                    Assert.Equal((OldDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, FirstDiagnosticGuid));
                    Assert.Equal((SecondDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, SecondDiagnosticGuid));
                    Assert.Equal(2, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {TableName(provider, "DiagnosticIds2")} WHERE {Quote(provider, "GeotabGUIDString")} IN (@First, @Second);", new { First = FirstDiagnosticGuid.ToString(), Second = SecondDiagnosticGuid.ToString() }, cancellationToken: Token)));
                }

                // The second copy, after the first crashed: MyGeotab has the first diagnostic renamed, and no second diagnostic.
                var laterChanges = new List<Diagnostic>();
                await using var second = AdapterServiceHost.Create(connectionInfo, settings, DiagnosticMachineName, UseTheAdaptersDiagnosticCacher([DiagnosticOf(FirstDiagnosticGuid, NewDiagnosticName)], laterChanges));
                await second.StartAdapterAsync();
                var cacher = second.Resolve<IGenericGeotabObjectCacher<Diagnostic>>();
                Assert.IsType<GenericGeotabObjectCacher<Diagnostic>>(cacher);
                Assert.False(cacher.IsInitialized);

                // The status data service first: its diagnostic filterer runs the cacher's initial refresh, which nothing writes.
                // The record's diagnostic maps through the DiagnosticIds2 row the first copy wrote, and its device is in Devices2.
                second.Feeder<StatusData>().Enqueue([new StatusData
                {
                    Id = Id.Create(StatusDataId),
                    Device = DeviceOf(StatusDataDeviceId, StatusDataDeviceName),
                    Diagnostic = new DataDiagnostic { Id = Id.Create(FirstDiagnosticGuid) },
                    DateTime = ReadPlanScenario.At(2, 0),
                    Data = 41.326,
                }], 1);
                await second.Service<StatusDataProcessor2>().StepAsync();
                Assert.True(cacher.IsInitialized, "The status data service's diagnostic filterer didn't initialize the Diagnostic cacher.");
                Assert.Equal(CacheOperationType.Refresh, cacher.LastCacheOperationType);
                Assert.Equal(new[] { NewDiagnosticName }, cacher.GeotabObjectsChangedInLastUpdate.Select(diagnostic => diagnostic.Name));
                Assert.Equal(1, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = StatusDataId }, cancellationToken: Token)));
                Assert.Equal((OldDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, FirstDiagnosticGuid));
                Assert.Equal((SecondDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, SecondDiagnosticGuid));

                // Then the Diagnostic processor's first iteration.
                await second.Service<DiagnosticProcessor2>().StepAsync();

                Assert.Equal((NewDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, FirstDiagnosticGuid));
                Assert.Equal((SecondDiagnosticName, 0), await ReadDiagnosticAsync(admin, provider, SecondDiagnosticGuid));

                // A later rename, at the next update: only the reference time's time of day counts: setting it one update
                // interval before the last update, plus 1 ms, makes the next update fall due 1 ms after the last one.
                laterChanges.Add(DiagnosticOf(FirstDiagnosticGuid, NewerDiagnosticName));
                cacher.CacheIntervalDailyReferenceStartTimeUTC = cacher.LastUpdatedTimeUTC.AddMinutes(-cacher.CacheUpdateIntervalMinutes).AddMilliseconds(1);
                await Task.Delay(20, Token);
                await second.Service<DiagnosticProcessor2>().StepAsync();

                Assert.Equal(CacheOperationType.Update, cacher.LastCacheOperationType);
                Assert.Equal((NewerDiagnosticName, 1), await ReadDiagnosticAsync(admin, provider, FirstDiagnosticGuid));
                Assert.Equal((SecondDiagnosticName, 0), await ReadDiagnosticAsync(admin, provider, SecondDiagnosticGuid));
            }
            finally
            {
                // Each step runs even if one before it fails.
                try
                {
                    await DeleteDiagnosticTestRowsAsync(admin, provider);
                }
                finally
                {
                    try
                    {
                        await RestoreOtherRowsAsync(admin, provider, "Diagnostics2", otherDiagnostics);
                    }
                    finally
                    {
                        await AdapterTablesDatabaseSupport.RestoreRowsAsync(admin, provider, "OServiceTracking2", tracking);
                    }
                }
            }
        }

        /// <summary>
        /// Registers the adapter's own Device cacher and device filterer in place of the stand-ins, adds the filterer base
        /// they use, and has MyGeotab's Device feed return <paramref name="myGeotabDevices"/>, then
        /// <paramref name="laterChanges"/> (<see cref="AnswerTheFeed"/>).
        /// </summary>
        static Action<IServiceCollection, Mock<IMyGeotabAPIHelper>> UseTheAdaptersDeviceCacher(IReadOnlyList<Device> myGeotabDevices, List<Device> laterChanges = null) => (services, apiHelper) =>
        {
            services
                .AddSingleton<IGenericGeotabObjectCacher<Device>, GenericGeotabObjectCacher<Device>>()
                .AddSingleton<IGenericGeotabObjectFiltererBase<Device>, GenericGeotabObjectFiltererBase<Device>>()
                .AddSingleton<IGeotabDeviceFilterer, GeotabDeviceFilterer>();
            apiHelper.Setup(helper => helper.GetFeedResultLimitDevice).Returns(5000);
            AnswerTheFeed(apiHelper, myGeotabDevices, laterChanges);
        };

        /// <summary>
        /// Registers the adapter's own Diagnostic cacher and diagnostic filterer in place of the stand-ins, adds the filterer
        /// base they use, and has MyGeotab's Diagnostic feed return <paramref name="myGeotabDiagnostics"/>, then
        /// <paramref name="laterChanges"/> (<see cref="AnswerTheFeed"/>). The Diagnostic processor and the diagnostic filterer
        /// both read the default feed result limit.
        /// </summary>
        static Action<IServiceCollection, Mock<IMyGeotabAPIHelper>> UseTheAdaptersDiagnosticCacher(IReadOnlyList<Diagnostic> myGeotabDiagnostics, List<Diagnostic> laterChanges = null) => (services, apiHelper) =>
        {
            services
                .AddSingleton<IGenericGeotabObjectCacher<Diagnostic>, GenericGeotabObjectCacher<Diagnostic>>()
                .AddSingleton<IGenericGeotabObjectFiltererBase<Diagnostic>, GenericGeotabObjectFiltererBase<Diagnostic>>()
                .AddSingleton<IGeotabDiagnosticFilterer, GeotabDiagnosticFilterer>();
            apiHelper.Setup(helper => helper.GetFeedResultLimitDefault).Returns(5000);
            AnswerTheFeed(apiHelper, myGeotabDiagnostics, laterChanges);
        };

        /// <summary>
        /// Has MyGeotab's feed of <typeparamref name="T"/> return <paramref name="myGeotabObjects"/>: all of them in one batch
        /// to a call from the start of the feed, as a refresh makes, at a later version each time; and to a call from a
        /// version, as an update makes, whatever <paramref name="laterChanges"/> holds by then (once), or nothing.
        /// </summary>
        static void AnswerTheFeed<T>(Mock<IMyGeotabAPIHelper> apiHelper, IReadOnlyList<T> myGeotabObjects, List<T> laterChanges) where T : Entity
        {
            var feedVersion = 1_000L;
            apiHelper
                .Setup(helper => helper.GetFeedAsync<T>(It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long? fromVersion, int _, int _, CancellationToken _) =>
                {
                    if (fromVersion is null or 0)
                    {
                        return new FeedResult<T> { Data = myGeotabObjects.ToList(), ToVersion = ++feedVersion };
                    }
                    if (laterChanges is { Count: > 0 })
                    {
                        var changes = laterChanges.ToList();
                        laterChanges.Clear();
                        return new FeedResult<T> { Data = changes, ToVersion = ++feedVersion };
                    }
                    return new FeedResult<T> { Data = [], ToVersion = fromVersion.Value };
                });
        }

        /// <summary>A Geotab device with the id <paramref name="id"/>, named <paramref name="name"/>.</summary>
        static Device DeviceOf(long id, string name)
        {
            var device = Device.FromSerialNumber($"G9413260000{id - FirstDeviceId + 1}");
            device.Id = Id.Create(id);
            device.Name = name;
            device.ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
            device.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            device.Groups = [];
            return device;
        }

        /// <summary>A Geotab diagnostic with the GUID <paramref name="id"/>, named <paramref name="name"/>.</summary>
        static Diagnostic DiagnosticOf(Guid id, string name) => new DataDiagnostic
        {
            Id = Id.Create(id),
            Name = name,
            Code = 41326,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(UnitOfMeasureGuid), "diagnostic cache startup 41326 unit"),
            Controller = NoController.Value,
        };

        static Task<(string Name, int EntityStatus)> ReadDeviceAsync(DbConnection admin, string provider, long id) => admin.QuerySingleAsync<(string Name, int EntityStatus)>(new CommandDefinition(
            $"SELECT {Quote(provider, "Name")}, {Quote(provider, "EntityStatus")} FROM {TableName(provider, "Devices2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = id }, cancellationToken: Token));

        // Diagnostics2 is keyed by the diagnostic's GUID, as its merge writes it.
        static Task<(string Name, int EntityStatus)> ReadDiagnosticAsync(DbConnection admin, string provider, Guid id) => admin.QuerySingleAsync<(string Name, int EntityStatus)>(new CommandDefinition(
            $"SELECT {Quote(provider, "DiagnosticName")}, {Quote(provider, "EntityStatus")} FROM {TableName(provider, "Diagnostics2")} WHERE {Quote(provider, "GeotabGUIDString")} = @Id;", new { Id = id.ToString() }, cancellationToken: Token));

        // The Device test's devices and every row the services wrote for them: the log record and its metadata, then the devices.
        static Task DeleteDeviceTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var text = $"DELETE FROM {TableName(provider, "EntityMetadata2")} WHERE {Q("DeviceId")} IN (@First, @Second); DELETE FROM {TableName(provider, "LogRecords2")} WHERE {Q("DeviceId")} IN (@First, @Second); DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} IN (@First, @Second);";
            return admin.ExecuteAsync(new CommandDefinition(text, new { First = FirstDeviceId, Second = SecondDeviceId }, cancellationToken: CancellationToken.None));
        }

        // The Diagnostic test's rows and every row the services wrote for them, in an order the foreign keys allow: the status
        // data record's location, metadata and row, then the diagnostics' ids and the diagnostics, then the device.
        static Task DeleteDiagnosticTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var text = $"DELETE FROM {TableName(provider, "StatusDataLocations2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "EntityMetadata2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "StatusData2")} WHERE {Q("DeviceId")} = @Device; "
                + $"DELETE FROM {TableName(provider, "DiagnosticIds2")} WHERE {Q("GeotabGUIDString")} IN (@First, @Second); DELETE FROM {TableName(provider, "Diagnostics2")} WHERE {Q("GeotabGUIDString")} IN (@First, @Second); DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} = @Device;";
            return admin.ExecuteAsync(new CommandDefinition(text, new { Device = StatusDataDeviceId, First = FirstDiagnosticGuid.ToString(), Second = SecondDiagnosticGuid.ToString() }, cancellationToken: CancellationToken.None));
        }

        // The active rows of table but the test's two (by keyColumn), as they are: the ones a refresh of the test's would mark deleted.
        static async Task<List<(long Id, int EntityStatus, DateTime RecordLastChangedUtc)>> ReadOtherActiveRowsAsync<TKey>(DbConnection admin, string provider, string table, string keyColumn, TKey first, TKey second)
        {
            string Q(string name) => Quote(provider, name);
            return (await admin.QueryAsync<(long Id, int EntityStatus, DateTime RecordLastChangedUtc)>(new CommandDefinition(
                $"SELECT {Q("id")}, {Q("EntityStatus")}, {Q("RecordLastChangedUtc")} FROM {TableName(provider, table)} WHERE {Q(keyColumn)} NOT IN (@First, @Second) AND {Q("EntityStatus")} <> 0;",
                new { First = first, Second = second }, cancellationToken: Token))).ToList();
        }

        // Each other row of table that a refresh of the test's marked deleted, put back as it was.
        static async Task RestoreOtherRowsAsync(DbConnection admin, string provider, string table, IEnumerable<(long Id, int EntityStatus, DateTime RecordLastChangedUtc)> otherRows)
        {
            string Q(string name) => Quote(provider, name);
            foreach (var row in otherRows)
            {
                var parameters = new DynamicParameters(new { row.Id, row.EntityStatus }).AddDateTime("RecordLastChangedUtc", row.RecordLastChangedUtc);
                await admin.ExecuteAsync(new CommandDefinition($"UPDATE {TableName(provider, table)} SET {Q("EntityStatus")} = @EntityStatus, {Q("RecordLastChangedUtc")} = @RecordLastChangedUtc WHERE {Q("id")} = @Id AND {Q("EntityStatus")} = 0;", parameters, cancellationToken: CancellationToken.None));
            }
        }
    }
}
