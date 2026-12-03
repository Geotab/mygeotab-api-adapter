using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Engine;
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
    /// A StatusData record whose diagnostic reaches the adapter database only after the record's batch, on a scratch adapter
    /// database, opt-in per engine: the adapter's own services (<see cref="AdapterServiceHost"/>), with the real persisters,
    /// the shared database cache of diagnostic Ids and the batch manifest switched on. The status data service holds the
    /// record; the Diagnostic service writes the diagnostic, and refreshes the shared cache; the status data service's next
    /// batch writes the record, once, with that batch's manifest entry.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class UnresolvedDiagnosticRecordDatabaseTests
    {
        // The test's device, diagnostic and status data record, under ids no other test uses.
        const long DeviceId = 0x41358A;
        const long StatusDataId = 0x41358A0001;
        static readonly Guid DiagnosticGuid = new("41358d1a-0000-4000-8000-000000000001");
        static readonly Guid UnitOfMeasureGuid = new("41358d1a-0000-4000-8000-0000000000a1");

        const string DeviceName = "unresolved diagnostic 41358 device";
        const string DiagnosticName = "unresolved diagnostic 41358 diagnostic";
        const string MachineName = "unresolved-diagnostic-host";

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string Quote(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);

        static string TableName(string provider, string name) => AdapterTablesDatabaseSupport.TableName(provider, name);

        static string GcapTableName(string provider, string name) => provider == "SQLServer" ? $"[gcap].[{name}]" : $"gcap.\"{name}\"";

        /// <summary>
        /// The status data service's first batch holds a record whose diagnostic isn't in the adapter database yet, and
        /// writes nothing. The Diagnostic service then writes the diagnostic. The status data service's next batch, which
        /// brings no records of its own, writes the held record, once, and records it in its manifest entry, at its feed
        /// version; a further batch doesn't write it again.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task StatusDataProcessor2_ARecordWhoseDiagnosticReachesTheDatabaseAfterItsBatch_IsWrittenOnceWithTheNextBatchsManifestEntry(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true",
                ["AppSettings:Feeds:StatusData:EnableStatusDataFeed"] = "true",
            };

            // Whatever an earlier run left, then what to put back afterwards: every tracking row, since the services' tracker
            // writes one for each service it starts, and the gcap rows the services write with the switch on, which come after
            // the last of each table's ids now, or under this test's machine name.
            await DeleteTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var lastManifestId = await LastIdAsync(admin, provider, "BatchManifest");
            var lastWriterGapId = await LastIdAsync(admin, provider, "WriterGap");
            try
            {
                await using var adapter = AdapterServiceHost.Create(connectionInfo, settings, MachineName);
                await adapter.StartAdapterAsync();
                adapter.Cacher<Device>().Stage([DeviceOf()]);
                await adapter.Service<DeviceProcessor2>().StepAsync();

                // The record's batch, before its diagnostic is in the adapter database: held, and nothing written.
                adapter.Feeder<StatusData>().Enqueue([new StatusData
                {
                    Id = Id.Create(StatusDataId),
                    Device = DeviceOf(),
                    Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) },
                    DateTime = ReadPlanScenario.At(2, 0),
                    Data = 41.358,
                }], 1);
                await adapter.Service<StatusDataProcessor2>().StepAsync();
                Assert.Equal(0, await CountStatusDataAsync(admin, provider));
                Assert.Empty(await ReadManifestEntriesAsync(admin, provider, lastManifestId));

                // The diagnostic arrives: the Diagnostic service writes it, and its id row, and refreshes the shared cache.
                adapter.Cacher<Diagnostic>().Stage([DiagnosticOf()]);
                await adapter.Service<DiagnosticProcessor2>().StepAsync();
                Assert.Equal(1, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM {TableName(provider, "DiagnosticIds2")} WHERE {Quote(provider, "GeotabGUIDString")} = @Diagnostic;", new { Diagnostic = DiagnosticGuid.ToString() }, cancellationToken: Token)));

                // The next batch, with no records of its own, at feed version 2: it writes the held record, in its manifest entry.
                adapter.Feeder<StatusData>().Enqueue([], 2);
                await adapter.Service<StatusDataProcessor2>().StepAsync();
                Assert.Equal(1, await CountStatusDataAsync(admin, provider));
                Assert.Equal(new (long?, int)[] { (2, 1) }, await ReadManifestEntriesAsync(admin, provider, lastManifestId));

                // A further batch doesn't write it again.
                await adapter.Service<StatusDataProcessor2>().StepAsync();
                Assert.Equal(1, await CountStatusDataAsync(admin, provider));
                Assert.Equal(new (long?, int)[] { (2, 1) }, await ReadManifestEntriesAsync(admin, provider, lastManifestId));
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

        /// <summary>A Geotab device with the test's id.</summary>
        static Device DeviceOf()
        {
            var device = Device.FromSerialNumber("G94135800001");
            device.Id = Id.Create(DeviceId);
            device.Name = DeviceName;
            device.ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
            device.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            device.Groups = [];
            return device;
        }

        /// <summary>The test's Geotab diagnostic.</summary>
        static Diagnostic DiagnosticOf() => new DataDiagnostic
        {
            Id = Id.Create(DiagnosticGuid),
            Name = DiagnosticName,
            Code = 41358,
            Source = SourceThirdParty.Value,
            UnitOfMeasure = new UnitOfMeasure(Id.Create(UnitOfMeasureGuid), "unresolved diagnostic 41358 unit"),
            Controller = NoController.Value,
        };

        static Task<long> CountStatusDataAsync(DbConnection admin, string provider) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {TableName(provider, "StatusData2")} WHERE {Quote(provider, "id")} = @Id;", new { Id = StatusDataId }, cancellationToken: Token));

        static Task<long> LastIdAsync(DbConnection admin, string provider, string gcapTable) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COALESCE(MAX({Quote(provider, "id")}), 0) FROM {GcapTableName(provider, gcapTable)};", cancellationToken: Token));

        // The StatusData2 manifest entries written since the test began, oldest first: each one's feed version and row count.
        static async Task<List<(long? FeedVersion, int RecordCount)>> ReadManifestEntriesAsync(DbConnection admin, string provider, long lastManifestId)
        {
            string Q(string name) => Quote(provider, name);
            return (await admin.QueryAsync<(long? FeedVersion, int RecordCount)>(new CommandDefinition(
                $"SELECT {Q("FeedVersion")}, {Q("RecordCount")} FROM {GcapTableName(provider, "BatchManifest")} WHERE {Q("TableName")} = 'StatusData2' AND {Q("id")} > @LastManifestId ORDER BY {Q("id")};",
                new { LastManifestId = lastManifestId }, cancellationToken: Token))).ToList();
        }

        // The test's rows and every row the services wrote for them, in an order the foreign keys allow: the status data
        // record's location, metadata and row, then the diagnostic's id and the diagnostic, then the device.
        static Task DeleteTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var text = $"DELETE FROM {TableName(provider, "StatusDataLocations2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "EntityMetadata2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "StatusData2")} WHERE {Q("DeviceId")} = @Device; "
                + $"DELETE FROM {TableName(provider, "DiagnosticIds2")} WHERE {Q("GeotabGUIDString")} = @Diagnostic; DELETE FROM {TableName(provider, "Diagnostics2")} WHERE {Q("GeotabGUIDString")} = @Diagnostic; DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} = @Device;";
            return admin.ExecuteAsync(new CommandDefinition(text, new { Device = DeviceId, Diagnostic = DiagnosticGuid.ToString() }, cancellationToken: CancellationToken.None));
        }
    }
}
