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
    /// Unit tests for <see cref="GcapMaintenanceRequestStore"/>: what it refuses before touching the database. Its statements
    /// run against real databases in <see cref="GcapMaintenanceRequestStoreDatabaseTests"/>.
    /// </summary>
    public class GcapMaintenanceRequestStoreTests
    {
        [Fact]
        public void TheStatements_RefuseAnUnsupportedProvider()
        {
            Assert.Throws<NotSupportedException>(() => GcapMaintenanceRequestStore.GetReadPublisherStateSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapMaintenanceRequestStore.GetWriteRequestSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapMaintenanceRequestStore.GetRefreshRequestSql(DataAccessProviderType.NullValue));
            Assert.Throws<NotSupportedException>(() => GcapMaintenanceRequestStore.GetReleaseSql(DataAccessProviderType.NullValue));
        }

        [Theory]
        [InlineData("", "ADAPTER-HOST")]
        [InlineData("Level2", "")]
        public async Task WriteRequest_RefusesAnEmptyOperationOrMachineName(string operation, string machineName)
        {
            var store = new GcapMaintenanceRequestStore(new Mock<IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>>(MockBehavior.Strict).Object);

            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteRequestAsync(operation, machineName, TestContext.Current.CancellationToken));
        }
    }
}
