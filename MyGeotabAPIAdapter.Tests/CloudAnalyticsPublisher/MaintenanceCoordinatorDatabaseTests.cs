using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The coordinator against real databases, with the adapter's own <see cref="GcapMaintenanceRequestStore"/> writing
    /// the requests and judging the acknowledgements: a real long read cancelled through the gate, the request
    /// acknowledged once it ended and each refresh answered; a read that won't cancel, whose connection the gate closes,
    /// making the acknowledgement overdue so the adapter stops waiting while the heartbeat carries on and no second
    /// publisher can take the lease; a publisher starting mid-request starting paused; an abandoned request reopening the
    /// gate; a lost lease stopping the publisher, whose later writes change nothing; and the publisher's own PostgreSQL
    /// role running every statement. The coordinator's clock is fake and its ticks are run by the test. The tests need a
    /// scratch database whose lease and request rows no publisher or adapter is using, and put both rows back as seeded.
    /// Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class MaintenanceCoordinatorDatabaseTests
    {
        const string TestMachinePrefix = "GCAP-TEST-";
        const string PublisherMachine = "GCAP-TEST-PUBLISHER-A";
        const string OtherPublisherMachine = "GCAP-TEST-PUBLISHER-B";
        const string AdapterMachine = "GCAP-TEST-ADAPTER";

        sealed class RecordingStopper : IPublisherStopper
        {
            readonly CancellationTokenSource stopTokenSource = new();

            public List<(int ExitCode, string Reason)> Stops { get; } = [];
            public CancellationToken StopToken => stopTokenSource.Token;
            public int ExitCode => Stops.Count == 0 ? 0 : Stops[0].ExitCode;
            public void RefuseStart(string reason, Exception exception = null) => Stops.Add((1, reason));
            public void StopAtOnce(string reason, Exception exception = null) => Stops.Add((2, reason));
        }

        sealed class LeaseAcknowledgement
        {
            public Guid? AckRequestId { get; set; }
            public bool AckAnswersLatestRefresh { get; set; }
            public bool AckOverdue { get; set; }
            public int HeartbeatAgeSeconds { get; set; }
        }

        /// <summary>
        /// A publisher holding the lease, with its coordinator on a fake clock, and the adapter's store.
        /// </summary>
        sealed class Scene
        {
            public string Provider { get; init; }
            public ObservableTimeProvider Time { get; init; }
            public RecordingStopper Stopper { get; init; }
            public PublisherLeaseStore Store { get; init; }
            public GcapMaintenanceRequestStore Adapter { get; init; }
            public Guid LeaseId { get; init; }
            public ReadGate Gate { get; init; }
            public MaintenanceCoordinator Coordinator { get; init; }

            public async Task TickAfterAsync(int seconds)
            {
                Time.Advance(TimeSpan.FromSeconds(seconds));
                await Coordinator.TickAsync(TestContext.Current.CancellationToken);
            }

            public async Task TickForAsync(int seconds)
            {
                for (var elapsed = 0; elapsed < seconds; elapsed += MaintenanceCoordinator.PollSeconds)
                {
                    await TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                }
            }

            public Task<GcapPublisherState> AdapterViewAsync(Guid requestId) => Adapter.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken);
        }

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        static async Task<Scene> TakeLeaseAsync(string provider, string postgreSqlRole = null)
        {
            var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: postgreSqlRole));
            var identity = new PublisherIdentity(Guid.NewGuid(), PublisherMachine, 101, "5.3.0.0");
            Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(identity, false, TestContext.Current.CancellationToken)).Outcome);
            var time = new ObservableTimeProvider();
            var stopper = new RecordingStopper();
            // The reads in these tests run as the administrator, who may end their sessions.
            var gate = new ReadGate(time, new PublisherReadConnectionCloser(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider)));
            return new Scene
            {
                Provider = provider,
                Time = time,
                Stopper = stopper,
                Store = store,
                Adapter = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider)),
                LeaseId = identity.LeaseId,
                Gate = gate,
                Coordinator = new MaintenanceCoordinator(store, identity.LeaseId, gate, stopper, time),
            };
        }

        /// <summary>
        /// Starts a read that takes 30 seconds unless cancelled, through <paramref name="cancellationToken"/>.
        /// </summary>
        static Task StartLongReadAsync(string provider, DbConnection connection, CancellationToken cancellationToken)
        {
            return Task.Run(() => connection.ExecuteAsync(new CommandDefinition(Sql(provider, "SELECT pg_sleep(30);", "WAITFOR DELAY '00:00:30';"), null, null, 60, cancellationToken: cancellationToken)), CancellationToken.None);
        }

        /// <summary>
        /// Waits, in real time, for <paramref name="read"/> to end, whatever it ends with, and returns how long it took.
        /// </summary>
        static async Task<TimeSpan> WaitForReadToEndAsync(Task read, Stopwatch since, TimeSpan limit)
        {
            try
            {
                await read.WaitAsync(limit, TestContext.Current.CancellationToken);
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (Exception)
            {
                // Cancelled or broken: either way it ended.
            }
            return since.Elapsed;
        }

        /// <summary>
        /// Lets the read finish before its connection is disposed: disposing a connection whose command is still running
        /// on another thread hangs Npgsql.
        /// </summary>
        static async Task EndReadAsync(Task longRead, DbConnection readConnection)
        {
            if (longRead != null)
            {
                try
                {
                    await longRead.WaitAsync(TimeSpan.FromSeconds(40));
                }
                catch (Exception)
                {
                    // Ended, one way or another, or past saving.
                }
            }
            if (readConnection != null)
            {
                await readConnection.DisposeAsync();
            }
        }

        /// <summary>
        /// Waits, in real time, until the read's session runs no statement on the server, so it holds no locks, and checks
        /// that this happened well before the read's 30 seconds were up.
        /// </summary>
        static async Task WaitForStatementToEndOnServerAsync(DbConnection connection, string provider, int readSession, Stopwatch since)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*) FROM pg_stat_activity WHERE pid = @Session AND state <> 'idle';",
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @Session;"), new { Session = readSession }) != 0)
            {
                await Task.Delay(100, timeout.Token);
            }
            Assert.True(since.Elapsed < TimeSpan.FromSeconds(25), $"The read's statement was still running on the server {since.Elapsed.TotalSeconds:F0} seconds after it started.");
        }

        /// <summary>
        /// Waits until the database's clock reads later than the refresh time the publisher acknowledged. A refresh written
        /// within the same tick of that clock gets the same time, which the acknowledgement then answers too: SQL Server's
        /// clock can tick as coarsely as the system timer, about 16 milliseconds, and a test can get from a request to its
        /// refresh in less.
        /// </summary>
        static async Task WaitForDatabaseClockPastAcknowledgedRefreshAsync(DbConnection connection, string provider)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT CASE WHEN (clock_timestamp() AT TIME ZONE 'UTC') > \"AckRefreshedUtc\" THEN 1 ELSE 0 END FROM gcap.\"PublisherLease\" WHERE \"id\" = 1;",
                "SELECT CASE WHEN SYSUTCDATETIME() > [AckRefreshedUtc] THEN 1 ELSE 0 END FROM [gcap].[PublisherLease] WHERE [id] = 1;")) == 0)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ALongReadIsCancelledThroughTheGateAndTheRequestAcknowledgedOnceItEnds(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            DbConnection readConnection = null;
            Task longRead = null;
            try
            {
                var scene = await TakeLeaseAsync(provider);
                await scene.Coordinator.TickAsync(TestContext.Current.CancellationToken);
                Assert.True(scene.Gate.IsOpen);

                var read = await scene.Gate.EnterAsync(TestContext.Current.CancellationToken);
                readConnection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                read.AttachConnection(readConnection);
                var readSession = await readConnection.ExecuteScalarAsync<int>(Sql(provider, "SELECT pg_backend_pid();", "SELECT @@SPID;"));
                var running = Stopwatch.StartNew();
                longRead = StartLongReadAsync(provider, readConnection, read.Token);

                var requestId = await scene.Adapter.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.False(scene.Gate.IsOpen);
                Assert.Equal(new GcapPublisherState(true, false, PublisherMachine), await scene.AdapterViewAsync(requestId));

                Assert.InRange(await WaitForReadToEndAsync(longRead, running, TimeSpan.FromSeconds(20)), TimeSpan.Zero, TimeSpan.FromSeconds(15));
                await WaitForStatementToEndOnServerAsync(connection, provider, readSession, running);
                Assert.Equal(1, scene.Gate.OpenReadCount);
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.False((await scene.AdapterViewAsync(requestId)).IsAcknowledged);

                read.Dispose();
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.Equal(new GcapPublisherState(true, true, PublisherMachine), await scene.AdapterViewAsync(requestId));
                var acknowledgement = await ReadAcknowledgementAsync(connection, provider);
                Assert.Equal((requestId, true, false), (acknowledgement.AckRequestId, acknowledgement.AckAnswersLatestRefresh, acknowledgement.AckOverdue));

                // Each refresh is answered with the request's own refresh time.
                await WaitForDatabaseClockPastAcknowledgedRefreshAsync(connection, provider);
                Assert.True(await scene.Adapter.RefreshRequestAsync(requestId, TestContext.Current.CancellationToken));
                Assert.False((await ReadAcknowledgementAsync(connection, provider)).AckAnswersLatestRefresh);
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.True((await ReadAcknowledgementAsync(connection, provider)).AckAnswersLatestRefresh);

                Assert.True(await scene.Adapter.ReleaseAsync(requestId, TestContext.Current.CancellationToken));
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.True(scene.Gate.IsOpen);
                Assert.Empty(scene.Stopper.Stops);
            }
            finally
            {
                await EndReadAsync(longRead, readConnection);
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AReadThatWontCancelHasItsConnectionClosedAndMakesTheAcknowledgementOverdueWhileTheHeartbeatCarriesOn(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            DbConnection readConnection = null;
            Task longRead = null;
            try
            {
                var scene = await TakeLeaseAsync(provider);
                await scene.Coordinator.TickAsync(TestContext.Current.CancellationToken);

                // The read ignores the gate's token, and stays open until the test ends it.
                var stuck = await scene.Gate.EnterAsync(TestContext.Current.CancellationToken);
                readConnection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                stuck.AttachConnection(readConnection);
                var readSession = await readConnection.ExecuteScalarAsync<int>(Sql(provider, "SELECT pg_backend_pid();", "SELECT @@SPID;"));
                var running = Stopwatch.StartNew();
                longRead = StartLongReadAsync(provider, readConnection, CancellationToken.None);

                var requestId = await scene.Adapter.WriteRequestAsync(GcapMaintenanceOperation.Partition, AdapterMachine, TestContext.Current.CancellationToken);
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.False(scene.Gate.IsOpen);

                // The grace ends 10 seconds after the close: the gate closes the read's connection, which ends the read.
                // The fake clock reaches the grace's end at once, so wait until the read's statement is older than the
                // closer's guard against a reused connection, as it is after a real 10-second grace.
                Assert.Equal(TimeSpan.FromSeconds(ReadGate.CloseGraceSeconds), await scene.Time.WaitForTimerAsync());
                await Task.Delay(TimeSpan.FromSeconds(PublisherReadConnectionCloser.ReuseGuardSeconds + 1), TestContext.Current.CancellationToken);
                await scene.TickForAsync(ReadGate.CloseGraceSeconds);
                Assert.InRange(await WaitForReadToEndAsync(longRead, running, TimeSpan.FromSeconds(25)), TimeSpan.Zero, TimeSpan.FromSeconds(20));
                await WaitForStatementToEndOnServerAsync(connection, provider, readSession, running);

                // 60 seconds after the close, the acknowledgement is overdue: the adapter stops waiting.
                await scene.TickForAsync(MaintenanceCoordinator.AckDeadlineSeconds - ReadGate.CloseGraceSeconds - MaintenanceCoordinator.PollSeconds);
                Assert.False((await ReadAcknowledgementAsync(connection, provider)).AckOverdue);
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                var overdue = await ReadAcknowledgementAsync(connection, provider);
                Assert.True(overdue.AckOverdue);
                Assert.Null(overdue.AckRequestId);
                Assert.Equal(new GcapPublisherState(false, false, PublisherMachine), await scene.AdapterViewAsync(requestId));

                // The heartbeat carries on, so no second publisher can take the lease.
                await scene.TickForAsync(MaintenanceCoordinator.HeartbeatSeconds);
                Assert.InRange((await ReadAcknowledgementAsync(connection, provider)).HeartbeatAgeSeconds, 0, 10);
                var other = new PublisherIdentity(Guid.NewGuid(), OtherPublisherMachine, 202, "5.3.0.0");
                Assert.Equal(LeaseTakeOutcome.HeldFresh, (await scene.Store.TakeAsync(other, true, TestContext.Current.CancellationToken)).Outcome);

                // The read ends at last: the late acknowledgement clears the flag, and the adapter waits again.
                stuck.Dispose();
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.Equal(new GcapPublisherState(true, true, PublisherMachine), await scene.AdapterViewAsync(requestId));

                Assert.True(await scene.Adapter.ReleaseAsync(requestId, TestContext.Current.CancellationToken));
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.True(scene.Gate.IsOpen);
                Assert.Empty(scene.Stopper.Stops);
            }
            finally
            {
                await EndReadAsync(longRead, readConnection);
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task APublisherStartingDuringARequestStartsPausedAndAnAbandonedRequestReopensTheGate(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                // The adapter writes its request while no publisher is present.
                var adapter = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                Assert.False((await adapter.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken)).IsPresent);
                var requestId = await adapter.WriteRequestAsync(GcapMaintenanceOperation.StartupPartition, AdapterMachine, TestContext.Current.CancellationToken);

                var scene = await TakeLeaseAsync(provider);
                await scene.Coordinator.StartAsync(TestContext.Current.CancellationToken);
                Assert.False(scene.Gate.IsOpen);
                Assert.Equal(new GcapPublisherState(true, true, PublisherMachine), await scene.AdapterViewAsync(requestId));
                await scene.Coordinator.StopAsync();

                // The adapter stops mid-run: its request goes 11 minutes without a refresh.
                await connection.ExecuteAsync(Sql(provider,
                    "UPDATE gcap.\"MaintenanceRequest\" SET \"RefreshedUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '11 minutes' WHERE \"id\" = 1;",
                    "UPDATE [gcap].[MaintenanceRequest] SET [RefreshedUtc] = DATEADD(MINUTE, -11, SYSUTCDATETIME()) WHERE [id] = 1;"));
                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.True(scene.Gate.IsOpen);
                Assert.Empty(scene.Stopper.Stops);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ALostLeaseStopsThePublisherWhoseLaterWritesChangeNothing(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var scene = await TakeLeaseAsync(provider);
                await scene.Coordinator.TickAsync(TestContext.Current.CancellationToken);
                var requestId = await scene.Adapter.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);

                // The publisher freezes, its lease goes stale, and another machine takes it over.
                await connection.ExecuteAsync(Sql(provider,
                    "UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '130 seconds' WHERE \"id\" = 1;",
                    "UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = DATEADD(SECOND, -130, SYSUTCDATETIME()) WHERE [id] = 1;"));
                var successor = new PublisherIdentity(Guid.NewGuid(), OtherPublisherMachine, 202, "5.3.0.0");
                Assert.Equal(LeaseTakeOutcome.Taken, (await scene.Store.TakeAsync(successor, true, TestContext.Current.CancellationToken)).Outcome);

                await scene.TickAfterAsync(MaintenanceCoordinator.PollSeconds);
                Assert.Equal(2, Assert.Single(scene.Stopper.Stops).ExitCode);
                Assert.False(scene.Gate.IsOpen);

                Assert.False(await scene.Store.AcknowledgeAsync(scene.LeaseId, requestId, TestContext.Current.CancellationToken));
                Assert.False(await scene.Store.SetAckOverdueAsync(scene.LeaseId, TestContext.Current.CancellationToken));
                Assert.False(await scene.Store.HeartbeatAsync(scene.LeaseId, TestContext.Current.CancellationToken));
                var acknowledgement = await ReadAcknowledgementAsync(connection, provider);
                Assert.Equal((null, false), (acknowledgement.AckRequestId, acknowledgement.AckOverdue));
                Assert.Equal(new GcapPublisherState(true, false, OtherPublisherMachine), await scene.AdapterViewAsync(requestId));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSqlAsThePublishersRole_EveryCoordinatorStatementIsAllowed()
        {
            await using var connection = await OpenAndPrepareAsync("PostgreSQL");
            try
            {
                var scene = await TakeLeaseAsync("PostgreSQL", postgreSqlRole: "geotabpublisher_client");
                var requestId = await scene.Adapter.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                var state = await scene.Store.ReadCoordinatorStateAsync(scene.LeaseId, TestContext.Current.CancellationToken);
                Assert.True(state.LeaseHeld && state.RequestActive && state.RequestId == requestId && state.RequestAcknowledged == false);
                Assert.True(await scene.Store.SetAckOverdueAsync(scene.LeaseId, TestContext.Current.CancellationToken));
                Assert.True(await scene.Store.ClearAckOverdueAsync(scene.LeaseId, TestContext.Current.CancellationToken));
                Assert.True(await scene.Store.AcknowledgeAsync(scene.LeaseId, requestId, TestContext.Current.CancellationToken));
                Assert.True(await scene.Store.HeartbeatAsync(scene.LeaseId, TestContext.Current.CancellationToken));
                Assert.True((await scene.Store.ReadCoordinatorStateAsync(scene.LeaseId, TestContext.Current.CancellationToken)).RequestAcknowledged);
            }
            finally
            {
                await CleanUpAsync(connection, "PostgreSQL");
            }
        }

        static async Task<LeaseAcknowledgement> ReadAcknowledgementAsync(DbConnection connection, string provider)
        {
            return await connection.QuerySingleAsync<LeaseAcknowledgement>(Sql(provider,
                "SELECT l.\"AckRequestId\", COALESCE(l.\"AckRefreshedUtc\" = r.\"RefreshedUtc\", false) AS \"AckAnswersLatestRefresh\", l.\"AckOverdueUtc\" IS NOT NULL AS \"AckOverdue\", " +
                "CAST(FLOOR(EXTRACT(EPOCH FROM ((clock_timestamp() AT TIME ZONE 'UTC') - l.\"HeartbeatUtc\"))) AS integer) AS \"HeartbeatAgeSeconds\" " +
                "FROM gcap.\"PublisherLease\" l CROSS JOIN gcap.\"MaintenanceRequest\" r WHERE l.\"id\" = 1 AND r.\"id\" = 1;",
                "SELECT l.[AckRequestId], CAST(CASE WHEN l.[AckRefreshedUtc] = r.[RefreshedUtc] THEN 1 ELSE 0 END AS bit) AS [AckAnswersLatestRefresh], " +
                "CAST(CASE WHEN l.[AckOverdueUtc] IS NOT NULL THEN 1 ELSE 0 END AS bit) AS [AckOverdue], " +
                "CAST(DATEDIFF_BIG(MILLISECOND, l.[HeartbeatUtc], SYSUTCDATETIME()) / 1000 AS int) AS [HeartbeatAgeSeconds] " +
                "FROM [gcap].[PublisherLease] l CROSS JOIN [gcap].[MaintenanceRequest] r WHERE l.[id] = 1 AND r.[id] = 1;"));
        }

        /// <summary>
        /// Opens the scratch database and checks that no publisher holds its lease and no adapter has a request in place,
        /// other than what an earlier run of the gcap tests left (their machine names), which it puts back as seeded.
        /// </summary>
        static async Task<DbConnection> OpenAndPrepareAsync(string provider)
        {
            var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var inUse = await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT (SELECT COUNT(*) FROM gcap.\"PublisherLease\" WHERE \"LeaseId\" IS NOT NULL AND \"HeartbeatUtc\" IS NOT NULL AND COALESCE(\"MachineName\", '') NOT LIKE @Prefix) " +
                "+ (SELECT COUNT(*) FROM gcap.\"MaintenanceRequest\" WHERE \"State\" <> 0 AND COALESCE(\"MachineName\", '') NOT LIKE @Prefix);",
                "SELECT (SELECT COUNT(*) FROM [gcap].[PublisherLease] WHERE [LeaseId] IS NOT NULL AND [HeartbeatUtc] IS NOT NULL AND ISNULL([MachineName], N'') NOT LIKE @Prefix) " +
                "+ (SELECT COUNT(*) FROM [gcap].[MaintenanceRequest] WHERE [State] <> 0 AND ISNULL([MachineName], N'') NOT LIKE @Prefix);"),
                new { Prefix = TestMachinePrefix + "%" });
            if (inUse != 0)
            {
                await connection.DisposeAsync();
                Assert.Fail("A publisher holds this database's lease, or an adapter has a maintenance request in place. Point the tests at a scratch database.");
            }
            await CleanUpAsync(connection, provider);
            return connection;
        }

        /// <summary>
        /// Puts the lease and request rows back as the cumulative script seeds them.
        /// </summary>
        static async Task CleanUpAsync(DbConnection connection, string provider)
        {
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE gcap.\"PublisherLease\" SET \"LeaseId\" = NULL, \"MachineName\" = NULL, \"ProcessId\" = NULL, \"PublisherVersion\" = NULL, \"StartedUtc\" = NULL, " +
                "\"HeartbeatUtc\" = NULL, \"AckRequestId\" = NULL, \"AckRefreshedUtc\" = NULL, \"AckUtc\" = NULL, \"AckOverdueUtc\" = NULL WHERE \"id\" = 1; " +
                "UPDATE gcap.\"MaintenanceRequest\" SET \"RequestId\" = NULL, \"Operation\" = NULL, \"State\" = 0, \"MachineName\" = NULL, \"RequestedUtc\" = NULL, \"RefreshedUtc\" = NULL WHERE \"id\" = 1;",
                "UPDATE [gcap].[PublisherLease] SET [LeaseId] = NULL, [MachineName] = NULL, [ProcessId] = NULL, [PublisherVersion] = NULL, [StartedUtc] = NULL, " +
                "[HeartbeatUtc] = NULL, [AckRequestId] = NULL, [AckRefreshedUtc] = NULL, [AckUtc] = NULL, [AckOverdueUtc] = NULL WHERE [id] = 1; " +
                "UPDATE [gcap].[MaintenanceRequest] SET [RequestId] = NULL, [Operation] = NULL, [State] = 0, [MachineName] = NULL, [RequestedUtc] = NULL, [RefreshedUtc] = NULL WHERE [id] = 1;"));
        }
    }
}
