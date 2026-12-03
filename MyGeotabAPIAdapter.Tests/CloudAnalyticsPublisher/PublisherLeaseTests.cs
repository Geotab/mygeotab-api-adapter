using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The lease without a database: who may take it, the statements (every write after the take conditioned on the lease
    /// id, every time from the database's clock), the refusals and warnings, and <see cref="PublisherLease"/> on a fake
    /// store.
    /// </summary>
    public class PublisherLeaseTests
    {
        const string ThisMachine = "PUBLISHER-A";
        const string OtherMachine = "PUBLISHER-B";

        static LeaseRow Row(string machineName, bool hasHeartbeat, bool isFresh, int? ageSeconds = null)
        {
            return new LeaseRow
            {
                LeaseId = Guid.NewGuid(),
                MachineName = machineName,
                ProcessId = 4242,
                PublisherVersion = "5.3.0.0",
                StartedUtc = new DateTime(2026, 10, 14, 8, 30, 0),
                HeartbeatUtc = hasHeartbeat ? new DateTime(2026, 10, 14, 9, 0, 0) : null,
                IsFresh = isFresh,
                HeartbeatAgeSeconds = hasHeartbeat ? ageSeconds ?? (isFresh ? 7 : 300) : null,
            };
        }

        [Fact]
        public void Decide_AnEmptyLeaseIsAnyonesAFreshOneNoOnesAndAStaleOneOnlyThisMachinesWithoutTheOverride()
        {
            Assert.Equal(LeaseTakeOutcome.NoRow, PublisherLeaseStore.Decide(null, ThisMachine, true));

            // Empty: never held, or released by a clean stop, on any machine.
            Assert.Equal(LeaseTakeOutcome.Taken, PublisherLeaseStore.Decide(Row(null, false, false), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.Taken, PublisherLeaseStore.Decide(Row(OtherMachine, false, false), ThisMachine, false));

            // Fresh: another process, this machine's included, and the override doesn't change it.
            Assert.Equal(LeaseTakeOutcome.HeldFresh, PublisherLeaseStore.Decide(Row(ThisMachine, true, true), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.HeldFresh, PublisherLeaseStore.Decide(Row(OtherMachine, true, true), ThisMachine, true));

            // Stale.
            Assert.Equal(LeaseTakeOutcome.Taken, PublisherLeaseStore.Decide(Row(ThisMachine, true, false), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.Taken, PublisherLeaseStore.Decide(Row(null, true, false), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.StaleOnAnotherMachine, PublisherLeaseStore.Decide(Row(OtherMachine, true, false), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.StaleOnAnotherMachine, PublisherLeaseStore.Decide(Row("publisher-a", true, false), ThisMachine, false));
            Assert.Equal(LeaseTakeOutcome.Taken, PublisherLeaseStore.Decide(Row(OtherMachine, true, false), ThisMachine, true));
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL, "\"LeaseId\" = @LeaseId", "clock_timestamp() AT TIME ZONE 'UTC'")]
        [InlineData(DataAccessProviderType.SQLServer, "[LeaseId] = @LeaseId", "SYSUTCDATETIME()")]
        public void Statements_ConditionEveryWriteAfterTheTakeOnTheLeaseIdAndTakeTimesFromTheDatabase(DataAccessProviderType providerType, string leaseCondition, string databaseClock)
        {
            foreach (var sql in new[] { PublisherLeaseStore.GetHeartbeatSql(providerType), PublisherLeaseStore.GetReleaseSql(providerType) })
            {
                Assert.Contains($"WHERE {(providerType == DataAccessProviderType.PostgreSQL ? "\"id\"" : "[id]")} = 1 AND {leaseCondition}", sql);
            }
            Assert.Contains(databaseClock, PublisherLeaseStore.GetHeartbeatSql(providerType));
            Assert.Contains(databaseClock, PublisherLeaseStore.GetTakeSql(providerType));
            Assert.Contains(databaseClock, PublisherLeaseStore.GetLockSql(providerType));
            foreach (var sql in new[] { PublisherLeaseStore.GetTakeSql(providerType), PublisherLeaseStore.GetHeartbeatSql(providerType), PublisherLeaseStore.GetReleaseSql(providerType) })
            {
                Assert.DoesNotContain("@Now", sql.Replace("@NowUtc", string.Empty));
                Assert.Equal(providerType == DataAccessProviderType.SQLServer, sql.EndsWith("SELECT @@ROWCOUNT;", StringComparison.Ordinal));
            }
        }

        [Fact]
        public void TakeStatement_TakesOnlyAnEmptyLeaseOrAStaleOneTheMachineRuleAllowsAndClearsTheAcknowledgement()
        {
            var postgreSql = PublisherLeaseStore.GetTakeSql(DataAccessProviderType.PostgreSQL);
            Assert.Contains("WHERE \"id\" = 1 AND (\"HeartbeatUtc\" IS NULL OR (\"HeartbeatUtc\" < c.\"NowUtc\" - INTERVAL '120 seconds' AND (\"MachineName\" IS NULL OR \"MachineName\" = @MachineName OR @AllowOtherMachine)));", postgreSql);
            Assert.Contains("\"StartedUtc\" = c.\"NowUtc\", \"HeartbeatUtc\" = c.\"NowUtc\", \"AckRequestId\" = NULL, \"AckRefreshedUtc\" = NULL, \"AckUtc\" = NULL, \"AckOverdueUtc\" = NULL", postgreSql);
            Assert.Contains("FOR UPDATE", PublisherLeaseStore.GetLockSql(DataAccessProviderType.PostgreSQL));

            var sqlServer = PublisherLeaseStore.GetTakeSql(DataAccessProviderType.SQLServer);
            Assert.Contains("WHERE [id] = 1 AND ([HeartbeatUtc] IS NULL OR ([HeartbeatUtc] < DATEADD(SECOND, -120, @NowUtc) AND ([MachineName] IS NULL OR [MachineName] = @MachineName OR @AllowOtherMachine = 1)));", sqlServer);
            Assert.Contains("[StartedUtc] = @NowUtc, [HeartbeatUtc] = @NowUtc, [AckRequestId] = NULL, [AckRefreshedUtc] = NULL, [AckUtc] = NULL, [AckOverdueUtc] = NULL", sqlServer);
            Assert.Contains("WITH (UPDLOCK, HOLDLOCK)", PublisherLeaseStore.GetLockSql(DataAccessProviderType.SQLServer));
        }

        [Fact]
        public void ReleaseStatement_ClearsTheHeartbeatAndAnyOverdueAcknowledgement()
        {
            Assert.StartsWith("UPDATE gcap.\"PublisherLease\" SET \"HeartbeatUtc\" = NULL, \"AckOverdueUtc\" = NULL WHERE", PublisherLeaseStore.GetReleaseSql(DataAccessProviderType.PostgreSQL));
            Assert.StartsWith("UPDATE [gcap].[PublisherLease] SET [HeartbeatUtc] = NULL, [AckOverdueUtc] = NULL WHERE", PublisherLeaseStore.GetReleaseSql(DataAccessProviderType.SQLServer));
        }

        [Fact]
        public void Refusals_NameTheHolderAndWhatToDo()
        {
            var noRow = PublisherLease.GetRefusal(new LeaseTakeResult(LeaseTakeOutcome.NoRow, null), ThisMachine);
            Assert.Contains("gcap.PublisherLease has no row", noRow);

            var otherMachine = PublisherLease.GetRefusal(new LeaseTakeResult(LeaseTakeOutcome.HeldFresh, Row(OtherMachine, true, true)), ThisMachine);
            Assert.Equal("Another Cloud Analytics Publisher holds the lease on this adapter database: process 4242 on PUBLISHER-B, version 5.3.0.0, started 2026-10-14 08:30:00 UTC, last heartbeat 7 seconds ago. Only one publisher may run per adapter database. Stop the other one; if it stopped without releasing the lease (a crash or a kill), the lease expires 120 seconds after its last heartbeat, and the next start takes it.", otherMachine);
            Assert.Contains("process 4242 on this machine, PUBLISHER-A,", PublisherLease.GetRefusal(new LeaseTakeResult(LeaseTakeOutcome.HeldFresh, Row(ThisMachine, true, true)), ThisMachine));

            var stale = PublisherLease.GetRefusal(new LeaseTakeResult(LeaseTakeOutcome.StaleOnAnotherMachine, Row(OtherMachine, true, false, 130)), ThisMachine);
            Assert.Contains("on another machine, PUBLISHER-B (process 4242), whose last heartbeat was 130 seconds ago", stale);
            Assert.Contains("set OverrideSettings:DisableMachineNameValidation to true", stale);
        }

        [Fact]
        public void Warnings_NameATakeoverAndTheOverride()
        {
            Assert.Null(PublisherLease.GetTakeoverWarning(null, ThisMachine));
            Assert.Null(PublisherLease.GetTakeoverWarning(Row(OtherMachine, false, false), ThisMachine));
            Assert.Equal("Took over the stale lease of an earlier publisher process on this machine (process 4242, last heartbeat 300 seconds ago), which stopped without releasing it: a crash or a kill.", PublisherLease.GetTakeoverWarning(Row(ThisMachine, true, false), ThisMachine));
            var otherMachine = PublisherLease.GetTakeoverWarning(Row(OtherMachine, true, false), ThisMachine);
            Assert.StartsWith("Took over the stale lease of the publisher on PUBLISHER-B (process 4242, last heartbeat 300 seconds ago), because machine-name validation is off.", otherMachine);
            Assert.Contains("OverrideSettings:DisableMachineNameValidation is true", PublisherLease.GetOverrideWarning());
        }

        sealed class FakeLeaseStore : IPublisherLeaseStore
        {
            public LeaseTakeResult TakeResult { get; set; } = new(LeaseTakeOutcome.Taken, null);
            public bool? AllowOtherMachine { get; private set; }
            public List<Guid> Heartbeats { get; } = [];
            public List<Guid> Releases { get; } = [];
            public bool Holds { get; set; } = true;

            public Task<LeaseTakeResult> TakeAsync(PublisherIdentity identity, bool allowOtherMachine, CancellationToken cancellationToken)
            {
                AllowOtherMachine = allowOtherMachine;
                return Task.FromResult(TakeResult);
            }

            public Task<bool> HeartbeatAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Heartbeats.Add(leaseId);
                return Task.FromResult(Holds);
            }

            public Task<bool> ReleaseAsync(Guid leaseId, CancellationToken cancellationToken)
            {
                Releases.Add(leaseId);
                return Task.FromResult(Holds);
            }

            public Task<CoordinatorState> ReadCoordinatorStateAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> AcknowledgeAsync(Guid leaseId, Guid requestId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> SetAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<bool> ClearAckOverdueAsync(Guid leaseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        [Fact]
        public async Task Lease_TakenRenewsAndReleasesUnderItsOwnId()
        {
            var store = new FakeLeaseStore();
            var lease = new PublisherLease(store);
            var identity = new PublisherIdentity(Guid.NewGuid(), ThisMachine, 4242, "5.3.0.0");

            await Assert.ThrowsAsync<InvalidOperationException>(() => lease.HeartbeatAsync(TestContext.Current.CancellationToken));
            Assert.False(await lease.ReleaseAsync(TestContext.Current.CancellationToken));
            Assert.Empty(store.Releases);

            await lease.TakeAsync(identity, disableMachineNameValidation: true, TestContext.Current.CancellationToken);
            Assert.True(store.AllowOtherMachine);
            Assert.Equal(identity.LeaseId, lease.LeaseId);

            Assert.True(await lease.HeartbeatAsync(TestContext.Current.CancellationToken));
            Assert.True(await lease.ReleaseAsync(TestContext.Current.CancellationToken));
            store.Holds = false;
            Assert.False(await lease.HeartbeatAsync(TestContext.Current.CancellationToken));
            Assert.False(await lease.ReleaseAsync(TestContext.Current.CancellationToken));
            Assert.Equal([identity.LeaseId, identity.LeaseId], store.Heartbeats);
            Assert.Equal([identity.LeaseId, identity.LeaseId], store.Releases);
        }

        [Theory]
        [InlineData(LeaseTakeOutcome.HeldFresh)]
        [InlineData(LeaseTakeOutcome.StaleOnAnotherMachine)]
        [InlineData(LeaseTakeOutcome.NoRow)]
        public async Task Lease_NotTakenRefusesTheStartAndHoldsNothing(LeaseTakeOutcome outcome)
        {
            var found = outcome == LeaseTakeOutcome.NoRow ? null : Row(OtherMachine, true, outcome == LeaseTakeOutcome.HeldFresh);
            var store = new FakeLeaseStore { TakeResult = new LeaseTakeResult(outcome, found) };
            var lease = new PublisherLease(store);

            var refusal = await Assert.ThrowsAsync<StartupRefusedException>(() => lease.TakeAsync(new PublisherIdentity(Guid.NewGuid(), ThisMachine, 1, "5.3.0.0"), false, TestContext.Current.CancellationToken));
            Assert.Equal(PublisherLease.GetRefusal(store.TakeResult, ThisMachine), refusal.Message);
            Assert.False(store.AllowOtherMachine);
            Assert.Null(lease.LeaseId);
            Assert.False(await lease.ReleaseAsync(TestContext.Current.CancellationToken));
            Assert.Empty(store.Releases);
        }

        [Fact]
        public void Identity_IsThisProcessWithANewLeaseId()
        {
            var first = PublisherLease.CreateIdentity();
            var second = PublisherLease.CreateIdentity();
            Assert.Equal(Environment.MachineName, first.MachineName);
            Assert.Equal(Environment.ProcessId, first.ProcessId);
            Assert.Equal(typeof(PublisherLease).Assembly.GetName().Version.ToString(), first.PublisherVersion);
            Assert.NotEqual(first.LeaseId, second.LeaseId);
        }
    }
}
