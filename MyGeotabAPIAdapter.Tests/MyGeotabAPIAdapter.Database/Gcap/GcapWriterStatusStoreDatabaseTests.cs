using Dapper;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="GcapWriterStatusStore"/> against real databases: a start's check opens a writer gap only after a
    /// tracking write that no copy announced; the upsert, the heartbeat and the stop touch only their copy's rows; the
    /// adapter's own PostgreSQL role may make every write. Through the adapter's real <see cref="ServiceTracker{T}"/> and
    /// persister, the announced stamp equals the tracking stamp after each update, and a rollback changes neither. The tests
    /// create tracking rows for two services, marked with a test version, in a scratch database that holds no other rows for
    /// them, and remove everything they create. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapWriterStatusStoreDatabaseTests
    {
        const string Trip = "TripProcessor2";
        const string Dvir = "DVIRLogProcessor2";
        const string CopyA = "GCAP-TEST-COPY-A";
        const string CopyB = "GCAP-TEST-COPY-B";
        const string TrackingTestVersion = "GCAP-TEST";
        static readonly string[] TripTables = { "Trips2" };
        static readonly string[] DvirTables = { "DVIRLogs2", "DVIRDefects2", "DVIRDefectRemarks2" };

        sealed class WriterStatusRow
        {
            public string AdapterVersion { get; set; }
            public bool Enabled { get; set; }
            public DateTime StartedUtc { get; set; }
            public DateTime HeartbeatUtc { get; set; }
            public DateTime? StoppedUtc { get; set; }
            public DateTime? LastTrackingUtc { get; set; }
            public DateTime RecordLastChangedUtc { get; set; }
        }

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RecordStart_OnTheServicesFirstStart_RecordsItsRowAndOpensNoGap(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapWriterStatusStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                await SeedTrackingRowAsync(connection, provider, Trip, CopyA);

                Assert.Equal(0, await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken));

                var row = await ReadWriterStatusAsync(connection, provider, Trip, CopyA);
                Assert.Equal("5.3.0.0", row.AdapterVersion);
                Assert.True(row.Enabled);
                Assert.InRange(row.StartedUtc, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(2));
                Assert.Equal(row.StartedUtc, row.HeartbeatUtc);
                Assert.Equal(row.StartedUtc, row.RecordLastChangedUtc);
                Assert.Null(row.StoppedUtc);
                Assert.Null(row.LastTrackingUtc);
                Assert.Equal(0, await CountWriterGapsAsync(connection, provider, Trip));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RecordStart_OpensAGapPerTableAfterAnUnannouncedWrite_AndNoneAfterAnAnnouncedOne(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                var store = new GcapWriterStatusStore(context);
                var trackingId = await SeedTrackingRowAsync(connection, provider, Dvir, CopyB);
                await store.RecordStartAsync(Dvir, CopyA, "5.3.0.0", true, DvirTables, TestContext.Current.CancellationToken);
                await AnnounceAsync(context, store, Dvir, CopyA, trackingId);

                // Announced: the tracking stamp equals copy A's announced stamp.
                Assert.Equal(0, await store.RecordStartAsync(Dvir, CopyA, "5.3.0.0", true, DvirTables, TestContext.Current.CancellationToken));
                Assert.Equal(0, await CountWriterGapsAsync(connection, provider, Dvir));

                // Unannounced: a write that no copy announced moves the tracking stamp.
                await WriteTrackingRowUnannouncedAsync(connection, provider, trackingId);
                Assert.Equal(3, await store.RecordStartAsync(Dvir, CopyA, "5.3.0.0", true, DvirTables, TestContext.Current.CancellationToken));

                var tableNames = await connection.QueryAsync<string>(Sql(provider,
                    "SELECT \"TableName\" FROM gcap.\"WriterGap\" WHERE \"ServiceId\" = @Dvir ORDER BY \"TableName\";",
                    "SELECT [TableName] FROM [gcap].[WriterGap] WHERE [ServiceId] = @Dvir ORDER BY [TableName];"), new { Dvir });
                Assert.Equal(DvirTables.OrderBy(name => name, StringComparer.Ordinal), tableNames);
                // Each row names the machine in the tracking row, the last announced stamp and the tracking row's stamp, all copied
                // exactly: compared in the database.
                var exactRows = await connection.ExecuteScalarAsync<int>(Sql(provider,
                    "SELECT COUNT(*) FROM gcap.\"WriterGap\" g WHERE g.\"ServiceId\" = @Dvir AND g.\"MachineName\" = @CopyB " +
                    "AND g.\"AnnouncedUtc\" = (SELECT w.\"LastTrackingUtc\" FROM gcap.\"WriterStatus\" w WHERE w.\"ServiceId\" = @Dvir AND w.\"MachineName\" = @CopyA) " +
                    "AND g.\"UnannouncedUtc\" = (SELECT t.\"RecordLastChangedUtc\" FROM public.\"OServiceTracking2\" t WHERE t.id = @TrackingId) " +
                    "AND g.\"AnnouncedUtc\" < g.\"UnannouncedUtc\";",
                    "SELECT COUNT(*) FROM [gcap].[WriterGap] g WHERE g.[ServiceId] = @Dvir AND g.[MachineName] = @CopyB " +
                    "AND g.[AnnouncedUtc] = (SELECT w.[LastTrackingUtc] FROM [gcap].[WriterStatus] w WHERE w.[ServiceId] = @Dvir AND w.[MachineName] = @CopyA) " +
                    "AND g.[UnannouncedUtc] = (SELECT t.[RecordLastChangedUtc] FROM [dbo].[OServiceTracking2] t WHERE t.[id] = @TrackingId) " +
                    "AND g.[AnnouncedUtc] < g.[UnannouncedUtc];"), new { Dvir, CopyA, CopyB, TrackingId = trackingId });
                Assert.Equal(3, exactRows);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RecordStart_WhenAnotherCopyAnnouncedTheLastWrite_OpensNoGap(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                var store = new GcapWriterStatusStore(context);
                var trackingId = await SeedTrackingRowAsync(connection, provider, Trip, CopyA);
                await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken);
                await AnnounceAsync(context, store, Trip, CopyA, trackingId);

                // Copy B runs the service disabled: its start finds copy A's announced stamp.
                Assert.Equal(0, await store.RecordStartAsync(Trip, CopyB, "5.3.0.0", false, TripTables, TestContext.Current.CancellationToken));

                Assert.False((await ReadWriterStatusAsync(connection, provider, Trip, CopyB)).Enabled);
                Assert.Equal(1, await CountAnnouncedAsync(connection, provider, Trip, CopyA, trackingId));
                Assert.Equal(0, await CountWriterGapsAsync(connection, provider, Trip));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RecordStart_WithNoMachineInTheTrackingRow_RecordsTheGapWithAnEmptyMachineName(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapWriterStatusStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                var trackingId = await SeedTrackingRowAsync(connection, provider, Trip, null);
                await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken);

                // Never announced: copy A's row has no announced stamp yet.
                Assert.Equal(1, await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken));

                var gap = await connection.QuerySingleAsync<(string MachineName, DateTime? AnnouncedUtc)>(Sql(provider,
                    "SELECT \"MachineName\", \"AnnouncedUtc\" FROM gcap.\"WriterGap\" WHERE \"ServiceId\" = @Trip;",
                    "SELECT [MachineName], [AnnouncedUtc] FROM [gcap].[WriterGap] WHERE [ServiceId] = @Trip;"), new { Trip });
                Assert.Equal("", gap.MachineName);
                Assert.Null(gap.AnnouncedUtc);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RecordStart_OnARestart_ClearsTheStopAndKeepsTheAnnouncedStamp(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                var store = new GcapWriterStatusStore(context);
                var trackingId = await SeedTrackingRowAsync(connection, provider, Trip, CopyA);
                await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken);
                await AnnounceAsync(context, store, Trip, CopyA, trackingId);
                Assert.Equal(1, await store.MarkStoppedAsync(CopyA, new[] { Trip }, TestContext.Current.CancellationToken));
                var stopped = await ReadWriterStatusAsync(connection, provider, Trip, CopyA);
                Assert.NotNull(stopped.StoppedUtc);

                // A clean stop leaves the last write announced, so the restart opens no gap.
                Assert.Equal(0, await store.RecordStartAsync(Trip, CopyA, "5.3.0.1", false, TripTables, TestContext.Current.CancellationToken));

                var restarted = await ReadWriterStatusAsync(connection, provider, Trip, CopyA);
                Assert.Null(restarted.StoppedUtc);
                Assert.Equal("5.3.0.1", restarted.AdapterVersion);
                Assert.False(restarted.Enabled);
                Assert.True(restarted.StartedUtc >= stopped.StartedUtc);
                Assert.Equal(stopped.LastTrackingUtc, restarted.LastTrackingUtc);
                Assert.Equal(1, await CountAnnouncedAsync(connection, provider, Trip, CopyA, trackingId));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheHeartbeatAndTheStop_TouchOnlyThisCopysRowsForTheGivenServices(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapWriterStatusStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, Array.Empty<string>(), TestContext.Current.CancellationToken);
                await store.RecordStartAsync(Dvir, CopyA, "5.3.0.0", true, Array.Empty<string>(), TestContext.Current.CancellationToken);
                await store.RecordStartAsync(Trip, CopyB, "5.3.0.0", true, Array.Empty<string>(), TestContext.Current.CancellationToken);
                await connection.ExecuteAsync(Sql(provider,
                    "UPDATE gcap.\"WriterStatus\" SET \"HeartbeatUtc\" = TIMESTAMP '2001-01-01 00:00:00' WHERE \"MachineName\" LIKE 'GCAP-TEST-%';",
                    "UPDATE [gcap].[WriterStatus] SET [HeartbeatUtc] = '2001-01-01T00:00:00' WHERE [MachineName] LIKE 'GCAP-TEST-%';"));
                var old = new DateTime(2001, 1, 1);

                Assert.Equal(1, await store.RefreshHeartbeatsAsync(CopyA, new[] { Trip }, TestContext.Current.CancellationToken));
                Assert.True((await ReadWriterStatusAsync(connection, provider, Trip, CopyA)).HeartbeatUtc > DateTime.UtcNow.AddMinutes(-2));
                Assert.Equal(old, (await ReadWriterStatusAsync(connection, provider, Dvir, CopyA)).HeartbeatUtc);
                Assert.Equal(old, (await ReadWriterStatusAsync(connection, provider, Trip, CopyB)).HeartbeatUtc);

                Assert.Equal(2, await store.MarkStoppedAsync(CopyA, new[] { Trip, Dvir }, TestContext.Current.CancellationToken));
                Assert.NotNull((await ReadWriterStatusAsync(connection, provider, Trip, CopyA)).StoppedUtc);
                Assert.NotNull((await ReadWriterStatusAsync(connection, provider, Dvir, CopyA)).StoppedUtc);
                Assert.Null((await ReadWriterStatusAsync(connection, provider, Trip, CopyB)).StoppedUtc);

                // A stopped row's heartbeat and stop stay as they were.
                Assert.Equal(0, await store.RefreshHeartbeatsAsync(CopyA, new[] { Trip, Dvir }, TestContext.Current.CancellationToken));
                Assert.Equal(0, await store.MarkStoppedAsync(CopyA, new[] { Trip, Dvir }, TestContext.Current.CancellationToken));
                Assert.Equal(old, (await ReadWriterStatusAsync(connection, provider, Dvir, CopyA)).HeartbeatUtc);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSqlAsTheAdaptersRole_EveryWriteIsAllowed()
        {
            const string provider = "PostgreSQL";
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, "geotabadapter_client");
                var store = new GcapWriterStatusStore(context);
                var trackingId = await SeedTrackingRowAsync(connection, provider, Trip, CopyA);
                await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken);
                await WriteTrackingRowUnannouncedAsync(connection, provider, trackingId);

                Assert.Equal(1, await store.RecordStartAsync(Trip, CopyA, "5.3.0.0", true, TripTables, TestContext.Current.CancellationToken));
                await AnnounceAsync(context, store, Trip, CopyA, trackingId);
                Assert.Equal(1, await store.RefreshHeartbeatsAsync(CopyA, new[] { Trip }, TestContext.Current.CancellationToken));
                Assert.Equal(1, await store.MarkStoppedAsync(CopyA, new[] { Trip }, TestContext.Current.CancellationToken));
                Assert.Equal(1, await CountAnnouncedAsync(connection, provider, Trip, CopyA, trackingId));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ThroughTheServiceTracker_TheAnnouncedStampEqualsTheTrackingStamp_AndARollbackChangesNeither(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                var store = new GcapWriterStatusStore(context);
                var trackingId = await SeedTrackingRowAsync(connection, provider, Trip, CopyA);
                var reporter = CreateReporter(CopyA, store);
                await reporter.RecordServiceStartAsync(AdapterService.TripProcessor2, true);
                // Another copy's row for the service, which copy A's announces must leave alone.
                await store.RecordStartAsync(Trip, CopyB, "5.3.0.0", false, TripTables, TestContext.Current.CancellationToken);
                var tracker = await CreateServiceTrackerAsync(connection, provider, context, reporter, trackingId);

                // Each update method, committed: announced, exactly.
                await UpdateInUnitOfWorkAsync(context, true, () => tracker.UpdateDbOServiceTrackingRecordAsync(context, AdapterService.TripProcessor2, DateTime.UtcNow, 123));
                Assert.Equal(1, await CountAnnouncedAsync(connection, provider, Trip, CopyA, trackingId));
                var afterFirstUpdate = await ReadStampsAsync(connection, provider, trackingId);
                await UpdateInUnitOfWorkAsync(context, true, () => tracker.UpdateDbOServiceTrackingRecordAsync(context, AdapterService.TripProcessor2, TrackingTestVersion, CopyA));
                Assert.Equal(1, await CountAnnouncedAsync(connection, provider, Trip, CopyA, trackingId));
                var afterSecondUpdate = await ReadStampsAsync(connection, provider, trackingId);
                Assert.NotEqual(afterFirstUpdate.Tracking, afterSecondUpdate.Tracking);

                // Rolled back: neither stamp moves.
                await UpdateInUnitOfWorkAsync(context, false, () => tracker.UpdateDbOServiceTrackingRecordAsync(context, AdapterService.TripProcessor2, DateTime.UtcNow, 124));
                Assert.Equal(afterSecondUpdate, await ReadStampsAsync(connection, provider, trackingId));

                Assert.Null((await ReadWriterStatusAsync(connection, provider, Trip, CopyB)).LastTrackingUtc);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        /// <summary>
        /// A writer status reporter for copy <paramref name="machineName"/>, with the batch manifest switched on.
        /// </summary>
        static GcapWriterStatusReporter CreateReporter(string machineName, IGcapWriterStatusStore store)
        {
            var configuration = new Mock<IAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.EnableBatchManifest).Returns(true);
            var environment = new Mock<IAdapterEnvironment<DbOServiceTracking2>>();
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterMachineName).Returns(machineName);
            environment.Setup(adapterEnvironment => adapterEnvironment.AdapterVersion).Returns(new Version(5, 3, 0, 0));
            return new GcapWriterStatusReporter(configuration.Object, environment.Object, Mock.Of<IExceptionHelper>(), store);
        }

        /// <summary>
        /// The adapter's service tracker with its real persister, over a cache that holds the seeded tracking row for the
        /// test service and a stand-in for every other service, so that it inserts none.
        /// </summary>
        static async Task<ServiceTracker<DbOServiceTracking2>> CreateServiceTrackerAsync(DbConnection connection, string provider, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, IGcapWriterStatusReporter reporter, long trackingId)
        {
            var trackingRecord = await connection.QuerySingleAsync<DbOServiceTracking2>(Sql(provider,
                "SELECT * FROM public.\"OServiceTracking2\" WHERE id = @TrackingId;",
                "SELECT * FROM [dbo].[OServiceTracking2] WHERE [id] = @TrackingId;"), new { TrackingId = trackingId });
            var cachedRecords = Enum.GetValues<AdapterService>().ToDictionary(adapterService => adapterService.ToString(),
                adapterService => new DbOServiceTracking2 { id = -1 - (long)adapterService, ServiceId = adapterService.ToString(), RecordLastChangedUtc = DateTime.UtcNow });
            cachedRecords[Trip] = trackingRecord;
            var cache = new Mock<IGenericGenericDbObjectCache<DbOServiceTracking2, AdapterGenericDbObjectCache<DbOServiceTracking2>>>();
            cache.Setup(objectCache => objectCache.GetObjectAsync(It.IsAny<string>())).ReturnsAsync((string serviceId) => cachedRecords.GetValueOrDefault(serviceId));
            return new ServiceTracker<DbOServiceTracking2>(Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), new GenericEntityPersister<DbOServiceTracking2>(new EntityPersistenceLogger()), cache.Object, context, reporter, Mock.Of<IAdapterStopTokens>());
        }

        static async Task UpdateInUnitOfWorkAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, bool commit, Func<Task> update)
        {
            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            await update();
            if (commit)
            {
                await unitOfWork.CommitAsync();
            }
            else
            {
                await unitOfWork.RollBackAsync();
            }
        }

        /// <summary>
        /// The tracking row's stamp and copy A's announced stamp, as stored.
        /// </summary>
        static async Task<(DateTime Tracking, DateTime? Announced)> ReadStampsAsync(DbConnection connection, string provider, long trackingId)
        {
            return await connection.QuerySingleAsync<(DateTime, DateTime?)>(Sql(provider,
                "SELECT t.\"RecordLastChangedUtc\", (SELECT w.\"LastTrackingUtc\" FROM gcap.\"WriterStatus\" w WHERE w.\"ServiceId\" = @Trip AND w.\"MachineName\" = @CopyA) FROM public.\"OServiceTracking2\" t WHERE t.id = @TrackingId;",
                "SELECT t.[RecordLastChangedUtc], (SELECT w.[LastTrackingUtc] FROM [gcap].[WriterStatus] w WHERE w.[ServiceId] = @Trip AND w.[MachineName] = @CopyA) FROM [dbo].[OServiceTracking2] t WHERE t.[id] = @TrackingId;"),
                new { Trip, CopyA, TrackingId = trackingId });
        }

        /// <summary>
        /// Opens the scratch database, checks that it holds no tracking row for the two services other than this class's,
        /// and removes what an earlier run may have left.
        /// </summary>
        internal static async Task<DbConnection> OpenAndPrepareAsync(string provider)
        {
            var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var foreignRows = await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*) FROM public.\"OServiceTracking2\" WHERE \"ServiceId\" IN (@Trip, @Dvir) AND (\"AdapterVersion\" IS NULL OR \"AdapterVersion\" <> @TrackingTestVersion);",
                "SELECT COUNT(*) FROM [dbo].[OServiceTracking2] WHERE [ServiceId] IN (@Trip, @Dvir) AND ([AdapterVersion] IS NULL OR [AdapterVersion] <> @TrackingTestVersion);"),
                new { Trip, Dvir, TrackingTestVersion });
            if (foreignRows != 0)
            {
                await connection.DisposeAsync();
                Assert.Fail($"The database holds {foreignRows} tracking row(s) for {Trip} or {Dvir} that these tests didn't create, so the adapter has used it, or another test run used it at the same time. Point the tests at a scratch database that one test run uses at a time.");
            }
            await CleanUpAsync(connection, provider);
            return connection;
        }

        /// <summary>
        /// Removes the test's tracking rows (marked with the test version), its writer status rows (its machine names) and
        /// the writer gaps its services opened.
        /// </summary>
        internal static async Task CleanUpAsync(DbConnection connection, string provider)
        {
            await connection.ExecuteAsync(Sql(provider,
                "DELETE FROM gcap.\"WriterGap\" WHERE \"ServiceId\" IN (@Trip, @Dvir) AND (\"MachineName\" LIKE 'GCAP-TEST-%' OR \"MachineName\" = ''); " +
                "DELETE FROM gcap.\"WriterStatus\" WHERE \"MachineName\" LIKE 'GCAP-TEST-%'; " +
                "DELETE FROM public.\"OServiceTracking2\" WHERE \"ServiceId\" IN (@Trip, @Dvir) AND \"AdapterVersion\" = @TrackingTestVersion;",
                "DELETE FROM [gcap].[WriterGap] WHERE [ServiceId] IN (@Trip, @Dvir) AND ([MachineName] LIKE 'GCAP-TEST-%' OR [MachineName] = N''); " +
                "DELETE FROM [gcap].[WriterStatus] WHERE [MachineName] LIKE 'GCAP-TEST-%'; " +
                "DELETE FROM [dbo].[OServiceTracking2] WHERE [ServiceId] IN (@Trip, @Dvir) AND [AdapterVersion] = @TrackingTestVersion;"),
                new { Trip, Dvir, TrackingTestVersion });
        }

        /// <summary>
        /// Inserts a tracking row for <paramref name="serviceId"/>, stamped with the database's clock and marked with the test
        /// version, and returns its id.
        /// </summary>
        internal static async Task<long> SeedTrackingRowAsync(DbConnection connection, string provider, string serviceId, string machineName)
        {
            return await connection.ExecuteScalarAsync<long>(Sql(provider,
                "INSERT INTO public.\"OServiceTracking2\" (\"ServiceId\", \"AdapterVersion\", \"AdapterMachineName\", \"RecordLastChangedUtc\") VALUES (@ServiceId, @TrackingTestVersion, @MachineName, clock_timestamp() AT TIME ZONE 'UTC') RETURNING id;",
                "INSERT INTO [dbo].[OServiceTracking2] ([ServiceId], [AdapterVersion], [AdapterMachineName], [RecordLastChangedUtc]) OUTPUT INSERTED.[id] VALUES (@ServiceId, @TrackingTestVersion, @MachineName, SYSUTCDATETIME());"),
                new { ServiceId = serviceId, TrackingTestVersion, MachineName = machineName });
        }

        /// <summary>
        /// Moves the tracking row's stamp a minute on, as a copy that doesn't announce its writes would.
        /// </summary>
        static async Task WriteTrackingRowUnannouncedAsync(DbConnection connection, string provider, long trackingId)
        {
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE public.\"OServiceTracking2\" SET \"RecordLastChangedUtc\" = \"RecordLastChangedUtc\" + INTERVAL '1 minute' WHERE id = @TrackingId;",
                "UPDATE [dbo].[OServiceTracking2] SET [RecordLastChangedUtc] = DATEADD(MINUTE, 1, [RecordLastChangedUtc]) WHERE [id] = @TrackingId;"),
                new { TrackingId = trackingId });
        }

        /// <summary>
        /// Announces the tracking row's stamp in a unit of work of its own, which commits.
        /// </summary>
        static async Task AnnounceAsync(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, GcapWriterStatusStore store, string serviceId, string machineName, long trackingId)
        {
            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            Assert.Equal(1, await store.AnnounceTrackingWriteAsync(context, serviceId, machineName, trackingId, TestContext.Current.CancellationToken));
            await unitOfWork.CommitAsync();
        }

        /// <summary>
        /// Returns 1 if the copy's announced stamp equals the tracking row's stamp, compared in the database; otherwise 0.
        /// </summary>
        internal static async Task<int> CountAnnouncedAsync(DbConnection connection, string provider, string serviceId, string machineName, long trackingId)
        {
            return await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*) FROM gcap.\"WriterStatus\" w WHERE w.\"ServiceId\" = @ServiceId AND w.\"MachineName\" = @MachineName " +
                "AND w.\"LastTrackingUtc\" = (SELECT t.\"RecordLastChangedUtc\" FROM public.\"OServiceTracking2\" t WHERE t.id = @TrackingId);",
                "SELECT COUNT(*) FROM [gcap].[WriterStatus] w WHERE w.[ServiceId] = @ServiceId AND w.[MachineName] = @MachineName " +
                "AND w.[LastTrackingUtc] = (SELECT t.[RecordLastChangedUtc] FROM [dbo].[OServiceTracking2] t WHERE t.[id] = @TrackingId);"),
                new { ServiceId = serviceId, MachineName = machineName, TrackingId = trackingId });
        }

        static async Task<int> CountWriterGapsAsync(DbConnection connection, string provider, string serviceId)
        {
            return await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*) FROM gcap.\"WriterGap\" WHERE \"ServiceId\" = @ServiceId;",
                "SELECT COUNT(*) FROM [gcap].[WriterGap] WHERE [ServiceId] = @ServiceId;"), new { ServiceId = serviceId });
        }

        static async Task<WriterStatusRow> ReadWriterStatusAsync(DbConnection connection, string provider, string serviceId, string machineName)
        {
            return await connection.QuerySingleAsync<WriterStatusRow>(Sql(provider,
                "SELECT \"AdapterVersion\", \"Enabled\", \"StartedUtc\", \"HeartbeatUtc\", \"StoppedUtc\", \"LastTrackingUtc\", \"RecordLastChangedUtc\" FROM gcap.\"WriterStatus\" WHERE \"ServiceId\" = @ServiceId AND \"MachineName\" = @MachineName;",
                "SELECT [AdapterVersion], [Enabled], [StartedUtc], [HeartbeatUtc], [StoppedUtc], [LastTrackingUtc], [RecordLastChangedUtc] FROM [gcap].[WriterStatus] WHERE [ServiceId] = @ServiceId AND [MachineName] = @MachineName;"),
                new { ServiceId = serviceId, MachineName = machineName });
        }
    }
}
