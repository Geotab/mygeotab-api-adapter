using Dapper;
using MyGeotabAPIAdapter.Database;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="GcapMaintenanceRequestStore"/> against real databases, with the test playing the publisher by writing
    /// gcap.PublisherLease: a publisher is present only with a heartbeat within 120 seconds and no overdue acknowledgement;
    /// only a live acknowledgement of the current request counts; a request is written from the database's clock; a refresh
    /// or a release touches only its own request while it's requested, so a late refresh can't revive a released request;
    /// and the adapter's own PostgreSQL role may run every statement. The tests need a scratch database whose lease and
    /// request rows no publisher or adapter is using, and put both rows back as seeded. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapMaintenanceRequestStoreDatabaseTests
    {
        const string AdapterMachine = "GCAP-TEST-ADAPTER";
        const string PublisherMachine = "GCAP-TEST-PUBLISHER";

        sealed class RequestRow
        {
            public Guid? RequestId { get; set; }
            public string Operation { get; set; }
            public short State { get; set; }
            public string MachineName { get; set; }
            public DateTime? RequestedUtc { get; set; }
            public DateTime? RefreshedUtc { get; set; }
            public DateTime NowUtc { get; set; }
        }

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ReadPublisherState_CountsAPublisherPresentOnlyWithAFreshHeartbeatAndNoOverdueAcknowledgement(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                Assert.Equal(new GcapPublisherState(false, false, null), await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken));

                await SimulatePublisherAsync(connection, provider, 5);
                Assert.Equal(new GcapPublisherState(true, false, PublisherMachine), await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken));

                await SimulatePublisherAsync(connection, provider, 130);
                Assert.Equal(new GcapPublisherState(false, false, PublisherMachine), await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken));

                await SimulatePublisherAsync(connection, provider, 5, ackOverdue: true);
                Assert.False((await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken)).IsPresent);

                // A clean stop clears the heartbeat.
                await SimulatePublisherAsync(connection, provider, null);
                Assert.False((await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken)).IsPresent);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task WriteRequest_WritesANewRequestFromTheDatabasesClock(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                var firstRequestId = await store.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                var row = await ReadRequestAsync(connection, provider);
                Assert.Equal((firstRequestId, GcapMaintenanceOperation.Level2, (short)1, AdapterMachine), (row.RequestId.Value, row.Operation, row.State, row.MachineName));
                Assert.Equal(row.RequestedUtc, row.RefreshedUtc);
                Assert.InRange(row.RequestedUtc.Value, row.NowUtc.AddMinutes(-1), row.NowUtc);

                var secondRequestId = await store.WriteRequestAsync(GcapMaintenanceOperation.StartupPartition, AdapterMachine, TestContext.Current.CancellationToken);
                Assert.NotEqual(firstRequestId, secondRequestId);
                row = await ReadRequestAsync(connection, provider);
                Assert.Equal((secondRequestId, GcapMaintenanceOperation.StartupPartition), (row.RequestId.Value, row.Operation));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ReadPublisherState_CountsOnlyALiveAcknowledgementOfTheCurrentRequest(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                await SimulatePublisherAsync(connection, provider, 5);
                var requestId = await store.WriteRequestAsync(GcapMaintenanceOperation.Partition, AdapterMachine, TestContext.Current.CancellationToken);
                Assert.False((await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken)).IsAcknowledged);

                await AcknowledgeAsync(connection, provider, requestId, 0);
                Assert.Equal(new GcapPublisherState(true, true, PublisherMachine), await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken));
                Assert.False((await store.ReadPublisherStateAsync(null, TestContext.Current.CancellationToken)).IsAcknowledged);

                // An acknowledgement whose refresh time is within 2 minutes of the request's latest is live; one older isn't.
                await AcknowledgeAsync(connection, provider, requestId, 60);
                Assert.True((await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken)).IsAcknowledged);
                await AcknowledgeAsync(connection, provider, requestId, 180);
                Assert.False((await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken)).IsAcknowledged);

                // Another request's acknowledgement.
                await AcknowledgeAsync(connection, provider, Guid.NewGuid(), 0);
                Assert.False((await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken)).IsAcknowledged);

                // A request replaced since: the acknowledgement names the old one.
                await AcknowledgeAsync(connection, provider, requestId, 0);
                var nextRequestId = await store.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                Assert.False((await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken)).IsAcknowledged);
                Assert.False((await store.ReadPublisherStateAsync(nextRequestId, TestContext.Current.CancellationToken)).IsAcknowledged);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task RefreshAndRelease_TouchOnlyTheirOwnRequestWhileItIsRequested(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                var requestId = await store.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                var written = await ReadRequestAsync(connection, provider);

                await Task.Delay(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken);
                Assert.True(await store.RefreshRequestAsync(requestId, TestContext.Current.CancellationToken));
                var refreshed = await ReadRequestAsync(connection, provider);
                Assert.True(refreshed.RefreshedUtc > written.RefreshedUtc);
                Assert.Equal(written.RequestedUtc, refreshed.RequestedUtc);

                Assert.False(await store.RefreshRequestAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
                Assert.False(await store.ReleaseAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
                Assert.Equal(1, (await ReadRequestAsync(connection, provider)).State);

                Assert.True(await store.ReleaseAsync(requestId, TestContext.Current.CancellationToken));
                Assert.Equal(0, (await ReadRequestAsync(connection, provider)).State);

                // A refresh after the release, as a late timer tick would make: the request stays released.
                Assert.False(await store.RefreshRequestAsync(requestId, TestContext.Current.CancellationToken));
                var afterLateRefresh = await ReadRequestAsync(connection, provider);
                Assert.Equal(0, afterLateRefresh.State);
                Assert.Equal(refreshed.RefreshedUtc, afterLateRefresh.RefreshedUtc);
                Assert.False(await store.ReleaseAsync(requestId, TestContext.Current.CancellationToken));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSqlAsTheAdaptersRole_EveryStatementIsAllowed()
        {
            const string provider = "PostgreSQL";
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new GcapMaintenanceRequestStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, "geotabadapter_client"));
                await SimulatePublisherAsync(connection, provider, 5);

                var requestId = await store.WriteRequestAsync(GcapMaintenanceOperation.Level2, AdapterMachine, TestContext.Current.CancellationToken);
                await AcknowledgeAsync(connection, provider, requestId, 0);
                Assert.Equal(new GcapPublisherState(true, true, PublisherMachine), await store.ReadPublisherStateAsync(requestId, TestContext.Current.CancellationToken));
                Assert.True(await store.RefreshRequestAsync(requestId, TestContext.Current.CancellationToken));
                Assert.True(await store.ReleaseAsync(requestId, TestContext.Current.CancellationToken));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        /// <summary>
        /// Plays a publisher holding the lease, with a heartbeat <paramref name="heartbeatAgeSeconds"/> old by the
        /// database's clock (null for a clean stop) and, if <paramref name="ackOverdue"/>, an overdue acknowledgement.
        /// </summary>
        static async Task SimulatePublisherAsync(DbConnection connection, string provider, int? heartbeatAgeSeconds, bool ackOverdue = false)
        {
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE gcap.\"PublisherLease\" SET \"LeaseId\" = @LeaseId, \"MachineName\" = @PublisherMachine, " +
                "\"HeartbeatUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - make_interval(secs => @HeartbeatAgeSeconds), " +
                "\"AckOverdueUtc\" = CASE WHEN @AckOverdue THEN clock_timestamp() AT TIME ZONE 'UTC' END WHERE \"id\" = 1;",
                "UPDATE [gcap].[PublisherLease] SET [LeaseId] = @LeaseId, [MachineName] = @PublisherMachine, " +
                "[HeartbeatUtc] = DATEADD(SECOND, -@HeartbeatAgeSeconds, SYSUTCDATETIME()), " +
                "[AckOverdueUtc] = CASE WHEN @AckOverdue = 1 THEN SYSUTCDATETIME() END WHERE [id] = 1;"),
                new { LeaseId = Guid.NewGuid(), PublisherMachine, HeartbeatAgeSeconds = heartbeatAgeSeconds, AckOverdue = ackOverdue });
        }

        /// <summary>
        /// Plays the publisher acknowledging <paramref name="requestId"/>, its refresh time <paramref name="lagSeconds"/>
        /// older than the request's latest.
        /// </summary>
        static async Task AcknowledgeAsync(DbConnection connection, string provider, Guid requestId, int lagSeconds)
        {
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE gcap.\"PublisherLease\" SET \"AckRequestId\" = @RequestId, \"AckUtc\" = clock_timestamp() AT TIME ZONE 'UTC', " +
                "\"AckRefreshedUtc\" = (SELECT r.\"RefreshedUtc\" FROM gcap.\"MaintenanceRequest\" r WHERE r.\"id\" = 1) - make_interval(secs => @LagSeconds) WHERE \"id\" = 1;",
                "UPDATE [gcap].[PublisherLease] SET [AckRequestId] = @RequestId, [AckUtc] = SYSUTCDATETIME(), " +
                "[AckRefreshedUtc] = DATEADD(SECOND, -@LagSeconds, (SELECT r.[RefreshedUtc] FROM [gcap].[MaintenanceRequest] r WHERE r.[id] = 1)) WHERE [id] = 1;"),
                new { RequestId = requestId, LagSeconds = lagSeconds });
        }

        static async Task<RequestRow> ReadRequestAsync(DbConnection connection, string provider)
        {
            return await connection.QuerySingleAsync<RequestRow>(Sql(provider,
                "SELECT \"RequestId\", \"Operation\", \"State\", \"MachineName\", \"RequestedUtc\", \"RefreshedUtc\", clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\" FROM gcap.\"MaintenanceRequest\" WHERE \"id\" = 1;",
                "SELECT [RequestId], [Operation], [State], [MachineName], [RequestedUtc], [RefreshedUtc], SYSUTCDATETIME() AS [NowUtc] FROM [gcap].[MaintenanceRequest] WHERE [id] = 1;"));
        }

        /// <summary>
        /// Opens the scratch database and checks that no publisher holds its lease and no adapter has a request in place,
        /// other than what an earlier run of these tests left (their machine names), which it puts back as seeded.
        /// </summary>
        static async Task<DbConnection> OpenAndPrepareAsync(string provider)
        {
            var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var inUse = await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT (SELECT COUNT(*) FROM gcap.\"PublisherLease\" WHERE \"LeaseId\" IS NOT NULL AND \"MachineName\" IS DISTINCT FROM @PublisherMachine) " +
                "+ (SELECT COUNT(*) FROM gcap.\"MaintenanceRequest\" WHERE \"State\" <> 0 AND \"MachineName\" IS DISTINCT FROM @AdapterMachine);",
                "SELECT (SELECT COUNT(*) FROM [gcap].[PublisherLease] WHERE [LeaseId] IS NOT NULL AND ([MachineName] IS NULL OR [MachineName] <> @PublisherMachine)) " +
                "+ (SELECT COUNT(*) FROM [gcap].[MaintenanceRequest] WHERE [State] <> 0 AND ([MachineName] IS NULL OR [MachineName] <> @AdapterMachine));"),
                new { PublisherMachine, AdapterMachine });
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
