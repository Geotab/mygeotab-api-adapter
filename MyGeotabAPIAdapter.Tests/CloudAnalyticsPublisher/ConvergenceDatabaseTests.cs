using Dapper;
using Geotab.Checkmate.ObjectModel;
using Geotab.Checkmate.ObjectModel.Charging;
using Geotab.Checkmate.ObjectModel.Engine;
using Geotab.Checkmate.ObjectModel.Exceptions;
using Geotab.Checkmate.ObjectModel.Fuel;
using Geotab.Drawing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Services;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;
using static MyGeotabAPIAdapter.Tests.ConvergenceWorld;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Convergence on a scratch adapter database, opt-in per engine: the adapter's own services write, as they run in
    /// production but fed by the test, with the batch manifest on, and the publisher publishes every table to a local
    /// folder. The dedupe of everything published must equal the database, table by table (<see cref="ConvergenceCheck"/>).
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class ConvergenceDatabaseTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "gcap-convergence-db-tests", Guid.NewGuid().ToString("N")[..8]);

        internal static ConvergenceScope TestDevices => ConvergenceScope.Range("DeviceId", Device(1), Device(DeviceCount));

        public void Dispose()
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        /// <summary>
        /// Classes A and L: every insert-only feed (LogRecords2, StatusData2, FaultData2, BinaryData2, AuditLogs2) in
        /// batches through its own processor, and the status and fault data located afterwards by the location services,
        /// their intents settled. Before the first publish, the manifest's counts equal the rows the batches wrote, and
        /// name neither the unlocated location rows nor EntityMetadata2. Each table's rows converge, the location tables'
        /// located rows among them, and each stream file matches its declaration and its log event
        /// (<see cref="PublishedFilesCheck"/>).
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassesAAndL_EveryStreamThroughItsService_Converges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);

            // Two batches of log records, a minute apart, on two devices; the status and fault data fall between them.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 11).Concat(LogRecords(2, 0, 11)));
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 11, 5));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2), StatusDataAt(1, 1, 5), StatusDataAt(2, 1, 12)]);
            await world.FeedAsync<FaultDataProcessor2, FaultData>([FaultDataAt(0, 2, 3), FaultDataAt(1, 2, 7)]);
            await world.FeedAsync<BinaryDataProcessor2, Geotab.Checkmate.ObjectModel.BinaryData>([BinaryDataAt(0, 1, 4, []), BinaryDataAt(1, 1, 6, [0x00, 0x7f, 0xff])]);
            await world.FeedAsync<AuditLogProcessor2, Audit>([AuditAt(0, "gcap convergence one"), AuditAt(1, "gcap convergence two")]);
            await world.AssertTheManifestCountsTheInsertOnlyRowsAsync();

            // Published before the location services run, so their intents come after the rows they locate.
            await world.PublishAsync();
            await world.StepAsync<StatusDataLocationService2>();
            await world.StepAsync<FaultDataLocationService2>();
            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();

            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 27);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 3);
            await world.AssertConvergedAsync(TableDeclarations.FaultData2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.BinaryData2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.AuditLogs2, ConvergenceScope.Range("Version", FirstAuditVersion, FirstAuditVersion + 99), 2);
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, 3);
            await world.AssertConvergedAsync(TableDeclarations.FaultDataLocations2, TestDevices, 2);
            PublishedFilesCheck.AssertFilesMatchTheirLog(world, Path.Combine(root, "reference"));
        }

        /// <summary>
        /// Class A with a device's single late row: a batch of log records within a minute of one another on one device,
        /// and one row of another device six hours older. The batch's locator reads the window, and gives the other device
        /// a range from that row's key to itself, which the read plan must still read. The row converges with the rest.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassA_ADevicesSingleLateRow_IsRead_AndConverges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            var late = LogRecords(2, 0, 1).Single();
            late.DateTime = ReadPlanScenario.Day.AddHours(-6);
            var batch = LogRecords(1, 0, 11).Append(late).ToList();
            var choice = GcapLocatorChooser.ChooseForDeviceFeed(GcapStreamCatalog.GetByTableName("LogRecords2"), batch.Take(11).Select(record => (Device(1), record.DateTime.Value)).Append((Device(2), late.DateTime.Value)).ToList());
            Assert.Equal([new GcapDeviceRange(Device(2), late.DateTime.Value, late.DateTime.Value)], choice.Locator.DeviceRanges);

            await world.FeedAsync<LogRecordProcessor2, LogRecord>(batch);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 12);
        }

        /// <summary>
        /// Class R: every reference table through its own processor. The world's devices and diagnostic come first, then
        /// groups, users, a rule, a zone type and a zone, published; then changes in place (a device, a user, the
        /// diagnostic and the zone), published apart; then refreshes of the groups and users, one group changed and one of
        /// each left out, which the merges mark deleted (never the scripts' sentinel rows). Each table converges whole.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassR_EveryReferenceTableThroughItsService_Converges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);

            world.Adapter.Cacher<Group>().Stage([GroupOf(1, 255), GroupOf(2, 128)]);
            await world.StepAsync<GroupProcessor2>();
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true), UserOf(2, isDriver: false)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
            await world.StepAsync<RuleProcessor2>();
            world.Adapter.Cacher<ZoneType>().Stage([ZoneTypeOf(1)]);
            await world.StepAsync<ZoneTypeProcessor2>();
            world.Adapter.Cacher<Zone>().Stage([ZoneOf(1, version: 1)]);
            await world.StepAsync<ZoneProcessor2>();
            await world.PublishAsync();

            // Changes in place.
            world.Adapter.Cacher<Geotab.Checkmate.ObjectModel.Device>().Stage([DeviceOf(1, "gcap convergence renamed")]);
            await world.StepAsync<DeviceProcessor2>();
            world.Adapter.Cacher<User>().Stage([UserOf(2, isDriver: false, lastName: "Renamed")]);
            await world.StepAsync<UserProcessor2>();
            var diagnostic = TestDiagnostic;
            diagnostic.Name = "gcap convergence renamed";
            world.Adapter.Cacher<Diagnostic>().Stage([diagnostic]);
            await world.StepAsync<DiagnosticProcessor2>();
            world.Adapter.Cacher<Zone>().Stage([ZoneOf(1, version: 2)]);
            await world.StepAsync<ZoneProcessor2>();
            await world.PublishAsync();

            // Refreshes, each the whole set as MyGeotab returns it: the rows left out are marked deleted.
            world.Adapter.Cacher<Group>().Stage([GroupOf(1, 64)], refresh: true);
            await world.StepAsync<GroupProcessor2>();
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)], refresh: true);
            await world.StepAsync<UserProcessor2>();
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            // The changes reached the database, so the check below compares them.
            Assert.Equal(1, await world.CountAsync("Devices2", "Name", "gcap convergence renamed"));
            Assert.Equal(1, await world.CountAsync("Users2", "LastName", "Renamed"));
            Assert.Equal(1, await world.CountAsync("Diagnostics2", "DiagnosticName", "gcap convergence renamed"));
            Assert.Equal(1, await world.CountAsync("Zones2", "Version", 2L));
            Assert.True(await world.CountAsync("Users2", "EntityStatus", 0) >= 1, "The users' refresh marked no row deleted.");
            Assert.True(await world.CountAsync("Groups2", "EntityStatus", 0) >= 1, "The groups' refresh marked no row deleted.");

            await world.AssertConvergedAsync(TableDeclarations.Devices2, ConvergenceScope.WholeTable, DeviceCount);
            await world.AssertConvergedAsync(TableDeclarations.Diagnostics2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.Groups2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.Rules2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.ZoneTypes2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.Zones2, ConvergenceScope.WholeTable, 1);
        }

        internal static IEnumerable<LogRecord> LogRecords(int device, int fromMinute, int count) => Enumerable.Range(fromMinute, count).Select(minute => new LogRecord
        {
            Id = Id.Create(FirstRowId + device * 1_000 + minute),
            Device = DeviceOf(device),
            DateTime = ReadPlanScenario.At(1, minute),
            Latitude = 43.5 + device + minute / 1000.0,
            Longitude = -79.6 - minute / 1000.0,
            Speed = 40 + minute,
        });

        internal static StatusData StatusDataAt(int index, int device, int minute) => new()
        {
            Id = Id.Create(FirstStatusDataId + index),
            Device = DeviceOf(device),
            Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) },
            DateTime = ReadPlanScenario.At(1, minute).AddSeconds(30),
            Data = 1500 + index,
        };

        static FaultData FaultDataAt(int index, int device, int minute) => new()
        {
            Id = Id.Create(FirstFaultDataId + index),
            Device = DeviceOf(device),
            Diagnostic = new DataDiagnostic { Id = Id.Create(DiagnosticGuid) },
            DateTime = ReadPlanScenario.At(1, minute).AddSeconds(15),
            FaultState = FaultState.Active,
            Count = index + 1,
            AmberWarningLamp = index == 0,
            MalfunctionLamp = false,
            ProtectWarningLamp = false,
            RedStopLamp = index == 1,
        };

        static Geotab.Checkmate.ObjectModel.BinaryData BinaryDataAt(int index, int device, int minute, byte[] data) =>
            new(Id.Create(new Guid($"77000000-0000-0000-0000-{index + 1:D12}")), data, BinaryDataType.ThirdPartyData, DeviceOf(device), ReadPlanScenario.At(1, minute), NoController.Value)
            {
                Version = index + 1,
            };

        /// <summary>
        /// A class R refresh whose merge runs longer than a second. The users' refresh changes user 1 and leaves out user 3;
        /// its merge waits two and a half seconds on a row lock the test holds on user 1's row, after the processor has read
        /// the refresh's start from the database. So the soft delete that follows the upsert is stamped (by GETUTCDATE() on
        /// SQL Server, rounded to its 1/300 s, and clock_timestamp() on PostgreSQL) more than a second after the start, and
        /// after every staged row's stamp: only the entry's bracket, from a second before the start to a second after the
        /// entry's own insert, holds it. The deleted row lies inside it, and Users2 converges with it marked deleted.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AReferenceRefreshLongerThanASecond_StampsItsSoftDeletesInsideItsBracket_AndConverges(string provider)
        {
            var token = TestContext.Current.CancellationToken;
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true), UserOf(2, isDriver: false), UserOf(3, isDriver: false)]);
            await world.StepAsync<UserProcessor2>();
            await world.PublishAsync();

            // User 1's row, locked by its key from a second connection.
            string Q(string name) => Quote(provider, name);
            var users = TableName(provider, "Users2");
            var userId = await world.Admin.ExecuteScalarAsync<long>($"SELECT {Q("id")} FROM {users} WHERE {Q("GeotabId")} = @GeotabId;", new { GeotabId = UserOf(1, isDriver: true).Id.ToString() });
            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var hold = await holder.BeginTransactionAsync(token);
            await holder.ExecuteAsync(provider == "SQLServer"
                ? $"SELECT {Q("id")} FROM {users} WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE {Q("id")} = @Id;"
                : $"SELECT {Q("id")} FROM {users} WHERE {Q("id")} = @Id FOR UPDATE;", new { Id = userId }, hold);
            var holderSession = await holder.ExecuteScalarAsync<int>(provider == "SQLServer" ? "SELECT @@SPID;" : "SELECT pg_backend_pid();", transaction: hold);

            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true, lastName: "Refreshed"), UserOf(2, isDriver: false)], refresh: true);
            var refresh = world.StepAsync<UserProcessor2>();
            Assert.True(await WaitUntilBlockedByAsync(world.Admin, provider, holderSession, refresh), $"{provider}: the refresh's merge never waited on the held row.");
            await Task.Delay(TimeSpan.FromSeconds(2.5), token);
            await hold.CommitAsync(token);
            await refresh;

            var entries = new List<ManifestEntry>();
            foreach (var id in await world.ReadManifestIdsAsync())
            {
                entries.Add(await world.Publisher.ReadManifestEntryAsync(id));
            }
            var entry = Assert.Single(entries, candidate => candidate.TableName == "Users2" && candidate.BracketMin != null);
            var deleted = Assert.Single(await world.Admin.QueryAsync<DateTime>($"SELECT {Q("RecordLastChangedUtc")} FROM {users} WHERE {Q("EntityStatus")} = 0 AND {Q("id")} >= 0;"));
            Assert.True(deleted >= entry.BracketMin && deleted <= entry.BracketMax, $"{provider}: the soft delete at {deleted:O} lies outside the bracket {entry.BracketMin:O}..{entry.BracketMax:O}.");
            Assert.True(deleted > entry.BracketMin.Value.AddSeconds(2), $"{provider}: the soft delete at {deleted:O} came within a second of the refresh's start ({entry.BracketMin.Value.AddSeconds(1):O}): the merge didn't run long.");
            Assert.True(deleted > entry.StampMax, $"{provider}: the staged rows' stamps reach the soft delete ({entry.StampMax:O}), so they, not the bracket, would take it.");

            await world.PublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.Equal(1, await world.CountAsync("Users2", "LastName", "Refreshed"));
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 3);
        }

        /// <summary>
        /// A class R batch failing between its manifest write and its commit, on each connection, and a location intent
        /// committed before its update. The user service is held at its tracking update (on the bulk connection) by a lock
        /// the test holds on its tracking row, after the merge and its entry were written on the base connection: the entry
        /// isn't visible yet. Then the base session is ended (its commit fails), and in a second batch the bulk session (its
        /// tracking update fails): each time the unit of work rolls back the merge with its entry, and the service's own
        /// retry merges again (on SQL Server, a killed statement's error 596 isn't retried: that iteration fails, rolled
        /// back, and the next merges), so each batch leaves one entry. A location update held on a row lock finds its
        /// intent already committed and visible. Everything converges.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ABatchFailingBeforeItsCommit_RollsBackItsEntry_AndALocationIntentIsCommittedFirst(string provider)
        {
            var token = TestContext.Current.CancellationToken;
            var sqlServer = provider == "SQLServer";
            string Q(string name) => Quote(provider, name);
            string Gcap(string table) => sqlServer ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true), UserOf(2, isDriver: false)]);
            await world.StepAsync<UserProcessor2>();
            // Log records around the status data, which the location service locates them from.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 11));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2), StatusDataAt(1, 1, 5)]);
            await world.PublishAsync();

            // The manifest's Users2 entries the admin can see: on SQL Server past rows another transaction holds.
            Task<long> VisibleUserEntriesAsync() => world.Admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {Gcap("BatchManifest")}{(sqlServer ? " WITH (READPAST)" : string.Empty)} WHERE {Q("TableName")} = 'Users2';");
            var trackingId = await world.Admin.ExecuteScalarAsync<long>($"SELECT {Q("id")} FROM {TableName(provider, "OServiceTracking2")} WHERE {Q("ServiceId")} = 'UserProcessor2';");
            // Each refresh renames one user and keeps the other, which a refresh leaving it out would soft-delete.
            await FailABatchBeforeItsCommitAsync(world, provider, () => [UserOf(1, isDriver: true, lastName: "Retried once"), UserOf(2, isDriver: false)], "Retried once", trackingId, VisibleUserEntriesAsync, endBase: true);
            await FailABatchBeforeItsCommitAsync(world, provider, () => [UserOf(1, isDriver: true, lastName: "Retried once"), UserOf(2, isDriver: false, lastName: "Retried twice")], "Retried twice", trackingId, VisibleUserEntriesAsync, endBase: false);

            // The location update held on the status data's location row: its intent is committed already.
            var locations = TableName(provider, "StatusDataLocations2");
            await using (var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider))
            {
                await using var hold = await holder.BeginTransactionAsync(token);
                await holder.ExecuteAsync(sqlServer
                    ? $"SELECT {Q("id")} FROM {locations} WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE {Q("id")} = @Id;"
                    : $"SELECT {Q("id")} FROM {locations} WHERE {Q("id")} = @Id FOR UPDATE;", new { Id = FirstStatusDataId }, hold);
                var holderSession = await holder.ExecuteScalarAsync<int>(sqlServer ? "SELECT @@SPID;" : "SELECT pg_backend_pid();", transaction: hold);
                var locating = world.StepAsync<StatusDataLocationService2>();
                Assert.True(await WaitUntilBlockedByAsync(world.Admin, provider, holderSession, locating), $"{provider}: the location update never waited on the held row.");
                var intent = await world.Admin.ExecuteScalarAsync<long>($"SELECT COALESCE(SUM({Q("RecordCount")}), 0) FROM {Gcap("BatchManifest")} WHERE {Q("TableName")} = 'StatusDataLocations2' AND {Q("EntryKind")} = @Kind;", new { Kind = GcapManifestEntry.LocationIntentEntryKind });
                Assert.True(intent == 2, $"{provider}: while the update is held, the committed intents count {intent} row(s), not the 2 it locates.");
                Assert.Equal(0, await world.CountAsync("StatusDataLocations2", "LongLatProcessed", true));
                await hold.CommitAsync(token);
                await locating;
            }

            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.Equal(1, await world.CountAsync("Users2", "LastName", "Retried once"));
            Assert.Equal(1, await world.CountAsync("Users2", "LastName", "Retried twice"));
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, 2);
        }

        // Stages the refresh, which names one user lastName, holds the user service's tracking row, steps the service and,
        // once it waits there with its merge and entry written but uncommitted, ends its base or its bulk session; then
        // lets it go. The batch leaves exactly one entry, the retry's.
        static async Task FailABatchBeforeItsCommitAsync(ConvergenceWorld world, string provider, Func<User[]> refresh, string lastName, long trackingId, Func<Task<long>> visibleEntries, bool endBase)
        {
            var token = TestContext.Current.CancellationToken;
            var sqlServer = provider == "SQLServer";
            string Q(string name) => Quote(provider, name);
            var before = await visibleEntries();
            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var hold = await holder.BeginTransactionAsync(token);
            var tracking = TableName(provider, "OServiceTracking2");
            await holder.ExecuteAsync(sqlServer
                ? $"SELECT {Q("id")} FROM {tracking} WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE {Q("id")} = @Id;"
                : $"SELECT {Q("id")} FROM {tracking} WHERE {Q("id")} = @Id FOR UPDATE;", new { Id = trackingId }, hold);
            var holderSession = await holder.ExecuteScalarAsync<int>(sqlServer ? "SELECT @@SPID;" : "SELECT pg_backend_pid();", transaction: hold);

            world.Adapter.Cacher<User>().Stage(refresh());
            var step = world.StepAsync<UserProcessor2>();
            Assert.True(await WaitUntilBlockedByAsync(world.Admin, provider, holderSession, step), $"{provider}: the user service never waited at its tracking update.");

            // The base session holds the uncommitted entry; the bulk session waits on the tracking row.
            var baseSessions = (await world.Admin.QueryAsync<int>(sqlServer
                ? "SELECT DISTINCT request_session_id FROM sys.dm_tran_locks WHERE resource_database_id = DB_ID() AND resource_type = 'OBJECT' AND resource_associated_entity_id = OBJECT_ID(N'gcap.BatchManifest') AND request_mode IN (N'IX', N'X') AND request_session_id <> @@SPID;"
                : "SELECT DISTINCT pid FROM pg_locks WHERE relation = 'gcap.\"BatchManifest\"'::regclass AND mode = 'RowExclusiveLock' AND pid <> pg_backend_pid();")).ToList();
            var baseSession = Assert.Single(baseSessions);
            var bulkSession = Assert.Single(await world.Admin.QueryAsync<int>(sqlServer
                ? "SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @Holder;"
                : "SELECT pid FROM pg_stat_activity WHERE @Holder = ANY(pg_blocking_pids(pid));", new { Holder = holderSession }));
            Assert.NotEqual(baseSession, bulkSession);
            Assert.True(await visibleEntries() == before, $"{provider}: the batch's entry is visible before its commit.");

            var ended = endBase ? baseSession : bulkSession;
            // The session by its id and its start: SQL Server gives a freed id to the next session that opens, the adapter's
            // retry's or another test's, and a session id alone would seem never to end.
            var started = await world.Admin.ExecuteScalarAsync<DateTime>(sqlServer ? "SELECT login_time FROM sys.dm_exec_sessions WHERE session_id = @Session;" : "SELECT backend_start FROM pg_stat_activity WHERE pid = @Session;", new { Session = ended });
            Task<int> StillThereAsync() => world.Admin.ExecuteScalarAsync<int>(sqlServer
                ? "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE session_id = @Session AND login_time = @Started;"
                : "SELECT COUNT(*) FROM pg_stat_activity WHERE pid = @Session AND backend_start = @Started;", new { Session = ended, Started = started });
            Assert.True(await StillThereAsync() == 1, $"{provider}: session {ended} isn't found by its id and start {started:O}.");
            await world.Admin.ExecuteAsync(sqlServer ? $"KILL {ended};" : "SELECT pg_terminate_backend(@Session);", new { Session = ended });
            for (var attempt = 0; await StillThereAsync() != 0; attempt++)
            {
                Assert.True(attempt < 300, $"{provider}: session {ended}, started {started:O}, didn't end.");
                await Task.Delay(100, token);
            }
            await hold.CommitAsync(token);
            try
            {
                await step;
            }
            catch (InvalidOperationException failed) when (sqlServer && failed.Message.Contains("kill state", StringComparison.Ordinal))
            {
                // SQL Server ends a statement it kills with error 596, which the adapter's retry doesn't take for a lost
                // connection: the iteration fails with its unit of work rolled back, entry and all, and the service's
                // next iteration merges the batch again.
                Assert.True(await visibleEntries() == before, $"{provider}: the failed iteration left {await visibleEntries() - before} entries.");
                Assert.Equal(0, await world.CountAsync("Users2", "LastName", lastName));
                world.Adapter.Cacher<User>().Stage(refresh());
                await world.StepAsync<UserProcessor2>();
            }

            Assert.True(await visibleEntries() == before + 1, $"{provider}: the batch left {await visibleEntries() - before} entries, not the retry's one.");
            Assert.Equal(1, await world.CountAsync("Users2", "LastName", lastName));
        }

        // Whether a session waits on a lock the holder's session holds, polled for up to 30 seconds or until the task given
        // is done.
        internal static async Task<bool> WaitUntilBlockedByAsync(System.Data.Common.DbConnection admin, string provider, int holderSession, Task until)
        {
            var sql = provider == "SQLServer"
                ? "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @Holder;"
                : "SELECT COUNT(*) FROM pg_stat_activity WHERE @Holder = ANY(pg_blocking_pids(pid));";
            for (var attempt = 0; attempt < 300 && until.IsCompleted == false; attempt++)
            {
                if (await admin.ExecuteScalarAsync<int>(sql, new { Holder = holderSession }) > 0)
                {
                    return true;
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            return false;
        }

        /// <summary>
        /// Class U: every table the adapter merges, through its own processor. Each row is inserted and published, then
        /// changed in place and published again: trips (one updated, one marked deleted, and one recalculated into a new key
        /// while the old row stays), a DVIR log with a defect and its remark (the defect repaired, a remark added), exception
        /// events (one invalidated, one dismissed), duty status logs (one made inactive), and a charge event, a driver change,
        /// a fuel and energy record and a shipment log, each at a new version. Each table converges, the DVIR defects and
        /// remarks whole, since they have no device.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassU_EveryMergedTableThroughItsService_Converges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);

            // The driver and the rule the rows name, through their own services, and the defect list MyGeotab holds.
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
            await world.StepAsync<RuleProcessor2>();
            world.Adapter.DefectLists.Add(DefectListOf());

            await world.FeedAsync<TripProcessor2, Trip>([TripOf(1, 1, 0, 10), TripOf(2, 2, 0, 20)]);
            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(1, repaired: false)]);
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(1, ExceptionEventStateValid.Value, 1), ExceptionEventOf(2, ExceptionEventStateValid.Value, 1)]);
            await world.FeedAsync<DutyStatusLogProcessor2, DutyStatusLog>([DutyStatusLogOf(1, DutyStatusState.Active, 1), DutyStatusLogOf(2, DutyStatusState.Active, 1)]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(1)]);
            await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.Driver, 1)]);
            await world.FeedAsync<FuelAndEnergyUsedProcessor2, FuelAndEnergyUsed>([FuelAndEnergyUsedOf(1)]);
            await world.FeedAsync<ShipmentLogProcessor2, ShipmentLog>([ShipmentLogOf("gcap convergence one", 1)]);
            await world.PublishAsync();

            // Changes in place. A trip's update comes under a new id; a recalculated trip starts at a new time.
            await world.FeedAsync<TripProcessor2, Trip>([TripOf(3, 1, 0, 11), TripOf(4, 2, 0, 20, deleted: true), TripOf(5, 1, 1, 9)]);
            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(2, repaired: true)]);
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(1, ExceptionEventStateInvalid.Value, 2), ExceptionEventOf(2, ExceptionEventStateDismissed.Value, 2)]);
            await world.FeedAsync<DutyStatusLogProcessor2, DutyStatusLog>([DutyStatusLogOf(2, DutyStatusState.Inactive, 2)]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(2)]);
            await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.DriverKey, 2)]);
            await world.FeedAsync<FuelAndEnergyUsedProcessor2, FuelAndEnergyUsed>([FuelAndEnergyUsedOf(2)]);
            await world.FeedAsync<ShipmentLogProcessor2, ShipmentLog>([ShipmentLogOf("gcap convergence two", 2)]);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            // The changes reached the database, so the check below compares them.
            Assert.Equal(2, await world.CountAsync("Trips2", "DeviceId", Device(1)));
            Assert.Equal(1, await world.CountAsync("Trips2", "DeletedDateTime", ReadPlanScenario.At(4, 0)));
            Assert.Equal(1, await world.CountAsync("DVIRLogs2", "Version", 2L));
            Assert.Equal(1, await world.CountAsync("DVIRDefects2", "RepairStatusId", (short)RepairStatusType.Repaired));
            Assert.Equal(1, await world.CountAsync("ExceptionEvents2", "State", ExceptionEventStateInvalid.Value.Key));
            Assert.Equal(1, await world.CountAsync("ExceptionEvents2", "State", ExceptionEventStateDismissed.Value.Key));
            Assert.Equal(2, await world.CountNotNullAsync("ExceptionEvents2", "RuleId"));
            Assert.Equal(1, await world.CountNotNullAsync("DVIRDefects2", "DefectSeverityId"));
            Assert.Equal(1, await world.CountAsync("DutyStatusLogs2", "State", nameof(DutyStatusState.Inactive)));
            Assert.Equal(1, await world.CountAsync("ChargeEvents2", "Version", 2L));
            Assert.Equal(1, await world.CountAsync("DriverChanges2", "Version", 2L));
            Assert.Equal(1, await world.CountAsync("FuelAndEnergyUsed2", "Version", 2L));
            Assert.Equal(1, await world.CountAsync("ShipmentLogs2", "Commodity", "gcap convergence two"));

            await world.AssertConvergedAsync(TableDeclarations.Trips2, TestDevices, 3);
            await world.AssertConvergedAsync(TableDeclarations.DVIRLogs2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefects2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefectRemarks2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.ExceptionEvents2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.DutyStatusLogs2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.ChargeEvents2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DriverChanges2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.FuelAndEnergyUsed2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.ShipmentLogs2, TestDevices, 1);
            PublishedFilesCheck.AssertFilesMatchTheirLog(world, Path.Combine(root, "reference"));
        }

        /// <summary>
        /// Class U, a filled-in RuleId: an exception event fed before its rule reaches Rules2 is saved and published with a
        /// null RuleId. Once RuleProcessor2 has written the rule, the next batch of exception events fills that event's
        /// RuleId in, and that batch's manifest row covers it although its own events lie hours later, so the publisher
        /// publishes the event again: ExceptionEvents2 converges with both RuleIds set.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassU_AnExceptionEventsRuleIdFilledInLater_IsPublishedAgain(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
            await world.StepAsync<RuleProcessor2>();

            // Rule 2 was created after the Rule cache's last update, so it isn't in Rules2 yet.
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(1, ExceptionEventStateValid.Value, 1, rule: 2)]);
            await world.PublishAsync();
            Assert.Equal(0, await world.CountNotNullAsync("ExceptionEvents2", "RuleId"));

            // The next Rule cache update writes rule 2; the next batch holds another event, of rule 1, three hours later.
            world.Adapter.Cacher<Rule>().Stage([RuleOf(2)]);
            await world.StepAsync<RuleProcessor2>();
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(2, ExceptionEventStateValid.Value, 1, hour: 6)]);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            Assert.Equal(2, await world.CountNotNullAsync("ExceptionEvents2", "RuleId"));
            await world.AssertConvergedAsync(TableDeclarations.ExceptionEvents2, TestDevices, 2);
        }

        /// <summary>
        /// Class S: every table the publisher exports whole, as of its last snapshot. A driver's duty status availability,
        /// which its service reads from MyGeotab, and two devices' status, fed to their service, are written and
        /// snapshotted at the first start; then one device's status and the availability change, and the next snapshots
        /// take them. The world's diagnostic id and the scripts' defect severities and repair statuses come along
        /// unchanged. Each table converges whole.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ClassS_EveryTableExportedWhole_ConvergesAsOfItsLastSnapshot(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);

            // The availability service asks only for drivers active in the last 30 days of the wall clock.
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true, lastAccess: DateTime.UtcNow.Date.AddDays(-1))]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.DutyStatusAvailabilities[TestDriver.Id] = AvailabilityOf(drivingHours: 8);
            await world.StepAsync<DutyStatusAvailabilityProcessor2>();
            await world.FeedAsync<DeviceStatusInfoProcessor2, DeviceStatusInfo>([StatusInfoOf(1, 40), StatusInfoOf(2, 0)]);
            await world.PublishAsync();

            // Changes, then the next snapshots. The availability service reads MyGeotab again once its interval has passed.
            await world.FeedAsync<DeviceStatusInfoProcessor2, DeviceStatusInfo>([StatusInfoOf(1, 55)]);
            world.Adapter.DutyStatusAvailabilities[TestDriver.Id] = AvailabilityOf(drivingHours: 6);
            await Task.Delay(TimeSpan.FromSeconds(DutyStatusAvailabilityIntervalSeconds + 0.5), TestContext.Current.CancellationToken);
            await world.StepAsync<DutyStatusAvailabilityProcessor2>();
            await world.SnapshotAndPublishAsync();
            await world.AssertNothingPendingAsync();

            // The changes reached the database, so the check below compares them.
            Assert.Equal(1, await world.CountAsync("DeviceStatusInfo2", "Speed", 55f));
            Assert.Equal(1, await world.CountAsync("DutyStatusAvailabilities2", "DrivingTicks", TimeSpan.FromHours(6).Ticks));

            await world.AssertConvergedAsync(TableDeclarations.DeviceStatusInfo2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.DutyStatusAvailabilities2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.DiagnosticIds2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.DefectSeverities2, ConvergenceScope.WholeTable, 3);
            await world.AssertConvergedAsync(TableDeclarations.RepairStatuses2, ConvergenceScope.WholeTable, 3);
        }

        /// <summary>
        /// The movers: each table whose merge moves a row when its partition time changes, its row moved after it was
        /// published, through its own processor. A charge event, a duty status log, an exception event, a fuel and energy
        /// record, a shipment log, and a DVIR log with its defect and remark are each fed again under their ids two hours
        /// later; each merge deletes the row and inserts it again at its new time. In the lake the newer version wins per
        /// key and the older one stays, at its old time; each table converges. DriverChanges2's mover is in
        /// <see cref="LongConvergenceDatabaseTests"/>.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Movers_ARowMovedAfterItWasPublished_ConvergesWithBothVersionsInTheLake(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
            await world.StepAsync<RuleProcessor2>();
            world.Adapter.DefectLists.Add(DefectListOf());

            await FeedMoversAsync(world, version: 1, hour: 3);
            await world.PublishAsync();
            await FeedMoversAsync(world, version: 2, hour: 5);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            // Each row moved: the table's one row, at its new time.
            foreach (var (table, column, time) in new (string, string, DateTime)[]
            {
                ("ChargeEvents2", "StartTime", ReadPlanScenario.At(5, 50)), ("DutyStatusLogs2", "DateTime", ReadPlanScenario.At(5, 21)),
                ("ExceptionEvents2", "ActiveFrom", ReadPlanScenario.At(5, 10)), ("FuelAndEnergyUsed2", "DateTime", ReadPlanScenario.At(5, 55)),
                ("ShipmentLogs2", "DateTime", ReadPlanScenario.At(5, 15)), ("DVIRLogs2", "DateTime", ReadPlanScenario.At(5, 30)),
                ("DVIRDefects2", "DVIRLogDateTime", ReadPlanScenario.At(5, 30)), ("DVIRDefectRemarks2", "DVIRLogDateTime", ReadPlanScenario.At(5, 30)),
            })
            {
                Assert.True(await world.CountAsync(table, column, time) == 1, $"{provider} {table}: its row isn't at {time:O}.");
                Assert.True(await world.CountNotNullAsync(table, "id") == 1, $"{provider} {table}: the move left more than its one row.");
            }

            foreach (var table in new[]
            {
                TableDeclarations.ChargeEvents2, TableDeclarations.DutyStatusLogs2, TableDeclarations.ExceptionEvents2, TableDeclarations.FuelAndEnergyUsed2,
                TableDeclarations.ShipmentLogs2, TableDeclarations.DVIRLogs2, TableDeclarations.DVIRDefects2, TableDeclarations.DVIRDefectRemarks2,
            })
            {
                AssertBothVersionsInTheLake(world, table);
                await world.AssertConvergedAsync(table, ConvergenceScope.WholeTable, 1);
            }
        }

        /// <summary>
        /// DVIR's second re-attach path: the defect fed again under its id with a second log two hours later, so its
        /// DVIRLogDateTime changes and its merge moves it and re-attaches its remark under the new time. The remark, staged
        /// again unchanged, keeps the stamp the re-attach gave it, the staged defect's, and the stream's next read takes
        /// it; kept at its old stamp, it would be missed. Both versions of the defect and of the remark are in the lake, the
        /// newer winning; each table converges. (The first path, a moved log, is the movers' test.)
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Movers_ADefectMovedToAnotherLog_ReattachesItsRemark_AndConverges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.DefectLists.Add(DefectListOf());

            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(1, repaired: false)]);
            await world.PublishAsync();
            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(1, repaired: false, hour: 5, logNumber: 2)]);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            Assert.Equal(2, await world.CountNotNullAsync("DVIRLogs2", "id"));
            foreach (var table in new[] { "DVIRDefects2", "DVIRDefectRemarks2" })
            {
                Assert.True(await world.CountAsync(table, "DVIRLogDateTime", ReadPlanScenario.At(5, 30)) == 1, $"{provider} {table}: its row isn't under the second log's time.");
                Assert.True(await world.CountNotNullAsync(table, "id") == 1, $"{provider} {table}: the move left more than its one row.");
            }
            AssertBothVersionsInTheLake(world, TableDeclarations.DVIRDefects2);
            AssertBothVersionsInTheLake(world, TableDeclarations.DVIRDefectRemarks2);
            await world.AssertConvergedAsync(TableDeclarations.DVIRLogs2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefects2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefectRemarks2, ConvergenceScope.WholeTable, 1);
        }

        // The export's history: a month before the stream, in the partition before the scenario's own.
        static readonly DateTime September = new(2026, 9, 28, 10, 0, 0, DateTimeKind.Utc);
        static readonly DateTime October = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

        // The publisher's cadence in the seam test, and so its read budget at one row a second: a few rows a cycle.
        const int ExportStepSeconds = 4;

        /// <summary>
        /// The export seam: a first start exporting history written before the stream began, with batches landing during
        /// the export, a mover crossing its periods and a location update among them, and a restart part-way. The adapter
        /// writes September's and October's rows with the batch manifest off, then restarts with it on. The publisher
        /// starts with all history and reads a few rows a cycle; once every table's September is exported and October
        /// isn't, new log records arrive, the charge event moves from September to October, the status data is located,
        /// and the publisher restarts. It finishes, and each table converges: the export carried the history, the stream
        /// what changed, and the mover's newer version wins over both it and its older one.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheExportSeam_ChangesDuringTheExportAndARestart_Converges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root,
                adapterSettings: new Dictionary<string, string> { ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "false" },
                publisherSettings: new Dictionary<string, string>
                {
                    ["PublisherSettings:InitialExport:From"] = "All",
                    ["PublisherSettings:Runs:MaxRowsPerSecond"] = "1",
                    ["PublisherSettings:Files:MaxFileDelaySeconds"] = ExportStepSeconds.ToString(CultureInfo.InvariantCulture),
                });

            // History, unannounced: log records in September and October, a status data among October's, a charge event in
            // September. Then the adapter restarts with the switch on.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(SeptemberLogRecords(6).Concat(LogRecords(1, 0, 12)));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 5)]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(1, start: September.AddMinutes(50))]);
            await world.RestartAdapterAsync(new Dictionary<string, string> { ["AppSettings:CloudAnalyticsPublisher:EnableBatchManifest"] = "true" });

            // The first start, a few rows a cycle, until every table's September is exported and LogRecords2's October isn't.
            for (var step = 0; ; step++)
            {
                Assert.True(step < 200, "The export never reached October.");
                await world.PublishOneCycleAsync();
                var exports = (await world.Publisher.ReadUnfinishedRunsAsync()).Where(run => run.Kind == RunKind.Export).ToList();
                if (exports.Any(run => run.TableName == "LogRecords2") && exports.All(run => run.NextPeriodStart >= October))
                {
                    break;
                }
                world.Publisher.Clock.Advance(TimeSpan.FromSeconds(ExportStepSeconds));
            }
            Assert.Equal(1, LakeRows(world, TableDeclarations.ChargeEvents2, $"\"StartTime\" < {DuckDbTime(October)}"));

            // During the export: a batch, the mover crossing into the period not yet exported, a location update; then a
            // restart.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 12, 4));
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(2)]);
            await world.StepAsync<StatusDataLocationService2>();
            world.RestartPublisher();
            await FinishRunsAsync(world);
            // The location intent's hold passes; the snapshots it makes due take a few more cycles at this budget.
            world.Publisher.Clock.Advance(TimeSpan.FromMinutes(11));
            await FinishRunsAsync(world);
            await world.AssertNothingPendingAsync();

            Assert.Equal(1, await world.CountAsync("ChargeEvents2", "StartTime", ReadPlanScenario.At(3, 50)));
            Assert.True(LakeRows(world, TableDeclarations.LogRecords2, $"\"{PublisherColumns.Kind}\" = 'export' AND \"DateTime\" < {DuckDbTime(October)}") >= 6, "The export didn't carry September's log records.");
            AssertBothVersionsInTheLake(world, TableDeclarations.ChargeEvents2);
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 22);
            await world.AssertConvergedAsync(TableDeclarations.ChargeEvents2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, 1);
        }

        // Runs the publisher's cycles, its budget refilled between them, until one finds nothing to do and no run is left:
        // how many cycles that took.
        internal static async Task<int> FinishRunsAsync(ConvergenceWorld world)
        {
            for (var step = 0; ; step++)
            {
                Assert.True(step < 400, "The publisher's runs never finished.");
                if (await world.PublishOneCycleAsync() == CycleOutcome.NothingToDo && (await world.Publisher.ReadUnfinishedRunsAsync()).Count == 0)
                {
                    return step + 1;
                }
                world.Publisher.Clock.Advance(TimeSpan.FromSeconds(ExportStepSeconds));
            }
        }

        static IEnumerable<LogRecord> SeptemberLogRecords(int count) => Enumerable.Range(0, count).Select(minute => new LogRecord
        {
            Id = Id.Create(FirstRowId + 1_500 + minute),
            Device = DeviceOf(1),
            DateTime = September.AddMinutes(minute),
            Latitude = 43.4 + minute / 1000.0,
            Longitude = -79.7,
            Speed = 30 + minute,
        });

        // The rows of a table's published files that meet a DuckDB condition.
        internal static long LakeRows(ConvergenceWorld world, TableDeclaration table, string condition)
        {
            var files = ParquetReadBack.Literal(Path.Combine(world.Publisher.LocalRoot, table.TableName, "**", "*.parquet"));
            return Convert.ToInt64(ParquetReadBack.Query($"SELECT COUNT(*) FROM read_parquet({files}, hive_partitioning = false) WHERE {condition}").Single()[0], CultureInfo.InvariantCulture);
        }

        internal static string DuckDbTime(DateTime value) => $"TIMESTAMP '{value:yyyy-MM-dd HH:mm:ss}'";

        /// <summary>
        /// The manifest's rows leave it one of two ways. A cycle that crashes once it has applied, before it deletes the rows
        /// it consumed, leaves them, consumed; the next cycle deletes them, so the safety net never purges them. Batches
        /// nothing consumes for longer than the safety net allows are purged by it, the adapter's own purger, into a summary
        /// per table; the publisher repairs each, logs its gap, and each table converges.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheManifest_ACrashsRowsGoAtTheNextCycle_AndPurgedRowsAreRepaired_Converges(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            await world.PublishAsync();

            // A cycle crashes once it has applied: its cursor covers the batch, whose rows stay.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6));
            await world.CrashOneCycleAsync(FaultPoint.CycleApplied);
            var consumed = await world.ReadManifestIdsAsync();
            Assert.NotEmpty(consumed);
            Assert.True(await world.Publisher.ReadCursorAsync() >= consumed[^1], "The crashed cycle's cursor doesn't cover its batch.");
            await world.PublishAsync();
            Assert.Empty(await world.ReadManifestIdsAsync());

            // Batches nothing consumes for two days, past the safety net's one: it purges them, a summary per table, none
            // of them the crashed cycle's.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 6, 5).Concat(LogRecords(2, 0, 5)));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 8)]);
            var unconsumed = await world.ReadManifestIdsAsync();
            await world.AgeManifestAsync(days: 2);
            var summaries = await world.Adapter.ManifestPurger.PurgeExpiredAsync(1, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "LogRecords2", "StatusData2" }, summaries.Select(summary => summary.TableName).Order(StringComparer.Ordinal).ToArray());
            Assert.All(summaries, summary => Assert.True(summary.FirstManifestId >= unconsumed[0], $"The safety net purged {summary.TableName}'s row {summary.FirstManifestId}, which a cycle consumed."));
            Assert.Empty(await world.ReadManifestIdsAsync());

            await world.PublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.Equal(new[] { "LogRecords2", "StatusData2" }, world.Publisher.Query(OutputNames.PublicationLogFolder, $"SELECT table_name FROM read_parquet({{0}}) WHERE event = 'gap' AND reason = '{RunEvents.PurgeGapReason}' ORDER BY table_name").Select(row => (string)row[0]).ToArray());
            Assert.True(LakeRows(world, TableDeclarations.LogRecords2, $"\"{PublisherColumns.Kind}\" = 'repair'") >= 10, "The repair didn't carry the purged batch's log records.");
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 16);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 1);
        }

        internal const string BatchManifestSwitch = "AppSettings:CloudAnalyticsPublisher:EnableBatchManifest";

        // One batch on every stream, and a write by each reference service, which a writer gap's repair waits for: the
        // log records given, both devices' status and fault data, located, a binary data, an audit, a trip, a DVIR log, an
        // exception event, a duty status log, charge event 2 starting at chargeEventStart, a driver change, a fuel and
        // energy record and a shipment log; device 1 and the diagnostic renamed; groups, rules and users 1 and 2; zone type
        // and zone 1.
        static async Task WriteABatchOnEveryStreamAsync(ConvergenceWorld world, IEnumerable<LogRecord> logRecords, DateTime chargeEventStart)
        {
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(logRecords);
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(1, 1, 12)]);
            await world.FeedAsync<FaultDataProcessor2, FaultData>([FaultDataAt(1, 2, 13)]);
            await world.FeedAsync<BinaryDataProcessor2, Geotab.Checkmate.ObjectModel.BinaryData>([BinaryDataAt(0, 1, 4, [0x01])]);
            await world.FeedAsync<AuditLogProcessor2, Audit>([AuditAt(0, "gcap convergence gap")]);
            await world.StepAsync<StatusDataLocationService2>();
            await world.StepAsync<FaultDataLocationService2>();
            world.Adapter.DefectLists.Add(DefectListOf());
            await world.FeedAsync<TripProcessor2, Trip>([TripOf(1, 1, 0, 10)]);
            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(1, repaired: false)]);
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(1, ExceptionEventStateValid.Value, 1)]);
            await world.FeedAsync<DutyStatusLogProcessor2, DutyStatusLog>([DutyStatusLogOf(1, DutyStatusState.Active, 1)]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(2, start: chargeEventStart)]);
            await world.FeedAsync<DriverChangeProcessor2, DriverChange>([DriverChangeOf(DriverChangeType.Driver, 1)]);
            await world.FeedAsync<FuelAndEnergyUsedProcessor2, FuelAndEnergyUsed>([FuelAndEnergyUsedOf(1)]);
            await world.FeedAsync<ShipmentLogProcessor2, ShipmentLog>([ShipmentLogOf("gcap convergence gap", 1)]);
            world.Adapter.Cacher<Geotab.Checkmate.ObjectModel.Device>().Stage(Enumerable.Range(1, DeviceCount).Select(number => DeviceOf(number, number == 1 ? "gcap convergence renamed" : null)));
            await world.StepAsync<DeviceProcessor2>();
            var diagnostic = TestDiagnostic;
            diagnostic.Name = "gcap convergence renamed";
            world.Adapter.Cacher<Diagnostic>().Stage([diagnostic]);
            await world.StepAsync<DiagnosticProcessor2>();
            world.Adapter.Cacher<Group>().Stage([GroupOf(1, 255), GroupOf(2, 128)]);
            await world.StepAsync<GroupProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1), RuleOf(2)]);
            await world.StepAsync<RuleProcessor2>();
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true), UserOf(2, isDriver: false)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<ZoneType>().Stage([ZoneTypeOf(1)]);
            await world.StepAsync<ZoneTypeProcessor2>();
            world.Adapter.Cacher<Zone>().Stage([ZoneOf(1, version: 1)]);
            await world.StepAsync<ZoneProcessor2>();
        }

        /// <summary>
        /// Writer gaps: a copy of the adapter runs with the batch manifest's switch off, so each service's start writes its
        /// tracking row unannounced, and some write rows: log records, status and fault data, both located, a group and a
        /// charge event. Restarted with the switch on, the services record a writer gap for every streamed table, and the
        /// publisher registers a repair of each, which waits for its stream's next batch. One more batch on every stream
        /// releases them all; the repairs read the unannounced rows again, and every streamed table converges.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task WriterGaps_ACopyWithTheSwitchOff_IsRepairedOnceEachStreamWritesAgain_AndConverges(string provider)
        {
            // A writer gap's repair reads keys from the lookback, a day here, before its stamps, which come from the wall
            // clock; class A and L tables an hour of keys a statement. So the rows written with the switch off are keyed two
            // hours before the wall clock, whole minutes, rather than on the scenario's day.
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, publisherSettings: new Dictionary<string, string> { ["PublisherSettings:Repairs:RepairLookbackDays"] = "1" });
            var now = DateTime.UtcNow;
            var shift = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddHours(-2) - ReadPlanScenario.At(1, 0);
            world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
            await world.StepAsync<UserProcessor2>();
            world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
            await world.StepAsync<RuleProcessor2>();
            await world.PublishAsync();

            await world.RestartAdapterAsync(new Dictionary<string, string> { [BatchManifestSwitch] = "false" });
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 11).Concat(LogRecords(2, 0, 11)).Select(logRecord =>
            {
                logRecord.DateTime += shift;
                return logRecord;
            }));
            var statusData = StatusDataAt(0, 1, 2);
            statusData.DateTime += shift;
            await world.FeedAsync<StatusDataProcessor2, StatusData>([statusData]);
            var faultData = FaultDataAt(0, 2, 3);
            faultData.DateTime += shift;
            await world.FeedAsync<FaultDataProcessor2, FaultData>([faultData]);
            await world.StepAsync<StatusDataLocationService2>();
            await world.StepAsync<FaultDataLocationService2>();
            world.Adapter.Cacher<Group>().Stage([GroupOf(1, 255)]);
            await world.StepAsync<GroupProcessor2>();
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(1, start: ReadPlanScenario.At(1, 30) + shift)]);

            await world.RestartAdapterAsync(new Dictionary<string, string> { [BatchManifestSwitch] = "true" });
            var streamed = GcapStreamCatalog.Streams.Select(stream => stream.TableName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(streamed.Length, await world.Publisher.CountAsync("WriterGap"));

            // Each repair waits: its stream has used every id it has.
            await world.PublishAsync();
            var waiting = await world.Publisher.ReadUnfinishedRunsAsync();
            Assert.Equal(streamed, waiting.Select(run => run.TableName).Order(StringComparer.Ordinal).ToArray());
            Assert.All(waiting, run => Assert.Equal((RunReasons.WriterGap, RunState.Registered, 0L), (run.Reason, run.State, run.PositionTag)));

            // One more batch on every stream.
            await WriteABatchOnEveryStreamAsync(world, LogRecords(1, 11, 5).Concat(LogRecords(2, 11, 5)), ReadPlanScenario.At(1, 30) + shift);
            await world.PublishAsync();
            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();

            // Each gap logged once; the unannounced log records came back as repairs.
            Assert.Equal(streamed, world.Publisher.Query(OutputNames.PublicationLogFolder, $"SELECT table_name FROM read_parquet({{0}}) WHERE event = 'gap' AND reason = '{RunEvents.WriterGapReason}'").Select(row => (string)row[0]).Order(StringComparer.Ordinal).ToArray());
            Assert.True(LakeRows(world, TableDeclarations.LogRecords2, $"\"{PublisherColumns.Kind}\" = 'repair' AND \"DateTime\" >= {DuckDbTime(ReadPlanScenario.At(1, 0) + shift)}") >= 22, "The repair didn't carry the unannounced log records.");

            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 32);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.FaultData2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.BinaryData2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.AuditLogs2, ConvergenceScope.Range("Version", FirstAuditVersion, FirstAuditVersion + 99), 1);
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.FaultDataLocations2, TestDevices, 2);
            await world.AssertConvergedAsync(TableDeclarations.ChargeEvents2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DriverChanges2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DutyStatusLogs2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRLogs2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefects2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.DVIRDefectRemarks2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.ExceptionEvents2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.FuelAndEnergyUsed2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.ShipmentLogs2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.Trips2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.Devices2, ConvergenceScope.WholeTable, DeviceCount);
            await world.AssertConvergedAsync(TableDeclarations.Diagnostics2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.Groups2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.Rules2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.ZoneTypes2, ConvergenceScope.WholeTable, 1);
            await world.AssertConvergedAsync(TableDeclarations.Zones2, ConvergenceScope.WholeTable, 1);
        }

        const string LogRecordFeedSwitch = "AppSettings:Feeds:LogRecord:EnableLogRecordFeed";

        /// <summary>
        /// Two copies of the adapter on two machines, each running a service the other has switched off: the log records
        /// on one, the status data (and the rest) on the other. Neither opens a writer gap: not while both write; nor when
        /// the log records' copy stops cleanly, its writer status rows marked stopped, and starts again; nor when the other
        /// crashes and starts again; nor when the log records' copy crashes and stays down long, its heartbeat over the
        /// publisher's 10-minute limit by the database's clock (which the publisher warns of) and the publisher's clock past
        /// its 60-minute quiet limit. The publisher runs at least two cycles after each change, the two a gap needs. At
        /// the end no repair of a writer gap was registered, the publication log has no gap, and both tables converge.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TwoCopiesOnTwoMachines_ACleanStopACrashAndALongStop_OpenNoWriterGap_AndConverge(string provider)
        {
            const string SecondMachine = "gcap-convergence-host-2";
            string Q(string name) => Quote(provider, name);
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, new Dictionary<string, string> { [LogRecordFeedSwitch] = "false" });
            var onlyLogRecords = world.EveryFeedOffBut(LogRecordFeedSwitch);
            var logRecords = await world.StartAdapterCopyAsync(SecondMachine, onlyLogRecords);
            using var watch = new LogLineCapture(typeof(WriterGapWatch));
            async Task AssertNoWriterGapAsync(string when) => Assert.True(await world.Publisher.CountAsync("WriterGap") == 0, $"{provider}: {when}, a writer gap was recorded.");
            async Task PublishAndCycleOnceMoreAsync()
            {
                await world.PublishAsync();
                await world.PublishOneCycleAsync();
            }
            await AssertNoWriterGapAsync("with both copies started");

            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 11), logRecords);
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2)]);
            await PublishAndCycleOnceMoreAsync();

            // The log records' copy stops cleanly, and starts again.
            await logRecords.StopCleanlyAsync();
            Assert.Equal(0, await world.Publisher.CountAsync("WriterStatus", $"{Q("MachineName")} = '{SecondMachine}' AND {Q("StoppedUtc")} IS NULL"));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(1, 1, 5)]);
            await PublishAndCycleOnceMoreAsync();
            logRecords = await world.StartAdapterCopyAsync(SecondMachine, onlyLogRecords);
            await AssertNoWriterGapAsync("with the log records' copy started again after a clean stop");
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 11, 4), logRecords);
            await PublishAndCycleOnceMoreAsync();

            // The other copy crashes, and starts again.
            await world.CrashAdapterAsync();
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(2, 0, 6), logRecords);
            await PublishAndCycleOnceMoreAsync();
            await world.RestartAdapterAsync();
            await AssertNoWriterGapAsync("with the other copy started again after a crash");
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(2, 1, 7)]);
            await PublishAndCycleOnceMoreAsync();

            // The log records' copy crashes and stays down long.
            await logRecords.DisposeAsync();
            await world.Admin.ExecuteAsync(provider == "SQLServer"
                ? "UPDATE [gcap].[WriterStatus] SET [HeartbeatUtc] = DATEADD(MINUTE, -15, [HeartbeatUtc]) WHERE [MachineName] = @Machine;"
                : "UPDATE gcap.\"WriterStatus\" SET \"HeartbeatUtc\" = \"HeartbeatUtc\" - INTERVAL '15 minutes' WHERE \"MachineName\" = @Machine;", new { Machine = SecondMachine });
            world.Publisher.Clock.Advance(TimeSpan.FromMinutes(61));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(3, 1, 9)]);
            await PublishAndCycleOnceMoreAsync();
            Assert.Contains(watch.Lines, line => line.StartsWith($"WARN|{nameof(LogRecordProcessor2)}'s copy on {SecondMachine} last refreshed its writer status", StringComparison.Ordinal));
            logRecords = await world.StartAdapterCopyAsync(SecondMachine, onlyLogRecords);
            await AssertNoWriterGapAsync("with the log records' copy started again after a long stop");
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(2, 6, 4), logRecords);
            await PublishAndCycleOnceMoreAsync();
            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();

            Assert.DoesNotContain(await world.Publisher.ReadRunsAsync(), run => run.Reason == RunReasons.WriterGap);
            Assert.Empty(world.Publisher.Query(OutputNames.PublicationLogFolder, $"SELECT table_name FROM read_parquet({{0}}) WHERE event = 'gap' AND reason = '{RunEvents.WriterGapReason}'"));
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 25);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 4);
        }

        /// <summary>
        /// A generation change: the adapter's database cleared and written again. Log records on both devices, a status data
        /// and a charge event are published; then the adapter and the publisher stop, the database is cleared, <c>gcap</c>'s
        /// reset with it, and the adapter, started again, writes device 1's log records and status data under the same keys
        /// with other values, and the charge event at a new version. The publisher's next start begins a new generation,
        /// whose versions win per key: device 1's rows converge. Device 2's, gone from the database, the lake alone keeps,
        /// under the old generation only.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AGenerationChange_TheNewVersionsWin_AndTheOldKeysStayInTheLakeAlone(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6).Concat(LogRecords(2, 0, 6)));
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2)]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(1)]);
            await world.PublishAsync();

            await world.ClearAdapterDatabaseAsync();
            Assert.Equal(0, await world.CountAsync("LogRecords2", "DeviceId", Device(2)));
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6).Select(logRecord =>
            {
                logRecord.Speed += 100;
                return logRecord;
            }));
            var statusData = StatusDataAt(0, 1, 2);
            statusData.Data += 100;
            await world.FeedAsync<StatusDataProcessor2, StatusData>([statusData]);
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(2)]);
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            // Two generations in the lake; device 2's keys under the old one alone.
            var generations = LakeGenerations(world, TableDeclarations.LogRecords2, "true");
            Assert.Equal(2, generations.Count);
            Assert.Equal(generations, LakeGenerations(world, TableDeclarations.LogRecords2, $"\"DeviceId\" = {Device(1)}"));
            Assert.Equal([generations[0]], LakeGenerations(world, TableDeclarations.LogRecords2, $"\"DeviceId\" = {Device(2)}"));
            Assert.Equal(6, LakeRows(world, TableDeclarations.LogRecords2, $"\"DeviceId\" = {Device(2)}"));
            Assert.Equal(generations, LakeGenerations(world, TableDeclarations.ChargeEvents2, "true"));

            var deviceOne = ConvergenceScope.Range("DeviceId", Device(1), Device(1));
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, deviceOne, 6);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, deviceOne, 1);
            await world.AssertConvergedAsync(TableDeclarations.ChargeEvents2, deviceOne, 1);
        }

        /// <summary>
        /// The reset beside a publisher that holds its lease, with a request in place and a read through its gate that won't
        /// end: its coordinator, on the test's clock, closes the gate and at the deadline marks its acknowledgement overdue,
        /// its heartbeat renewed all the same. The reset, called as the adapter's clear script calls it, refuses and changes
        /// nothing, though a status data batch waits unread. With the read ended, the request released, the heartbeat 11
        /// minutes old (a publisher hung that long) and the adapter stopped, the reset passes and the clear finishes; the
        /// adapter writes device 1's log records again, with other values. The publisher, still running, stops at its next
        /// cycle, which reads the reset, before publishing anything. Started again, it begins the reset generation: device
        /// 1's log records converge, and the status data the clear deleted unread never reach the lake.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheReset_RefusedWhileThePublishersReadWontEnd_ThenPassed_StopsTheRunningPublisherAtItsNextCycle(string provider)
        {
            var token = TestContext.Current.CancellationToken;
            string Q(string name) => Quote(provider, name);
            string Gcap(string table) => provider == "SQLServer" ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";
            var reset = provider == "SQLServer" ? "EXEC [gcap].[spResetForAdapterClear];" : "SELECT gcap.\"fnResetForAdapterClear\"();";
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6));
            await world.PublishAsync();
            await using var scene = await MaintenanceScene.StartAsync(world, new ObservableTimeProvider());
            Task<(long Manifest, long WriterStatus)> CountGcapRowsAsync() => world.Admin.QuerySingleAsync<(long, long)>($"SELECT (SELECT COUNT(*) FROM {Gcap("BatchManifest")}), (SELECT COUNT(*) FROM {Gcap("WriterStatus")});");
            Task<bool> ResetPendingAsync() => world.Admin.ExecuteScalarAsync<bool>($"SELECT {Q("ResetPending")} FROM {Gcap("PublisherInstance")} WHERE {Q("id")} = 1;");

            var request = await scene.WriteRequestAsync();
            var neverEnding = await scene.Gate.EnterAsync(token);
            await scene.TickAfterAsync(TimeSpan.FromSeconds(MaintenanceCoordinator.PollSeconds));
            Assert.False(scene.Gate.IsOpen, $"{provider}: the coordinator didn't close its gate for the request.");
            await scene.TickAfterAsync(TimeSpan.FromSeconds(MaintenanceCoordinator.AckDeadlineSeconds + 1));
            var (ackOverdue, heartbeat) = await world.Admin.QuerySingleAsync<(DateTime?, DateTime?)>($"SELECT {Q("AckOverdueUtc")}, {Q("HeartbeatUtc")} FROM {Gcap("PublisherLease")} WHERE {Q("id")} = 1;");
            var now = (await scene.ObserveAsync()).At;
            Assert.True(ackOverdue != null && heartbeat > now.AddSeconds(-30), $"{provider}: the acknowledgement isn't overdue ({ackOverdue:O}) with the heartbeat fresh ({heartbeat:O}, now {now:O}).");

            // A batch the publisher hasn't read, so the manifest holds rows a refused reset must leave.
            await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(0, 1, 2)]);
            var before = await CountGcapRowsAsync();
            Assert.True(before.Manifest > 0 && before.WriterStatus > 0, $"{provider}: nothing for the reset to delete ({before}).");
            var refused = await Assert.ThrowsAnyAsync<DbException>(() => world.Admin.ExecuteAsync(reset));
            Assert.Contains("The Cloud Analytics Publisher holds its lease (renewed within the last 10 minutes)", refused.Message, StringComparison.Ordinal);
            Assert.Equal(before, await CountGcapRowsAsync());
            Assert.False(await ResetPendingAsync(), $"{provider}: the refused reset set ResetPending.");

            neverEnding.Dispose();
            Assert.True(await scene.ReleaseRequestAsync(request), $"{provider}: the request wasn't released.");
            await scene.PutTheRequestBackAsSeededAsync();
            await scene.AgeTheHeartbeatAsync(TimeSpan.FromMinutes(11));
            await world.CrashAdapterAsync();
            await world.Publisher.AssertTheResetDeletesOnlyTheWorldsAsync();
            await world.Admin.ExecuteAsync(reset);
            Assert.True(await ResetPendingAsync(), $"{provider}: the reset didn't set ResetPending.");
            Assert.Equal((0L, 0L), await CountGcapRowsAsync());
            await world.FinishTheClearAsync();
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6).Select(logRecord =>
            {
                logRecord.Speed += 100;
                return logRecord;
            }));

            var stopped = await Assert.ThrowsAsync<PublisherStopException>(world.PublishOneCycleAsync);
            Assert.Contains("its clear script reset gcap", stopped.Message, StringComparison.Ordinal);
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(stopped, CancellationToken.None));
            Assert.Single(LakeGenerations(world, TableDeclarations.LogRecords2, "true"));

            world.RestartPublisher();
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.False(await ResetPendingAsync(), $"{provider}: the new generation's start left ResetPending set.");
            Assert.Equal(2, LakeGenerations(world, TableDeclarations.LogRecords2, "true").Count);
            var statusDataFolder = Path.Combine(world.Publisher.LocalRoot, "StatusData2");
            Assert.False(Directory.Exists(statusDataFolder) && Directory.EnumerateFiles(statusDataFolder, "*.parquet", SearchOption.AllDirectories).Any(), $"{provider}: the status data the clear deleted unread reached the lake.");
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, ConvergenceScope.Range("DeviceId", Device(1), Device(1)), 6);
        }

        /// <summary>
        /// The adapter's database cleared by an old copy of the clear script, without <c>gcap</c>'s reset, while the
        /// publisher runs. The database's MyGeotabVersionInfo2 row is written first, so the publisher records the clear
        /// fingerprint, then log records on both devices, a user and a rule are published. The clear deletes the world's
        /// rows, the version row, written again later, and the tracking rows; the adapter, started again, records a writer
        /// gap for every streamed table, its tracking rows new and unannounced. The publisher, still running, stops at its
        /// next cycle, which reads the fingerprint. Started again, it refuses, naming the old clear, and asks for a new
        /// generation. Confirmed, it begins one, and registers a repair of each writer gap, which waits for its stream's next
        /// batch. The adapter writes the log records again and a batch on every stream, which releases them all: nothing is
        /// left pending, each gap is logged once, and the tables converge under the new generation.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnOldClearWithoutTheReset_StopsTheRunningPublisher_ThenItsStartAsks_AndConfirmedANewGenerationConverges(string provider)
        {
            // A writer gap's repair reads keys from the lookback before its stamps: a day keeps its reads few.
            var publisherSettings = new Dictionary<string, string> { ["PublisherSettings:Repairs:RepairLookbackDays"] = "1" };
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, publisherSettings: publisherSettings);
            await world.WriteSourceRowAsync("gcap_old_clear");
            async Task WriteAUserAndARuleAsync()
            {
                world.Adapter.Cacher<User>().Stage([UserOf(1, isDriver: true)]);
                await world.StepAsync<UserProcessor2>();
                world.Adapter.Cacher<Rule>().Stage([RuleOf(1)]);
                await world.StepAsync<RuleProcessor2>();
            }
            await WriteAUserAndARuleAsync();
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 6).Concat(LogRecords(2, 0, 6)));
            await world.PublishAsync();

            await world.ClearWithoutTheResetAsync();
            var streamed = GcapStreamCatalog.Streams.Select(stream => stream.TableName).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(streamed.Length, await world.Publisher.CountAsync("WriterGap"));
            var stopped = await Assert.ThrowsAsync<PublisherStopException>(world.PublishOneCycleAsync);
            Assert.Contains("is no longer the one recorded at the start", stopped.Message, StringComparison.Ordinal);
            Assert.Equal(PublisherErrorKind.StopAtOnce, PublisherErrorClassifier.Classify(stopped, CancellationToken.None));

            world.RestartPublisher();
            var refused = await Assert.ThrowsAsync<StartupRefusedException>(world.PublishOneCycleAsync);
            Assert.Contains("cleared without the reset, by an old copy of the clear script", refused.Message, StringComparison.Ordinal);
            var code = System.Text.RegularExpressions.Regex.Match(refused.Message, @"ConfirmNewGeneration to (\S+) and restart").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(code), $"{provider}: the refusal gave no confirmation code: {refused.Message}");
            Assert.Single(LakeGenerations(world, TableDeclarations.LogRecords2, "true"));

            publisherSettings["OverrideSettings:ConfirmNewGeneration"] = code;
            world.RestartPublisher();
            await world.PublishAsync();
            var waiting = await world.Publisher.ReadUnfinishedRunsAsync();
            Assert.Equal(streamed, waiting.Select(run => run.TableName).Order(StringComparer.Ordinal).ToArray());
            Assert.All(waiting, run => Assert.Equal((RunReasons.WriterGap, RunState.Registered), (run.Reason, run.State)));

            // Log records past the status and fault data's minutes, which their locations need.
            await WriteAUserAndARuleAsync();
            await WriteABatchOnEveryStreamAsync(world, LogRecords(1, 0, 16).Concat(LogRecords(2, 0, 16)), ReadPlanScenario.At(1, 30));
            await world.PublishAsync();
            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.Equal(streamed, world.Publisher.Query(OutputNames.PublicationLogFolder, $"SELECT table_name FROM read_parquet({{0}}) WHERE event = 'gap' AND reason = '{RunEvents.WriterGapReason}'").Select(row => (string)row[0]).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(2, LakeGenerations(world, TableDeclarations.LogRecords2, "true").Count);
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 32);
            await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.FaultDataLocations2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.ChargeEvents2, TestDevices, 1);
            await world.AssertConvergedAsync(TableDeclarations.Devices2, ConvergenceScope.WholeTable, DeviceCount);
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 2);
            await world.AssertConvergedAsync(TableDeclarations.Rules2, ConvergenceScope.WholeTable, 2);
        }

        // Each engine with each cloud store's fake.
        public static TheoryData<string, string> CloudStores
        {
            get
            {
                var data = new TheoryData<string, string>();
                foreach (var provider in new[] { "PostgreSQL", "SQLServer" })
                {
                    foreach (var destination in new[] { "S3", "AdlsGen2" })
                    {
                        data.Add(provider, destination);
                    }
                }
                return data;
            }
        }

        /// <summary>
        /// Crashes against the cloud stores' fakes: a cycle of new log records and a status data crashed at each point where
        /// a write to the destination can be cut short (gcap's record of the cycle, its announcement in the marker, a data
        /// file's upload, the log's upload, the marker's swap), each followed by a fresh publisher's cycles. Each finishes
        /// what its crash left: every file the destination held after the crash is kept, no generation, position and key
        /// is in two files, and both tables converge.
        /// </summary>
        [Theory]
        [MemberData(nameof(CloudStores))]
        public async Task CrashesOnACloudStore_EachFinishedByAFreshPublisher_Converge(string provider, string destination)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root, destination: destination);
            await world.PublishAsync();
            var batches = 0;
            foreach (var point in new[] { FaultPoint.CycleRecorded, FaultPoint.CycleAnnounced, FaultPoint.DataFileUploaded, FaultPoint.LogUploaded, FaultPoint.MarkerSwapped })
            {
                await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, batches * 3, 3).Concat(LogRecords(2, batches * 3, 3)));
                await world.FeedAsync<StatusDataProcessor2, StatusData>([StatusDataAt(batches, 1, batches * 3 + 1)]);
                batches++;
                var before = PublishedFiles(world);
                await world.CrashOneCycleAsync(point);
                var left = PublishedFiles(world);
                // A crash after an upload leaves its file at the destination; before one, nothing new.
                var uploaded = point is FaultPoint.DataFileUploaded or FaultPoint.LogUploaded or FaultPoint.MarkerSwapped;
                Assert.True(uploaded ? left.Count > before.Count : left.SequenceEqual(before), $"{provider} {destination}, crashed at {point}: the destination went from {before.Count} file(s) to {left.Count}.");
                await world.PublishAsync();
                var finished = PublishedFiles(world);
                Assert.True(left.All(finished.Contains), $"{provider} {destination}, crashed at {point}: files the crash left are gone: {string.Join(", ", left.Except(finished))}.");
                AssertNoPositionInTwoFiles(world, TableDeclarations.LogRecords2);
                AssertNoPositionInTwoFiles(world, TableDeclarations.StatusData2);
                await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, batches * 6);
                await world.AssertConvergedAsync(TableDeclarations.StatusData2, TestDevices, batches);
            }
            await world.AssertNothingPendingAsync();
        }

        /// <summary>
        /// A location read racing a location update on SQL Server, whose locking READ COMMITTED read can see part of an
        /// update that overlaps it, or none of it. A key-range lock taken first in the read's index, at the middle row's
        /// time, holds the location service's update of 200 rows there, part-way through writing that index; the next
        /// cycle reads while it's held. Whether that read waits on the update's rows, and then sees part of them, or reads
        /// past and sees none, follows the plans SQL Server picks; either way the racing cycle must not take the intent
        /// below its full count. Once the lock goes, the cycles take it whole, with no shortfall, and the table converges.
        /// </summary>
        [Fact]
        public async Task ALocationReadRacingALocationUpdate_OnSqlServer_TakesTheIntentOnlyAtItsFullCount()
        {
            const int count = 200;
            await using var world = await ConvergenceWorld.CreateAsync("SQLServer", root);
            // The status data's ids run up as their times run down, so rows the update writes later can land in the
            // read's index behind rows it wrote first.
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 40));
            await world.FeedAsync<StatusDataProcessor2, StatusData>(Enumerable.Range(0, count).Select(index =>
            {
                var statusData = StatusDataAt(index, 1, 2);
                statusData.DateTime = ReadPlanScenario.At(1, 2).AddSeconds(count - index);
                return statusData;
            }));
            await world.PublishAsync();
            var cursorBefore = await world.Publisher.ReadCursorAsync("StatusDataLocations2");

            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            var holderSession = await holder.ExecuteScalarAsync<short>("SELECT CAST(@@SPID AS smallint);");
            await using var hold = await holder.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var middle = ReadPlanScenario.At(1, 2).AddSeconds(count - count / 2);
            var range = new DynamicParameters().AddDateTime("From", middle.AddMilliseconds(-500)).AddDateTime("To", middle.AddMilliseconds(500));
            await holder.ExecuteAsync("SELECT COUNT(*) FROM [dbo].[StatusDataLocations2] WITH (INDEX([IX_StatusDataLocations2_LongLatProcessed_DateTime_id]), HOLDLOCK) WHERE [LongLatProcessed] = 1 AND [DateTime] >= @From AND [DateTime] <= @To;", range, hold);
            var locating = world.StepAsync<StatusDataLocationService2>();
            Task<CycleOutcome> racing = null;
            (short Session, string Wait, string Text)? updater = null;
            var readerWaited = false;
            var racedThrough = false;
            try
            {
                updater = await WaitForBlockedAsync(world.Admin, [holderSession], except: 0, until: null);
                if (updater != null)
                {
                    // Past any hold on the intent, so the cycle reads it while the update is held.
                    world.Publisher.Clock.Advance(TimeSpan.FromMinutes(11));
                    racing = world.PublishOneCycleAsync();
                    readerWaited = await WaitForBlockedAsync(world.Admin, [holderSession, updater.Value.Session], except: updater.Value.Session, until: racing) != null;
                    racedThrough = racing.IsCompleted;
                }
            }
            finally
            {
                await hold.CommitAsync(TestContext.Current.CancellationToken);
                await locating;
                if (racing != null)
                {
                    await racing;
                }
            }
            Assert.True(updater?.Wait == "LCK_M_RIn_NL", $"The location update didn't wait to write the read's index at the held range: {updater?.Wait} on {updater?.Text}.");
            Assert.True(readerWaited || racedThrough, "The racing cycle neither waited on the update nor finished while it was held.");

            // A cycle that finished while the update was held saw part of it at most, and left the intent. One that waited
            // took the intent only if, once the update ended, it read the full count.
            var tookIt = await world.Publisher.ReadCursorAsync("StatusDataLocations2") != cursorBefore;
            var published = world.Publisher.PublishedPaths("StatusDataLocations2").Count == 0 ? 0 : LakeRows(world, TableDeclarations.StatusDataLocations2, "\"LongLatProcessed\"");
            Assert.True(tookIt ? readerWaited && published == count : published == 0, $"The racing cycle, which {(readerWaited ? "waited on the update" : "finished while it was held")}, {(tookIt ? "took" : "left")} the intent and published {published} of its {count} rows.");

            await world.PublishAsync();
            await world.SettleLocationsAndPublishAsync();
            await world.AssertNothingPendingAsync();
            Assert.Equal(count, LakeRows(world, TableDeclarations.StatusDataLocations2, "\"LongLatProcessed\""));
            Assert.Empty(world.Publisher.Query(OutputNames.PublicationLogFolder, "SELECT reason FROM read_parquet({0}) WHERE event = 'gap' AND table_name = 'StatusDataLocations2'"));
            await world.AssertConvergedAsync(TableDeclarations.StatusDataLocations2, TestDevices, count);
        }

        /// <summary>
        /// An oversized group's parts rebuilt after a later batch re-stamped some of its rows. Thirty users go in one batch,
        /// a group the publisher cuts into parts at a target of a few rows. Its cycle crashes once announced, and the
        /// working directory, with the parts' local copies, is lost; then a later batch changes five of the users. The next
        /// start rebuilds each part from its bounds, which leave out the rows the later batch re-stamped, and the later
        /// batch's own cycle publishes their new versions at its higher position. Each row's newest version wins, no
        /// generation, position and key is in two files, and the table converges.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnOversizedGroupsPartsRebuilt_AfterALaterBatchRestampedSomeOfItsRows_Converge(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            world.StreamTargetBytes = 4_000;
            await world.PublishAsync();

            world.Adapter.Cacher<User>().Stage(Enumerable.Range(1, 30).Select(number => UserOf(number, isDriver: false)));
            await world.StepAsync<UserProcessor2>();
            await world.CrashOneCycleAsync(FaultPoint.CycleAnnounced);
            var parts = (await world.Publisher.ReadPendingAsync()).Cycles.Single().Files.Count(file => file.Role == PendingFileRole.Data && file.TableName == "Users2");
            Assert.True(parts > 1, $"The group went in {parts} part(s).");
            Directory.Delete(world.Publisher.WorkingDirectory, recursive: true);

            world.Adapter.Cacher<User>().Stage(Enumerable.Range(1, 5).Select(number => UserOf(number, isDriver: false, lastName: "Restamped")));
            await world.StepAsync<UserProcessor2>();
            await world.PublishAsync();
            await world.AssertNothingPendingAsync();

            Assert.Equal(parts, world.Faults.Points.Count(point => point == FaultPoint.RebuiltFileRecorded));
            Assert.Equal(5, await world.CountAsync("Users2", "LastName", "Restamped"));
            Assert.Equal(5, LakeRows(world, TableDeclarations.Users2, "\"LastName\" = 'Restamped'"));
            AssertNoPositionInTwoFiles(world, TableDeclarations.Users2);
            await world.AssertConvergedAsync(TableDeclarations.Users2, ConvergenceScope.WholeTable, 30);
        }

        // The first request that one of the blockers blocks, but the excepted session's: its session, wait and statement.
        // Polled for up to 15 seconds, or until the task given is done; null if none is blocked by then.
        static async Task<(short Session, string Wait, string Text)?> WaitForBlockedAsync(System.Data.Common.DbConnection admin, short[] blockers, short except, Task until)
        {
            for (var attempt = 0; attempt < 300 && until?.IsCompleted != true; attempt++)
            {
                var blocked = (await admin.QueryAsync<(short Session, string Wait, string Text)>("SELECT r.session_id, r.wait_type, t.text FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.blocking_session_id IN @Blockers AND r.session_id <> @Except;", new { Blockers = blockers, Except = except })).ToList();
                if (blocked.Count != 0)
                {
                    return blocked[0];
                }
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            return null;
        }

        // The data files of the tables the crash test writes, and the publication log's files.
        static List<string> PublishedFiles(ConvergenceWorld world) =>
            [.. world.Publisher.PublishedPaths("LogRecords2"), .. world.Publisher.PublishedPaths("StatusData2"), .. world.Publisher.PublishedPaths(OutputNames.PublicationLogFolder)];

        // No generation, position and key of the table in two of its files, as the lake stood at the last mirror.
        static void AssertNoPositionInTwoFiles(ConvergenceWorld world, TableDeclaration table)
        {
            var files = ParquetReadBack.Literal(Path.Combine(world.Publisher.LocalRoot, table.TableName, "**", "*.parquet"));
            var key = string.Join(", ", table.MergeKey.Select(column => $"\"{column}\""));
            var twice = Convert.ToInt64(ParquetReadBack.Query($"SELECT COUNT(*) FROM (SELECT 1 FROM read_parquet({files}, hive_partitioning = false, filename = true) GROUP BY \"{PublisherColumns.Generation}\", \"{PublisherColumns.Position}\", {key} HAVING COUNT(DISTINCT filename) > 1)").Single()[0], CultureInfo.InvariantCulture);
            Assert.True(twice == 0, $"{world.Provider} {table.TableName}: {twice} generation, position and key(s) in two files.");
        }

        // The generations of a table's published rows that meet a DuckDB condition, oldest first.
        static List<long> LakeGenerations(ConvergenceWorld world, TableDeclaration table, string condition)
        {
            var files = ParquetReadBack.Literal(Path.Combine(world.Publisher.LocalRoot, table.TableName, "**", "*.parquet"));
            return ParquetReadBack.Query($"SELECT DISTINCT \"{PublisherColumns.Generation}\" FROM read_parquet({files}, hive_partitioning = false) WHERE {condition} ORDER BY 1")
                .Select(row => Convert.ToInt64(row[0], CultureInfo.InvariantCulture))
                .ToList();
        }

        static async Task FeedMoversAsync(ConvergenceWorld world, long version, int hour)
        {
            await world.FeedAsync<ChargeEventProcessor2, ChargeEvent>([ChargeEventOf(version, hour)]);
            await world.FeedAsync<DutyStatusLogProcessor2, DutyStatusLog>([DutyStatusLogOf(1, DutyStatusState.Active, version, hour)]);
            await world.FeedAsync<ExceptionEventProcessor2, ExceptionEvent>([ExceptionEventOf(1, ExceptionEventStateValid.Value, version, hour)]);
            await world.FeedAsync<FuelAndEnergyUsedProcessor2, FuelAndEnergyUsed>([FuelAndEnergyUsedOf(version, hour)]);
            await world.FeedAsync<ShipmentLogProcessor2, ShipmentLog>([ShipmentLogOf("gcap convergence mover", version, hour)]);
            await world.FeedAsync<DVIRLogProcessor2, DVIRLog>([DvirLogOf(version, repaired: false, hour)]);
        }

        // The table's one row, published at its old time and again at its new one: both versions are in the lake.
        internal static void AssertBothVersionsInTheLake(ConvergenceWorld world, TableDeclaration table)
        {
            var files = ParquetReadBack.Literal(Path.Combine(world.Publisher.LocalRoot, table.TableName, "**", "*.parquet"));
            var read = ParquetReadBack.Query($"SELECT COUNT(*), COUNT(DISTINCT \"{table.PartitionKey}\") FROM read_parquet({files}, hive_partitioning = false)").Single();
            var (rows, times) = (Convert.ToInt64(read[0], CultureInfo.InvariantCulture), Convert.ToInt64(read[1], CultureInfo.InvariantCulture));
            Assert.True(rows >= 2 && times == 2, $"{world.Provider} {table.TableName}: the lake holds {rows} row(s) at {times} time(s), not the row's two versions.");
        }

        /// <summary>
        /// The check itself fails on a lake that doesn't converge, and names each difference by its key: a row changed
        /// behind the publisher's back, by its column; a row the database lost and one it gained without a batch; and a
        /// forged file whose row ties a published one at the top with other content.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheCheck_ALakeThatDoesNotConverge_FailsNamingEachDifference(string provider)
        {
            await using var world = await ConvergenceWorld.CreateAsync(provider, root);
            await world.FeedAsync<LogRecordProcessor2, LogRecord>(LogRecords(1, 0, 4));
            await world.PublishAsync();
            await world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 4);
            static long Row(int minute) => FirstRowId + 1_000 + minute;

            // Behind the publisher's back: a speed changed, a row deleted, a row inserted.
            string Q(string name) => Quote(provider, name);
            var logRecords = TableName(provider, "LogRecords2");
            await world.Admin.ExecuteAsync($"UPDATE {logRecords} SET {Q("Speed")} = 99 WHERE {Q("id")} = @Changed; DELETE FROM {logRecords} WHERE {Q("id")} = @Deleted;", new { Changed = Row(1), Deleted = Row(2) });
            await InsertLogRecordsAsync(world.Admin, provider, [new Dictionary<string, object>
            {
                ["id"] = Row(9), ["GeotabId"] = Id.Create(Row(9)).ToString(), ["DateTime"] = ReadPlanScenario.At(1, 9), ["DeviceId"] = Device(1),
                ["Latitude"] = 43.5, ["Longitude"] = -79.6, ["Speed"] = 49f, ["RecordCreationTimeUtc"] = ReadPlanScenario.Stamp,
            }]);
            // And a forged file beside a published one: a row at the same generation and position, with another speed.
            var published = Directory.EnumerateFiles(Path.Combine(world.Publisher.LocalRoot, "LogRecords2"), "*.parquet", SearchOption.AllDirectories).First();
            var forged = Path.Combine(Path.GetDirectoryName(published), "forged.parquet");
            ParquetReadBack.Query($"COPY (SELECT * REPLACE (CAST(\"Speed\" + 1 AS FLOAT) AS \"Speed\") FROM read_parquet({ParquetReadBack.Literal(published)}) WHERE \"id\" = {Row(3)}) TO {ParquetReadBack.Literal(forged)} (FORMAT parquet)");

            // Which tied row the check keeps follows DuckDB's order, so the forged one may be compared with the database too:
            // the differences' count isn't fixed, the rows' counts are.
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => world.AssertConvergedAsync(TableDeclarations.LogRecords2, TestDevices, 1));
            foreach (var expected in new[]
            {
                $"key {Row(1)}: Speed 99 vs ", $"key {Row(2)}: in the lake, not in the database",
                $"key {Row(3)}: two rows tie at the top with different content: Speed ", $"key {Row(9)}: in the database, not in the lake",
                "4 database row(s), 4 kept from the lake",
            })
            {
                Assert.True(failure.Message.Contains(expected, StringComparison.Ordinal), $"The check's failure doesn't say \"{expected}\": {failure.Message}");
            }
        }

        static DeviceStatusInfo StatusInfoOf(int device, float speed) => new()
        {
            Id = Id.Create(new Guid($"77000000-0000-0000-0014-{device:D12}")),
            Device = DeviceOf(device),
            Driver = TestDriver,
            DateTime = ReadPlanScenario.At(5, (int)speed),
            Bearing = 90,
            CurrentStateDuration = TimeSpan.FromMinutes(5),
            IsDeviceCommunicating = true,
            IsDriving = speed > 0,
            IsHistoricLastDriver = false,
            Latitude = 43.5 + device / 100.0,
            Longitude = -79.6,
            Speed = speed,
        };

        static DutyStatusAvailability AvailabilityOf(int drivingHours) => new()
        {
            Driver = TestDriver,
            Cycle = TimeSpan.FromHours(60),
            CycleDriving = TimeSpan.FromHours(50),
            CycleRest = TimeSpan.FromHours(34),
            Driving = TimeSpan.FromHours(drivingHours),
            DrivingBreakDuration = TimeSpan.FromMinutes(30),
            Duty = TimeSpan.FromHours(14),
            DutySinceCycleRest = TimeSpan.FromHours(10),
            Rest = TimeSpan.FromHours(10),
            Workday = TimeSpan.FromHours(16),
            Is16HourExemptionAvailable = false,
            IsAdverseDrivingApplied = false,
            IsAdverseDrivingExemptionAvailable = true,
            IsOffDutyDeferralExemptionAvailable = false,
            IsRailroadExemptionAvailable = false,
        };

        // The world's driver: its first user, which the scenario stages first.
        static Driver TestDriver => new() { Id = UserOf(1, isDriver: true).Id };

        static readonly Id DefectId = Id.Create(new Guid("77000000-0000-0000-0012-000000000003"));

        static Defect DefectListOf() => new()
        {
            Id = Id.Create(new Guid("77000000-0000-0000-0012-000000000001")),
            Name = "gcap convergence defect list",
            AssetType = DefectAssetType.Device,
            Children =
            [
                new Defect
                {
                    Id = Id.Create(new Guid("77000000-0000-0000-0012-000000000002")),
                    Name = "gcap convergence part",
                    Children = [new Defect { Id = DefectId, Name = "gcap convergence defect", Severity = DefectSeverity.Critical, Children = [] }],
                },
            ],
        };

        static Trip TripOf(int number, int device, int startMinute, float distance, bool deleted = false)
        {
            var start = ReadPlanScenario.At(3, startMinute);
            return new()
            {
                Id = Id.Create(new Guid($"77000000-0000-0000-0013-{number:D12}")),
                Device = DeviceOf(device),
                Driver = TestDriver,
                Start = start,
                Stop = start.AddMinutes(20),
                NextTripStart = start.AddMinutes(40),
                Distance = distance,
                // The object model holds a trip's durations to its times.
                DrivingDuration = TimeSpan.FromMinutes(20),
                IdlingDuration = TimeSpan.FromMinutes(2),
                StopDuration = TimeSpan.FromMinutes(20),
                AverageSpeed = 33.3f,
                MaximumSpeed = 80,
                StopPoint = new Coordinate(-79.6, 43.5 + device / 100.0),
                DeletedDateTime = deleted ? ReadPlanScenario.At(4, 0) : null,
            };
        }

        static DVIRLog DvirLogOf(long version, bool repaired, int hour = 3, int logNumber = 1)
        {
            List<DefectRemark> remarks = [RemarkOf(1)];
            if (repaired)
            {
                remarks.Add(RemarkOf(2));
            }
            return new()
            {
                Id = Id.Create(new Guid($"77000000-0000-0000-0003-{logNumber:D12}")),
                Device = DeviceOf(1),
                Driver = TestDriver,
                DateTime = ReadPlanScenario.At(hour, 30),
                Version = version,
                IsSafeToOperate = repaired,
                DriverRemark = "gcap convergence",
                DVIRDefects =
                [
                    new DVIRDefect
                    {
                        Id = Id.Create(new Guid("77000000-0000-0000-0004-000000000001")),
                        Defect = new Defect { Id = DefectId },
                        RepairStatus = repaired ? RepairStatusType.Repaired : RepairStatusType.NotRepaired,
                        RepairDateTime = repaired ? ReadPlanScenario.At(3, 45) : null,
                        RepairUser = repaired ? TestDriver : null,
                        DefectRemarks = remarks,
                    },
                ],
            };
        }

        static DefectRemark RemarkOf(int number) => new()
        {
            Id = Id.Create(new Guid($"77000000-0000-0000-0005-{number:D12}")),
            DateTime = ReadPlanScenario.At(3, 30 + number),
            Remark = $"gcap convergence remark {number}",
            User = TestDriver,
        };

        static ExceptionEvent ExceptionEventOf(int number, ExceptionEventState state, long version, int hour = 3, int rule = 1) => new()
        {
            Id = Id.Create(new Guid($"77000000-0000-0000-0006-{number:D12}")),
            Device = DeviceOf(number),
            Driver = TestDriver,
            Rule = RuleOf(rule),
            ActiveFrom = ReadPlanScenario.At(hour, 10 * number),
            ActiveTo = ReadPlanScenario.At(hour, 10 * number + 2),
            Distance = 0.5f * number,
            State = state,
            Version = version,
        };

        static DutyStatusLog DutyStatusLogOf(int number, DutyStatusState state, long version, int hour = 3) => new()
        {
            Id = Id.Create(new Guid($"77000000-0000-0000-0007-{number:D12}")),
            Device = DeviceOf(number),
            Driver = TestDriver,
            DateTime = ReadPlanScenario.At(hour, 20 + number),
            Status = DutyStatusLogType.D,
            State = state,
            Sequence = number,
            Version = version,
        };

        internal static ChargeEvent ChargeEventOf(long version, int hour = 3, DateTime? start = null) => new()
        {
            Id = Id.Create(new Guid("77000000-0000-0000-0008-000000000001")),
            Device = DeviceOf(1),
            StartTime = start ?? ReadPlanScenario.At(hour, 50),
            Duration = TimeSpan.FromMinutes(30),
            ChargeType = ChargeType.AC,
            ChargeIsEstimated = false,
            StartStateOfCharge = 20,
            EndStateOfCharge = 80,
            EnergyConsumedKwh = 12.5 + version,
            PeakPowerKw = 7.2,
            Version = version,
        };

        internal static DriverChange DriverChangeOf(DriverChangeType type, long version, int hour = 3) => new()
        {
            Id = Id.Create(new Guid("77000000-0000-0000-0009-000000000001")),
            Device = DeviceOf(1),
            Driver = TestDriver,
            DateTime = ReadPlanScenario.At(hour, 5),
            Type = type,
            Version = version,
        };

        internal static FuelAndEnergyUsed FuelAndEnergyUsedOf(long version, int hour = 3) => new()
        {
            Id = Id.Create(new Guid("77000000-0000-0000-0010-000000000001")),
            Device = DeviceOf(1),
            DateTime = ReadPlanScenario.At(hour, 55),
            TotalFuelUsed = 3.5 + version,
            TotalEnergyUsedKwh = 1.25,
            TotalIdlingEnergyUsedKwh = 0.125,
            Version = version,
        };

        static ShipmentLog ShipmentLogOf(string commodity, long version, int hour = 3) => new()
        {
            Id = Id.Create(new Guid("77000000-0000-0000-0011-000000000001")),
            Device = DeviceOf(1),
            Driver = TestDriver,
            DateTime = ReadPlanScenario.At(hour, 15),
            ActiveFrom = ReadPlanScenario.At(hour, 15),
            ActiveTo = ReadPlanScenario.At(5, 0),
            Commodity = commodity,
            DocumentNumber = "gcap-1",
            ShipperName = "gcap convergence",
            Version = version,
        };

        static readonly DateTime ActiveFrom = ReadPlanScenario.Day.AddDays(-30);
        static readonly DateTime ActiveTo = new(2050, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static Group GroupOf(int number, int red) => new(Id.Create(FirstReferenceId + 100 + number))
        {
            Name = $"gcap convergence group {number}",
            Comments = $"gcap convergence {number}",
            Reference = $"gcap-{number}",
            Color = new Color(red, 0, 0, 255),
            Children = [],
        };

        internal static User UserOf(int number, bool isDriver, string lastName = "Convergence", DateTime? lastAccess = null) => new()
        {
            Id = Id.Create(FirstReferenceId + 200 + number),
            Name = $"gcap.convergence{number}@example.com",
            FirstName = "Gcap",
            LastName = lastName,
            EmployeeNo = $"gcap-{number}",
            Designation = "gcap convergence",
            IsDriver = isDriver,
            ActiveFrom = ActiveFrom,
            ActiveTo = ActiveTo,
            LastAccessDate = lastAccess ?? ReadPlanScenario.At(1, number),
            CompanyGroups = [],
        };

        static Rule RuleOf(int number) => new(Id.Create(FirstReferenceId + 300 + number))
        {
            Name = $"gcap convergence rule {number}",
            Comment = "gcap convergence",
            BaseType = ExceptionRuleBaseType.Custom,
            ActiveFrom = ActiveFrom,
            ActiveTo = ActiveTo,
            Version = 1,
            Groups = [],
        };

        static ZoneType ZoneTypeOf(int number) => new()
        {
            Id = Id.Create(FirstReferenceId + 400 + number),
            Name = $"gcap convergence zone type {number}",
            Comment = "gcap convergence",
        };

        static Zone ZoneOf(int number, long version) => new(Id.Create(FirstReferenceId + 500 + number))
        {
            Name = $"gcap convergence zone {number}",
            Comment = "gcap convergence",
            ExternalReference = $"gcap-{number}",
            Displayed = true,
            MustIdentifyStops = version > 1,
            ActiveFrom = ActiveFrom,
            ActiveTo = ActiveTo,
            Version = version,
            Groups = [],
            ZoneTypes = [ZoneTypeOf(1)],
            Points = [new Coordinate(-79.6, 43.5), new Coordinate(-79.5, 43.5), new Coordinate(-79.5, 43.5 + version / 10.0), new Coordinate(-79.6, 43.5)],
        };

        static Audit AuditAt(int index, string comment) => new()
        {
            Id = Id.Create(new Guid($"77000000-0000-0000-0001-{index + 1:D12}")),
            Name = "gcap convergence",
            Comment = comment,
            UserName = "gcap@example.com",
            DateTime = ReadPlanScenario.At(1, 30 + index),
            Version = FirstAuditVersion + index,
        };
    }
}
