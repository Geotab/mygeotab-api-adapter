using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapWriterStatusStore"/>'s statements and argument checks. Its behaviour against real
    /// databases is in <see cref="GcapWriterStatusStoreDatabaseTests"/>.
    /// </summary>
    public class GcapWriterStatusStoreTests
    {
        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL)]
        [InlineData(DataAccessProviderType.SQLServer)]
        public void GetInsertWriterGapsSql_HasOneValuesRowPerTable(DataAccessProviderType providerType)
        {
            var sql = GcapWriterStatusStore.GetInsertWriterGapsSql(providerType, 3);

            Assert.Contains("(VALUES (@TableName0), (@TableName1), (@TableName2))", sql);
            Assert.DoesNotContain("@TableName3", sql);
            Assert.Throws<ArgumentOutOfRangeException>(() => GcapWriterStatusStore.GetInsertWriterGapsSql(providerType, 0));
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL)]
        [InlineData(DataAccessProviderType.SQLServer)]
        public void GetMarkStoppedSql_NamesEachService(DataAccessProviderType providerType)
        {
            var sql = GcapWriterStatusStore.GetMarkStoppedSql(providerType, 2);

            Assert.Contains("IN (@ServiceId0, @ServiceId1)", sql);
            Assert.Throws<ArgumentOutOfRangeException>(() => GcapWriterStatusStore.GetMarkStoppedSql(providerType, 0));
        }

        [Fact]
        public void TheStatements_RefuseAnUnsupportedProvider()
        {
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetLockTrackingRowSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetInsertWriterGapsSql(DataAccessProviderType.NullValue, 1));
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetUpsertSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetAnnounceSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetRefreshHeartbeatSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapWriterStatusStore.GetMarkStoppedSql(DataAccessProviderType.NullValue, 1));
        }

        [Fact]
        public void TheUpsert_KeepsTheAnnouncedStamp()
        {
            // Clearing LastTrackingUtc at a start would make the copy's last announced write look unannounced until the
            // start's tracking refresh.
            Assert.DoesNotContain("LastTrackingUtc", GcapWriterStatusStore.GetUpsertSql(DataAccessProviderType.PostgreSQL));
            Assert.DoesNotContain("LastTrackingUtc", GcapWriterStatusStore.GetUpsertSql(DataAccessProviderType.SQLServer));
        }

        [Fact]
        public async Task WithNoServices_TheHeartbeatAndTheStop_TouchNoDatabase()
        {
            var store = new GcapWriterStatusStore(new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(MockBehavior.Strict).Object);

            Assert.Equal(0, await store.RefreshHeartbeatsAsync("ADAPTER-HOST-1", Array.Empty<string>(), TestContext.Current.CancellationToken));
            Assert.Equal(0, await store.MarkStoppedAsync("ADAPTER-HOST-1", Array.Empty<string>(), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task RecordStartAsync_RefusesMissingArgumentsBeforeTouchingTheDatabase()
        {
            var store = new GcapWriterStatusStore(new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(MockBehavior.Strict).Object);

            await Assert.ThrowsAsync<ArgumentNullException>(() => store.RecordStartAsync("TripProcessor2", "ADAPTER-HOST-1", "5.3.0.0", true, null, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => store.RecordStartAsync("", "ADAPTER-HOST-1", "5.3.0.0", true, Array.Empty<string>(), TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => store.RecordStartAsync("TripProcessor2", "", "5.3.0.0", true, Array.Empty<string>(), TestContext.Current.CancellationToken));
        }
    }
}
