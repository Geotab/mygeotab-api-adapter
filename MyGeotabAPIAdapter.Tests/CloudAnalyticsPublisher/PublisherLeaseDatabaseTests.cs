using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="PublisherLeaseStore"/> against real databases: an empty lease taken from the database's clock and a
    /// second publisher refused, this machine's included; a stale lease taken on the same machine, and on another only with
    /// the override; a released lease taken by any machine without it; two publishers starting together, of which one
    /// wins; a lost lease, whose heartbeat and release then change nothing; no row; and the publisher's own PostgreSQL role
    /// running every statement. The tests need a scratch database whose lease and request rows no publisher or adapter is
    /// using, and put both rows back as seeded. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class PublisherLeaseDatabaseTests
    {
        const string TestMachinePrefix = "GCAP-TEST-";
        const string MachineA = "GCAP-TEST-PUBLISHER-A";
        const string MachineB = "GCAP-TEST-PUBLISHER-B";

        sealed class StoredLease
        {
            public Guid? LeaseId { get; set; }
            public string MachineName { get; set; }
            public int? ProcessId { get; set; }
            public string PublisherVersion { get; set; }
            public DateTime? StartedUtc { get; set; }
            public DateTime? HeartbeatUtc { get; set; }
            public Guid? AckRequestId { get; set; }
            public DateTime? AckRefreshedUtc { get; set; }
            public DateTime? AckUtc { get; set; }
            public DateTime? AckOverdueUtc { get; set; }
            public DateTime NowUtc { get; set; }
        }

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        static PublisherIdentity Identity(string machineName, int processId) => new(Guid.NewGuid(), machineName, processId, "5.3.0.0");

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Take_AnEmptyLeaseFromTheDatabasesClockAndRefusesEveryOtherProcess(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                // A released lease's leftovers, which the take clears.
                await connection.ExecuteAsync(Sql(provider,
                    "UPDATE gcap.\"PublisherLease\" SET \"AckRequestId\" = @Id, \"AckRefreshedUtc\" = TIMESTAMP '2026-01-01 00:00:00', \"AckUtc\" = TIMESTAMP '2026-01-01 00:00:00', \"AckOverdueUtc\" = TIMESTAMP '2026-01-01 00:00:00' WHERE \"id\" = 1;",
                    "UPDATE [gcap].[PublisherLease] SET [AckRequestId] = @Id, [AckRefreshedUtc] = '2026-01-01T00:00:00', [AckUtc] = '2026-01-01T00:00:00', [AckOverdueUtc] = '2026-01-01T00:00:00' WHERE [id] = 1;"),
                    new { Id = Guid.NewGuid() });

                var first = Identity(MachineA, 101);
                var taken = await store.TakeAsync(first, false, TestContext.Current.CancellationToken);
                Assert.Equal(LeaseTakeOutcome.Taken, taken.Outcome);
                Assert.Null(taken.Found.HeartbeatUtc);

                var lease = await ReadLeaseAsync(connection, provider);
                Assert.Equal((first.LeaseId, MachineA, 101, "5.3.0.0"), (lease.LeaseId, lease.MachineName, lease.ProcessId, lease.PublisherVersion));
                Assert.Equal(lease.StartedUtc, lease.HeartbeatUtc);
                Assert.InRange((lease.NowUtc - lease.HeartbeatUtc.Value).TotalSeconds, 0, 10);
                Assert.Equal((null, null, null, null), (lease.AckRequestId, lease.AckRefreshedUtc, lease.AckUtc, lease.AckOverdueUtc));

                foreach (var (identity, allowOtherMachine) in new[] { (Identity(MachineB, 202), false), (Identity(MachineB, 202), true), (Identity(MachineA, 102), false), (Identity(MachineA, 102), true) })
                {
                    var refused = await store.TakeAsync(identity, allowOtherMachine, TestContext.Current.CancellationToken);
                    Assert.Equal(LeaseTakeOutcome.HeldFresh, refused.Outcome);
                    Assert.Equal((first.LeaseId, MachineA, 101, true), (refused.Found.LeaseId, refused.Found.MachineName, refused.Found.ProcessId, refused.Found.IsFresh));
                    Assert.InRange(refused.Found.HeartbeatAgeSeconds.Value, 0, 10);
                }
                Assert.Equal(lease.HeartbeatUtc, (await ReadLeaseAsync(connection, provider)).HeartbeatUtc);
                Assert.Equal(first.LeaseId, (await ReadLeaseAsync(connection, provider)).LeaseId);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Take_AStaleLeaseOnThisMachineButAnotherMachinesOnlyWithTheOverride(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                // 110 seconds old is still fresh, even to this machine.
                var holder = await SimulateLeaseAsync(connection, provider, MachineA, 110);
                Assert.Equal(LeaseTakeOutcome.HeldFresh, (await store.TakeAsync(Identity(MachineA, 102), false, TestContext.Current.CancellationToken)).Outcome);

                holder = await SimulateLeaseAsync(connection, provider, MachineA, 130);
                var refused = await store.TakeAsync(Identity(MachineB, 202), false, TestContext.Current.CancellationToken);
                Assert.Equal(LeaseTakeOutcome.StaleOnAnotherMachine, refused.Outcome);
                Assert.Equal((holder, MachineA, false), (refused.Found.LeaseId, refused.Found.MachineName, refused.Found.IsFresh));
                Assert.InRange(refused.Found.HeartbeatAgeSeconds.Value, 130, 140);
                Assert.Equal(holder, (await ReadLeaseAsync(connection, provider)).LeaseId);

                var overriding = Identity(MachineB, 202);
                var takenOver = await store.TakeAsync(overriding, true, TestContext.Current.CancellationToken);
                Assert.Equal(LeaseTakeOutcome.Taken, takenOver.Outcome);
                Assert.Equal((holder, MachineA), (takenOver.Found.LeaseId, takenOver.Found.MachineName));
                var lease = await ReadLeaseAsync(connection, provider);
                Assert.Equal((overriding.LeaseId, MachineB), (lease.LeaseId, lease.MachineName));
                Assert.InRange((lease.NowUtc - lease.HeartbeatUtc.Value).TotalSeconds, 0, 10);

                await SimulateLeaseAsync(connection, provider, MachineA, 130);
                var restarted = Identity(MachineA, 103);
                Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(restarted, false, TestContext.Current.CancellationToken)).Outcome);
                Assert.Equal(restarted.LeaseId, (await ReadLeaseAsync(connection, provider)).LeaseId);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Release_ClearsTheHeartbeatSoAnyMachineTakesTheLeaseWithoutTheOverride(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                var first = Identity(MachineA, 101);
                Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(first, false, TestContext.Current.CancellationToken)).Outcome);
                await SetAckOverdueAsync(connection, provider);

                Assert.True(await store.ReleaseAsync(first.LeaseId, TestContext.Current.CancellationToken));
                var released = await ReadLeaseAsync(connection, provider);
                Assert.Equal((first.LeaseId, MachineA, null, null), (released.LeaseId, released.MachineName, released.HeartbeatUtc, released.AckOverdueUtc));

                var successor = Identity(MachineB, 202);
                var taken = await store.TakeAsync(successor, false, TestContext.Current.CancellationToken);
                Assert.Equal(LeaseTakeOutcome.Taken, taken.Outcome);
                Assert.Equal(first.LeaseId, taken.Found.LeaseId);
                Assert.Equal(successor.LeaseId, (await ReadLeaseAsync(connection, provider)).LeaseId);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task LostLease_HeartbeatAndReleaseChangeNothing(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                var first = Identity(MachineA, 101);
                Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(first, false, TestContext.Current.CancellationToken)).Outcome);
                Assert.True(await store.HeartbeatAsync(first.LeaseId, TestContext.Current.CancellationToken));

                // The first publisher freezes, its lease goes stale, and another machine takes it over.
                await connection.ExecuteAsync(Sql(provider,
                    "UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '130 seconds' WHERE \"id\" = 1;",
                    "UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = DATEADD(SECOND, -130, SYSUTCDATETIME()) WHERE [id] = 1;"));
                var successor = Identity(MachineB, 202);
                Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(successor, true, TestContext.Current.CancellationToken)).Outcome);
                await SetAckOverdueAsync(connection, provider);
                var before = await ReadLeaseAsync(connection, provider);

                Assert.False(await store.HeartbeatAsync(first.LeaseId, TestContext.Current.CancellationToken));
                Assert.False(await store.ReleaseAsync(first.LeaseId, TestContext.Current.CancellationToken));
                var after = await ReadLeaseAsync(connection, provider);
                Assert.Equal((successor.LeaseId, MachineB, before.HeartbeatUtc, before.AckOverdueUtc), (after.LeaseId, after.MachineName, after.HeartbeatUtc, after.AckOverdueUtc));
                Assert.NotNull(after.HeartbeatUtc);
                Assert.NotNull(after.AckOverdueUtc);

                Assert.True(await store.HeartbeatAsync(successor.LeaseId, TestContext.Current.CancellationToken));
                Assert.True((await ReadLeaseAsync(connection, provider)).HeartbeatUtc >= before.HeartbeatUtc);
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Take_PublishersStartingTogetherOnlyOneWins(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
                for (var round = 0; round < 5; round++)
                {
                    // Even rounds race for an empty lease, odd ones for a stale lease from machine A.
                    if (round % 2 == 1)
                    {
                        await SimulateLeaseAsync(connection, provider, MachineA, 130);
                    }
                    var identities = Enumerable.Range(0, 6).Select(index => Identity(index % 2 == 0 ? MachineA : MachineB, 300 + index)).ToArray();
                    using var start = new SemaphoreSlim(0);
                    var takes = identities.Select(identity => Task.Run(async () =>
                    {
                        await start.WaitAsync(TestContext.Current.CancellationToken);
                        return (identity, result: await new PublisherLeaseStore(context).TakeAsync(identity, true, TestContext.Current.CancellationToken));
                    }, TestContext.Current.CancellationToken)).ToArray();
                    start.Release(identities.Length);
                    var results = await Task.WhenAll(takes);

                    var winner = Assert.Single(results, take => take.result.Outcome == LeaseTakeOutcome.Taken);
                    Assert.All(results.Where(take => take != winner), take => Assert.Equal(LeaseTakeOutcome.HeldFresh, take.result.Outcome));
                    Assert.All(results.Where(take => take != winner), take => Assert.Equal(winner.identity.LeaseId, take.result.Found.LeaseId));
                    Assert.Equal(winner.identity.LeaseId, (await ReadLeaseAsync(connection, provider)).LeaseId);
                    await CleanUpAsync(connection, provider);
                }
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task Take_WithoutARowTakesNothing(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));
                await connection.ExecuteAsync(Sql(provider, "DELETE FROM gcap.\"PublisherLease\";", "DELETE FROM [gcap].[PublisherLease];"));
                var result = await store.TakeAsync(Identity(MachineA, 101), true, TestContext.Current.CancellationToken);
                Assert.Equal((LeaseTakeOutcome.NoRow, null), (result.Outcome, result.Found));
                Assert.Equal(0, await connection.ExecuteScalarAsync<int>(Sql(provider, "SELECT COUNT(*) FROM gcap.\"PublisherLease\";", "SELECT COUNT(*) FROM [gcap].[PublisherLease];")));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSqlAsThePublishersRole_EveryStatementIsAllowed()
        {
            await using var connection = await OpenAndPrepareAsync("PostgreSQL");
            try
            {
                var store = new PublisherLeaseStore(await GcapDatabaseTestSupport.CreateContextOrSkipAsync("PostgreSQL", postgreSqlRole: "geotabpublisher_client"));
                var identity = Identity(MachineA, 101);
                Assert.Equal(LeaseTakeOutcome.Taken, (await store.TakeAsync(identity, false, TestContext.Current.CancellationToken)).Outcome);
                Assert.Equal(LeaseTakeOutcome.HeldFresh, (await store.TakeAsync(Identity(MachineB, 202), false, TestContext.Current.CancellationToken)).Outcome);
                Assert.True(await store.HeartbeatAsync(identity.LeaseId, TestContext.Current.CancellationToken));
                Assert.True(await store.ReleaseAsync(identity.LeaseId, TestContext.Current.CancellationToken));
            }
            finally
            {
                await CleanUpAsync(connection, "PostgreSQL");
            }
        }

        /// <summary>
        /// Plays a publisher on <paramref name="machineName"/> holding the lease, its heartbeat
        /// <paramref name="heartbeatAgeSeconds"/> old by the database's clock; returns its lease id.
        /// </summary>
        static async Task<Guid> SimulateLeaseAsync(DbConnection connection, string provider, string machineName, int heartbeatAgeSeconds)
        {
            var leaseId = Guid.NewGuid();
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE gcap.\"PublisherLease\" SET \"LeaseId\" = @LeaseId, \"MachineName\" = @MachineName, \"ProcessId\" = 99, \"PublisherVersion\" = '5.3.0.0', " +
                "\"StartedUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - INTERVAL '1 hour', " +
                "\"HeartbeatUtc\" = (clock_timestamp() AT TIME ZONE 'UTC') - make_interval(secs => @HeartbeatAgeSeconds) WHERE \"id\" = 1;",
                "UPDATE [gcap].[PublisherLease] SET [LeaseId] = @LeaseId, [MachineName] = @MachineName, [ProcessId] = 99, [PublisherVersion] = N'5.3.0.0', " +
                "[StartedUtc] = DATEADD(HOUR, -1, SYSUTCDATETIME()), [HeartbeatUtc] = DATEADD(SECOND, -@HeartbeatAgeSeconds, SYSUTCDATETIME()) WHERE [id] = 1;"),
                new { LeaseId = leaseId, MachineName = machineName, HeartbeatAgeSeconds = heartbeatAgeSeconds });
            return leaseId;
        }

        static async Task SetAckOverdueAsync(DbConnection connection, string provider)
        {
            await connection.ExecuteAsync(Sql(provider,
                "UPDATE gcap.\"PublisherLease\" SET \"AckOverdueUtc\" = clock_timestamp() AT TIME ZONE 'UTC' WHERE \"id\" = 1;",
                "UPDATE [gcap].[PublisherLease] SET [AckOverdueUtc] = SYSUTCDATETIME() WHERE [id] = 1;"));
        }

        static async Task<StoredLease> ReadLeaseAsync(DbConnection connection, string provider)
        {
            return await connection.QuerySingleAsync<StoredLease>(Sql(provider,
                "SELECT \"LeaseId\", \"MachineName\", \"ProcessId\", \"PublisherVersion\", \"StartedUtc\", \"HeartbeatUtc\", \"AckRequestId\", \"AckRefreshedUtc\", \"AckUtc\", \"AckOverdueUtc\", clock_timestamp() AT TIME ZONE 'UTC' AS \"NowUtc\" FROM gcap.\"PublisherLease\" WHERE \"id\" = 1;",
                "SELECT [LeaseId], [MachineName], [ProcessId], [PublisherVersion], [StartedUtc], [HeartbeatUtc], [AckRequestId], [AckRefreshedUtc], [AckUtc], [AckOverdueUtc], SYSUTCDATETIME() AS [NowUtc] FROM [gcap].[PublisherLease] WHERE [id] = 1;"));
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
        /// Puts the lease and request rows back as the cumulative script seeds them, the lease's row included if a test
        /// deleted it.
        /// </summary>
        static async Task CleanUpAsync(DbConnection connection, string provider)
        {
            await connection.ExecuteAsync(Sql(provider,
                "INSERT INTO gcap.\"PublisherLease\" (\"id\") SELECT 1 WHERE NOT EXISTS (SELECT 1 FROM gcap.\"PublisherLease\" WHERE \"id\" = 1); " +
                "UPDATE gcap.\"PublisherLease\" SET \"LeaseId\" = NULL, \"MachineName\" = NULL, \"ProcessId\" = NULL, \"PublisherVersion\" = NULL, \"StartedUtc\" = NULL, " +
                "\"HeartbeatUtc\" = NULL, \"AckRequestId\" = NULL, \"AckRefreshedUtc\" = NULL, \"AckUtc\" = NULL, \"AckOverdueUtc\" = NULL WHERE \"id\" = 1; " +
                "UPDATE gcap.\"MaintenanceRequest\" SET \"RequestId\" = NULL, \"Operation\" = NULL, \"State\" = 0, \"MachineName\" = NULL, \"RequestedUtc\" = NULL, \"RefreshedUtc\" = NULL WHERE \"id\" = 1;",
                "IF NOT EXISTS (SELECT 1 FROM [gcap].[PublisherLease] WHERE [id] = 1) INSERT INTO [gcap].[PublisherLease] ([id]) VALUES (1); " +
                "UPDATE [gcap].[PublisherLease] SET [LeaseId] = NULL, [MachineName] = NULL, [ProcessId] = NULL, [PublisherVersion] = NULL, [StartedUtc] = NULL, " +
                "[HeartbeatUtc] = NULL, [AckRequestId] = NULL, [AckRefreshedUtc] = NULL, [AckUtc] = NULL, [AckOverdueUtc] = NULL WHERE [id] = 1; " +
                "UPDATE [gcap].[MaintenanceRequest] SET [RequestId] = NULL, [Operation] = NULL, [State] = 0, [MachineName] = NULL, [RequestedUtc] = NULL, [RefreshedUtc] = NULL WHERE [id] = 1;"));
        }
    }
}
