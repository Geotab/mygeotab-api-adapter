using Dapper;
using Geotab.Checkmate.ObjectModel;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Exceptions;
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
    /// <see cref="DVIRLogProcessor2"/>'s list of defects, on a scratch adapter database, opt-in per engine: the adapter's own
    /// services (<see cref="AdapterServiceHost"/>), with MyGeotab's defect lists answered from the test. The service reads
    /// the defect lists at its first iteration and then once per refresh interval (a day as shipped), and finds each DVIR
    /// defect's part and defect list through them. When that first read fails because MyGeotab can't be reached, the service
    /// hands the failure to the state machine and carries on, so the next iteration must read the defect lists again. A DVIR
    /// defect whose defect isn't in the list must make the service read the defect lists again before its batch is written:
    /// a defect added to a list since is then found, and one in no list is written with the defect list and part it was
    /// stored with, or without any if it isn't stored yet. Either way the DVIR defect and its remarks are written, never
    /// dropped while the batch is committed without them.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class DVIRLogProcessor2DefectListDatabaseTests
    {
        // The test's device, DVIR log, DVIR defect and remark, and its defect list's ids, under ids no other test uses.
        const long DeviceId = 0x42380D;
        const string DeviceName = "dvir defect list 42380 device";
        static readonly Guid DefectListGuid = new("42380db0-0000-4000-8000-000000000001");
        static readonly Guid PartGuid = new("42380db0-0000-4000-8000-000000000002");
        static readonly Guid DefectGuid = new("42380db0-0000-4000-8000-000000000003");
        static readonly Guid DVIRLogGuid = new("42380db0-0000-4000-8000-000000000011");
        static readonly Guid DVIRDefectGuid = new("42380db0-0000-4000-8000-000000000012");
        static readonly Guid RemarkGuid = new("42380db0-0000-4000-8000-000000000013");
        const string RemarkText = "dvir defect list 42380 remark";

        // A defect added to the list after the service's last read, and the DVIR log, DVIR defect and remark on it.
        static readonly Guid LaterDefectGuid = new("42888db0-0000-4000-8000-000000000003");
        static readonly Guid LaterDVIRLogGuid = new("42888db0-0000-4000-8000-000000000011");
        static readonly Guid LaterDVIRDefectGuid = new("42888db0-0000-4000-8000-000000000012");
        static readonly Guid LaterRemarkGuid = new("42888db0-0000-4000-8000-000000000013");
        const string LaterRemarkText = "dvir defect list 42888 remark";

        // A defect in no defect list, and the DVIR log, DVIR defect and remark on it.
        static readonly Guid UnlistedDefectGuid = new("42888db0-0000-4000-8000-0000000000a3");
        static readonly Guid UnlistedDVIRLogGuid = new("42888db0-0000-4000-8000-0000000000b1");
        static readonly Guid UnlistedDVIRDefectGuid = new("42888db0-0000-4000-8000-0000000000b2");
        static readonly Guid UnlistedRemarkGuid = new("42888db0-0000-4000-8000-0000000000b3");
        const string UnlistedRemarkText = "dvir defect list 42888 unlisted remark";

        // A defect in the list when its DVIR defect is first written, removed from it before its DVIR log comes back, and the
        // DVIR log, DVIR defect and remark on it.
        static readonly Guid RemovedDefectGuid = new("42888db0-0000-4000-8000-0000000000c3");
        static readonly Guid RemovedDVIRLogGuid = new("42888db0-0000-4000-8000-0000000000d1");
        static readonly Guid RemovedDVIRDefectGuid = new("42888db0-0000-4000-8000-0000000000d2");
        static readonly Guid RemovedRemarkGuid = new("42888db0-0000-4000-8000-0000000000d3");
        const string RemovedRemarkText = "dvir defect list 42888 removed remark";

        // The machine name of the test's copy of the adapter, in the tracking rows it refreshes and its writer status rows.
        const string MachineName = "dvir-defect-list-host";

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static string Quote(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);

        static string TableName(string provider, string name) => AdapterTablesDatabaseSupport.TableName(provider, name);

        static string GcapTableName(string provider, string name) => provider == "SQLServer" ? $"[gcap].[{name}]" : $"gcap.\"{name}\"";

        /// <summary>
        /// The DVIR log service's first iteration reads the defect lists, and MyGeotab can't be reached: the service hands
        /// the failure to the state machine, with no batch at stake. Its next iteration has a DVIR log with a DVIR defect on
        /// a defect of the list, with a remark. That iteration must read the defect lists again and write the DVIR defect,
        /// with the part and defect list it found there, and its remark, along with the log.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DVIRLogProcessor2_AfterAFailedFirstReadOfTheDefectLists_ReadsThemAgainAtTheNextIteration_AndWritesItsDVIRDefects(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:Feeds:DVIRLog:EnableDVIRLogFeed"] = "true",
            };

            // Whatever an earlier run left, then what to put back afterwards: every tracking row, since the services'
            // tracker writes one for each service it starts, and the gcap rows the services' starts write after these ids.
            await DeleteTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var lastManifestId = await LastIdAsync(admin, provider, "BatchManifest");
            var lastWriterGapId = await LastIdAsync(admin, provider, "WriterGap");
            try
            {
                // At the first call for defect lists, MyGeotab reports its database unavailable, a failure the MyGeotab API
                // helper passes on at once, without retrying; later calls return the host's defect lists.
                var failure = new MyGeotabConnectionException("An exception occurred while attempting to get data from the Geotab API via CallAsync (Get).", new Exception("DbUnavailableException: The database is unavailable."));
                var defectListCalls = 0;
                AdapterServiceHost adapter = null;
                await using var host = adapter = AdapterServiceHost.Create(connectionInfo, settings, MachineName, (services, apiHelper) =>
                {
                    apiHelper
                        .Setup(helper => helper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                        .Returns(() => ++defectListCalls == 1 ? Task.FromException<IList<Defect>>(failure) : Task.FromResult<IList<Defect>>(adapter.DefectLists));
                });
                await host.StartAdapterAsync();

                // The DVIR log's device, through the Device service, and the defect list MyGeotab holds.
                host.Cacher<Device>().Stage([DeviceOf()]);
                await host.Service<DeviceProcessor2>().StepAsync();
                host.DefectLists.Add(DefectListOf());

                // The first iteration, with nothing queued: its read of the defect lists fails.
                var failed = await Assert.ThrowsAsync<InvalidOperationException>(host.Service<DVIRLogProcessor2>().StepAsync);
                Assert.Same(failure, failed.InnerException);
                Assert.Equal(1, defectListCalls);

                // The next iteration, with the DVIR log.
                host.Feeder<DVIRLog>().Enqueue([DVIRLogOf()], 1);
                await host.Service<DVIRLogProcessor2>().StepAsync();

                var logRowId = await admin.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                    $"SELECT {Quote(provider, "id")} FROM {TableName(provider, "DVIRLogs2")} WHERE {Quote(provider, "GeotabId")} = @GeotabId;", new { GeotabId = Id.Create(DVIRLogGuid).ToString() }, cancellationToken: Token));
                Assert.True(logRowId != null, "The DVIR log wasn't written.");
                var defects = (await admin.QueryAsync<(Guid Id, string DefectListId, string PartId, string DefectId)>(new CommandDefinition(
                    $"SELECT {Quote(provider, "id")}, {Quote(provider, "DefectListId")}, {Quote(provider, "PartId")}, {Quote(provider, "DefectId")} FROM {TableName(provider, "DVIRDefects2")} WHERE {Quote(provider, "DVIRLogId")} = @LogId;",
                    new { LogId = logRowId.Value }, cancellationToken: Token))).ToList();
                Assert.True(defects.Count == 1, $"The DVIR log has {defects.Count} DVIR defect row(s), not 1: its DVIR defect wasn't found in the defect list.");
                Assert.Equal((Id.Create(DefectListGuid).ToString(), Id.Create(PartGuid).ToString(), Id.Create(DefectGuid).ToString()), (defects[0].DefectListId, defects[0].PartId, defects[0].DefectId));
                var remarks = (await admin.QueryAsync<string>(new CommandDefinition(
                    $"SELECT {Quote(provider, "Remark")} FROM {TableName(provider, "DVIRDefectRemarks2")} WHERE {Quote(provider, "DVIRDefectId")} = @DefectId;", new { DefectId = defects[0].Id }, cancellationToken: Token))).ToList();
                Assert.Equal(new[] { RemarkText }, remarks);
                Assert.Equal(2, defectListCalls);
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

        /// <summary>
        /// The DVIR log service's first iteration reads the defect lists, which then hold one defect. A second defect is then
        /// added to the list in MyGeotab, and a DVIR log comes in with a DVIR defect on it, with a remark, well before the
        /// refresh interval ends. The service must read the defect lists again rather than commit the batch without the DVIR
        /// defect: it must write the DVIR defect, with the part and defect list it found, and its remark, along with the log.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public Task DVIRLogProcessor2_WithADefectAddedToItsListAfterTheLastRead_ReadsTheDefectListsAgain_AndWritesItsDVIRDefect(string provider) =>
            RunWithCleanupAsync(provider, async (admin, connectionInfo, settings) =>
            {
                var (host, defectListCalls) = await StartAdapterAsync(connectionInfo, settings, DefectListOf());
                await using (host)
                {
                    // A second defect is added to the part in MyGeotab, and a DVIR log on it comes in.
                    host.DefectLists.Clear();
                    host.DefectLists.Add(DefectListOf(LaterDefectGuid));
                    host.Feeder<DVIRLog>().Enqueue([DVIRLogOf(LaterDVIRLogGuid, LaterDVIRDefectGuid, LaterDefectGuid, LaterRemarkGuid, LaterRemarkText)], 1);
                    await host.Service<DVIRLogProcessor2>().StepAsync();

                    var defect = await SingleDVIRDefectOfAsync(admin, provider, LaterDVIRLogGuid, "on a defect added to the list after the last read");
                    Assert.Equal((Id.Create(DefectListGuid).ToString(), Id.Create(PartGuid).ToString(), Id.Create(LaterDefectGuid).ToString()), (defect.DefectListId, defect.PartId, defect.DefectId));
                    Assert.Equal(new[] { LaterRemarkText }, await RemarksOfAsync(admin, provider, defect.Id));
                    Assert.Equal(2, defectListCalls());
                }
            });

        /// <summary>
        /// After the DVIR log service's first read of the defect lists, a DVIR log comes in with a DVIR defect, with a remark, on
        /// a defect in no defect list (one deleted from its list, say). The service must read the defect lists again, and,
        /// not finding the defect there either, write the DVIR defect with its defect's id and its remark, but no defect list
        /// or part, rather than commit the batch without it.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public Task DVIRLogProcessor2_WithADefectInNoDefectList_ReadsTheDefectListsAgain_AndWritesItsDVIRDefectWithoutAList(string provider) =>
            RunWithCleanupAsync(provider, async (admin, connectionInfo, settings) =>
            {
                var (host, defectListCalls) = await StartAdapterAsync(connectionInfo, settings, DefectListOf());
                await using (host)
                {
                    host.Feeder<DVIRLog>().Enqueue([DVIRLogOf(UnlistedDVIRLogGuid, UnlistedDVIRDefectGuid, UnlistedDefectGuid, UnlistedRemarkGuid, UnlistedRemarkText)], 1);
                    await host.Service<DVIRLogProcessor2>().StepAsync();

                    var defect = await SingleDVIRDefectOfAsync(admin, provider, UnlistedDVIRLogGuid, "on a defect in no defect list");
                    Assert.Equal(((string)null, (string)null, Id.Create(UnlistedDefectGuid).ToString()), (defect.DefectListId, defect.PartId, defect.DefectId));
                    Assert.Equal(new[] { UnlistedRemarkText }, await RemarksOfAsync(admin, provider, defect.Id));
                    Assert.Equal(2, defectListCalls());
                }
            });

        /// <summary>
        /// A DVIR defect is written with its defect list and part. Its defect is then removed from the list in MyGeotab, and,
        /// after a restart of the adapter (so the service's copy of the defect lists no longer holds the defect), its DVIR log
        /// comes back in the feed with the DVIR defect repaired, as when it is marked repaired days later. The service must
        /// write the new repair status, and keep the defect list, part and severity stored with the DVIR defect: the defect is
        /// in no list any more, so they can't be read from MyGeotab again, and the merge would otherwise write nulls over them.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public Task DVIRLogProcessor2_WithAStoredDVIRDefectWhoseDefectLeftItsList_KeepsItsStoredListAndPart_WhenItsLogComesBack(string provider) =>
            RunWithCleanupAsync(provider, async (admin, connectionInfo, settings) =>
            {
                // The DVIR defect is written while its defect is in the list.
                var (host, _) = await StartAdapterAsync(connectionInfo, settings, DefectListOf(RemovedDefectGuid));
                await using (host)
                {
                    host.Feeder<DVIRLog>().Enqueue([DVIRLogOf(RemovedDVIRLogGuid, RemovedDVIRDefectGuid, RemovedDefectGuid, RemovedRemarkGuid, RemovedRemarkText)], 1);
                    await host.Service<DVIRLogProcessor2>().StepAsync();
                }
                var stored = await SingleDVIRDefectOfAsync(admin, provider, RemovedDVIRLogGuid, "on a defect in the list");
                Assert.Equal((Id.Create(DefectListGuid).ToString(), Id.Create(PartGuid).ToString()), (stored.DefectListId, stored.PartId));

                // The defect leaves the list; after a restart, the log comes back with the DVIR defect repaired.
                var (restarted, defectListCalls) = await StartAdapterAsync(connectionInfo, settings, DefectListOf());
                await using (restarted)
                {
                    var repaired = DVIRLogOf(RemovedDVIRLogGuid, RemovedDVIRDefectGuid, RemovedDefectGuid, RemovedRemarkGuid, RemovedRemarkText);
                    repaired.Version = 2;
                    repaired.DVIRDefects[0].RepairStatus = RepairStatusType.Repaired;
                    restarted.Feeder<DVIRLog>().Enqueue([repaired], 2);
                    await restarted.Service<DVIRLogProcessor2>().StepAsync();
                    Assert.Equal(2, defectListCalls());
                }

                var defect = await SingleDVIRDefectOfAsync(admin, provider, RemovedDVIRLogGuid, "whose defect left its list");
                Assert.Equal((Id.Create(DefectListGuid).ToString(), Id.Create(PartGuid).ToString(), Id.Create(RemovedDefectGuid).ToString()), (defect.DefectListId, defect.PartId, defect.DefectId));
                var (severityId, repairStatusId, defectListName, partName) = await admin.QuerySingleAsync<(short? SeverityId, short? RepairStatusId, string DefectListName, string PartName)>(new CommandDefinition(
                    $"SELECT {Quote(provider, "DefectSeverityId")}, {Quote(provider, "RepairStatusId")}, {Quote(provider, "DefectListName")}, {Quote(provider, "PartName")} FROM {TableName(provider, "DVIRDefects2")} WHERE {Quote(provider, "id")} = @Id;",
                    new { Id = defect.Id }, cancellationToken: Token));
                Assert.Equal(((short?)DefectSeverity.Normal, (short?)RepairStatusType.Repaired, "dvir defect list 42380 list", "dvir defect list 42380 part"), (severityId, repairStatusId, defectListName, partName));
                Assert.Equal(new[] { RemovedRemarkText }, await RemarksOfAsync(admin, provider, defect.Id));
            });

        /// <summary>
        /// Runs <paramref name="test"/> against the scratch database for <paramref name="provider"/>, with the settings that
        /// switch the DVIR log feed on, and cleans up afterwards as the first test does, even if it fails.
        /// </summary>
        static async Task RunWithCleanupAsync(string provider, Func<DbConnection, IAdapterDatabaseConnectionInfoContainer, Dictionary<string, string>, Task> test)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var connectionInfo = await GcapDatabaseTestSupport.CreateConnectionInfoOrSkipAsync(provider);
            var settings = new Dictionary<string, string>
            {
                ["DatabaseSettings:DatabaseProviderType"] = provider,
                ["AppSettings:Feeds:DVIRLog:EnableDVIRLogFeed"] = "true",
            };

            await DeleteTestRowsAsync(admin, provider);
            var tracking = (await admin.QueryAsync(new CommandDefinition($"SELECT * FROM {TableName(provider, "OServiceTracking2")};", cancellationToken: Token))).Cast<IDictionary<string, object>>().ToList();
            var lastManifestId = await LastIdAsync(admin, provider, "BatchManifest");
            var lastWriterGapId = await LastIdAsync(admin, provider, "WriterGap");
            try
            {
                await test(admin, connectionInfo, settings);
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

        /// <summary>
        /// Starts the adapter's own services (<see cref="AdapterServiceHost"/>), writes the test's device, and runs the DVIR log
        /// service's first iteration, with nothing queued, which reads the defect lists: then <paramref name="defectList"/>.
        /// Each call for defect lists returns a copy of the host's defect lists at that moment. Returns the host, which the
        /// caller disposes, and a function that returns the number of calls for defect lists so far.
        /// </summary>
        static async Task<(AdapterServiceHost Host, Func<int> DefectListCalls)> StartAdapterAsync(IAdapterDatabaseConnectionInfoContainer connectionInfo, Dictionary<string, string> settings, Defect defectList)
        {
            var defectListCalls = 0;
            AdapterServiceHost host = null;
            host = AdapterServiceHost.Create(connectionInfo, settings, MachineName, (services, apiHelper) =>
            {
                apiHelper
                    .Setup(helper => helper.GetAsync<Defect>(It.IsAny<Search>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        defectListCalls++;
                        return Task.FromResult<IList<Defect>>(host.DefectLists.ToList());
                    });
            });
            try
            {
                await host.StartAdapterAsync();

                host.Cacher<Device>().Stage([DeviceOf()]);
                await host.Service<DeviceProcessor2>().StepAsync();
                host.DefectLists.Add(defectList);

                await host.Service<DVIRLogProcessor2>().StepAsync();
                Assert.Equal(1, defectListCalls);
                return (host, () => defectListCalls);
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// The one DVIRDefects2 row of the DVIR log <paramref name="dvirLogGuid"/>. The test fails, naming
        /// <paramref name="what"/> (the DVIR defect's case), if the log or that row is missing.
        /// </summary>
        static async Task<(Guid Id, string DefectListId, string PartId, string DefectId)> SingleDVIRDefectOfAsync(DbConnection admin, string provider, Guid dvirLogGuid, string what)
        {
            var logRowId = await admin.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                $"SELECT {Quote(provider, "id")} FROM {TableName(provider, "DVIRLogs2")} WHERE {Quote(provider, "GeotabId")} = @GeotabId;", new { GeotabId = Id.Create(dvirLogGuid).ToString() }, cancellationToken: Token));
            Assert.True(logRowId != null, "The DVIR log wasn't written.");
            var defects = (await admin.QueryAsync<(Guid Id, string DefectListId, string PartId, string DefectId)>(new CommandDefinition(
                $"SELECT {Quote(provider, "id")}, {Quote(provider, "DefectListId")}, {Quote(provider, "PartId")}, {Quote(provider, "DefectId")} FROM {TableName(provider, "DVIRDefects2")} WHERE {Quote(provider, "DVIRLogId")} = @LogId;",
                new { LogId = logRowId.Value }, cancellationToken: Token))).ToList();
            Assert.True(defects.Count == 1, $"The DVIR log has {defects.Count} DVIR defect row(s), not 1: its DVIR defect, {what}, wasn't written.");
            return defects[0];
        }

        /// <summary>The remarks written for the DVIRDefects2 row <paramref name="dvirDefectRowId"/>.</summary>
        static async Task<List<string>> RemarksOfAsync(DbConnection admin, string provider, Guid dvirDefectRowId) => (await admin.QueryAsync<string>(new CommandDefinition(
            $"SELECT {Quote(provider, "Remark")} FROM {TableName(provider, "DVIRDefectRemarks2")} WHERE {Quote(provider, "DVIRDefectId")} = @DefectId;", new { DefectId = dvirDefectRowId }, cancellationToken: Token))).ToList();

        /// <summary>The test's Geotab device.</summary>
        static Device DeviceOf()
        {
            var device = Device.FromSerialNumber("G94238000001");
            device.Id = Id.Create(DeviceId);
            device.Name = DeviceName;
            device.ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
            device.ActiveTo = new DateTime(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            device.Groups = [];
            return device;
        }

        /// <summary>
        /// The test's defect list, with one part, which has the test's defect and, if <paramref name="laterDefectGuids"/>
        /// names any, those defects too.
        /// </summary>
        static Defect DefectListOf(params Guid[] laterDefectGuids)
        {
            var partDefects = new List<Group> { new Defect { Id = Id.Create(DefectGuid), Name = "dvir defect list 42380 defect", Severity = DefectSeverity.Critical, Children = [] } };
            partDefects.AddRange(laterDefectGuids.Select(guid => new Defect { Id = Id.Create(guid), Name = $"dvir defect list later defect {guid}", Severity = DefectSeverity.Normal, Children = [] }));
            return new Defect
            {
                Id = Id.Create(DefectListGuid),
                Name = "dvir defect list 42380 list",
                AssetType = DefectAssetType.Device,
                Children =
                [
                    new Defect
                    {
                        Id = Id.Create(PartGuid),
                        Name = "dvir defect list 42380 part",
                        Children = partDefects,
                    },
                ],
            };
        }

        /// <summary>
        /// The test's DVIR log, on its device, with one DVIR defect on the defect list's defect, which has one remark. It names
        /// no driver or user, so it needs no Users2 row.
        /// </summary>
        static DVIRLog DVIRLogOf() => DVIRLogOf(DVIRLogGuid, DVIRDefectGuid, DefectGuid, RemarkGuid, RemarkText);

        /// <summary>
        /// A DVIR log on the test's device, with one DVIR defect on the defect <paramref name="defectGuid"/>, which has one
        /// remark. It names no driver or user, so it needs no Users2 row.
        /// </summary>
        static DVIRLog DVIRLogOf(Guid dvirLogGuid, Guid dvirDefectGuid, Guid defectGuid, Guid remarkGuid, string remarkText) => new()
        {
            Id = Id.Create(dvirLogGuid),
            Device = DeviceOf(),
            DateTime = ReadPlanScenario.At(3, 30),
            Version = 1,
            IsSafeToOperate = false,
            DriverRemark = "dvir defect list 42380",
            DVIRDefects =
            [
                new DVIRDefect
                {
                    Id = Id.Create(dvirDefectGuid),
                    Defect = new Defect { Id = Id.Create(defectGuid) },
                    RepairStatus = RepairStatusType.NotRepaired,
                    DefectRemarks =
                    [
                        new DefectRemark
                        {
                            Id = Id.Create(remarkGuid),
                            DateTime = ReadPlanScenario.At(3, 31),
                            Remark = remarkText,
                        },
                    ],
                },
            ],
        };

        static Task<long> LastIdAsync(DbConnection admin, string provider, string gcapTable) => admin.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COALESCE(MAX({Quote(provider, "id")}), 0) FROM {GcapTableName(provider, gcapTable)};", cancellationToken: Token));

        // The test's device and every row the DVIR log service wrote for it, in an order the foreign keys allow: the DVIR
        // defects' remarks and the DVIR defects, which have no DeviceId, through their logs; then the logs and the device.
        static Task DeleteTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var logs = $"SELECT {Q("id")} FROM {TableName(provider, "DVIRLogs2")} WHERE {Q("DeviceId")} = @Device";
            var defects = $"SELECT {Q("id")} FROM {TableName(provider, "DVIRDefects2")} WHERE {Q("DVIRLogId")} IN ({logs})";
            var text = $"DELETE FROM {TableName(provider, "DVIRDefectRemarks2")} WHERE {Q("DVIRDefectId")} IN ({defects}); DELETE FROM {TableName(provider, "DVIRDefects2")} WHERE {Q("DVIRLogId")} IN ({logs}); "
                + $"DELETE FROM {TableName(provider, "DVIRLogs2")} WHERE {Q("DeviceId")} = @Device; DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} = @Device;";
            return admin.ExecuteAsync(new CommandDefinition(text, new { Device = DeviceId }, cancellationToken: CancellationToken.None));
        }
    }
}
