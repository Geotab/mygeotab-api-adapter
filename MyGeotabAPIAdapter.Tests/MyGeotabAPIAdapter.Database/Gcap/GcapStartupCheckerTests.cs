using Dapper;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Logging;
using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapStartupChecker"/>'s report of missing objects and columns: an adapter switched on
    /// against a gcap that lacks something it writes must refuse to start, naming what's missing, rather than fail on the
    /// first batch.
    /// </summary>
    public class GcapStartupCheckerTests
    {
        static (string, string)[] AllRequiredColumns()
        {
            return GcapStartupChecker.RequiredColumns
                .SelectMany(entry => (entry.Value ?? new[] { "AnyColumn" }).Select(column => (entry.Key, column)))
                .ToArray();
        }

        [Fact]
        public void FindMissingColumns_WithEverythingPresent_FindsNone()
        {
            Assert.Empty(GcapStartupChecker.FindMissingColumns(AllRequiredColumns()));
        }

        [Fact]
        public void FindMissingColumns_NamesAMissingColumnAndAMissingObject()
        {
            var present = AllRequiredColumns()
                .Where(column => column != ("WriterStatus", "LastTrackingUtc") && column.Item1 != "PurgeSummary")
                .ToArray();

            var missing = GcapStartupChecker.FindMissingColumns(present);

            Assert.Equal(new[] { "gcap.PurgeSummary", "gcap.WriterStatus.LastTrackingUtc" }, missing.OrderBy(name => name, StringComparer.Ordinal));
        }

        [Fact]
        public void FindMissingColumns_ComparesNamesExactly()
        {
            // A case-sensitive SQL Server collation and PostgreSQL's quoted identifiers both make "stampmin" another column.
            var present = AllRequiredColumns().Select(column => column == ("BatchManifest", "StampMin") ? (column.Item1, "stampmin") : column).ToArray();

            Assert.Equal(new[] { "gcap.BatchManifest.StampMin" }, GcapStartupChecker.FindMissingColumns(present));
        }

        [Fact]
        public void CheckObjectsAndRights_LogsAndRethrowsAFailure()
        {
            var context = new Mock<MyGeotabAPIAdapter.Database.DataAccess.IGenericDatabaseUnitOfWorkContext<MyGeotabAPIAdapter.Database.DataAccess.AdapterDatabaseUnitOfWorkContext>>();
            context.SetupGet(c => c.ProviderType).Returns(DataAccessProviderType.NullValue);
            var exceptionHelper = new Mock<IExceptionHelper>();

            Assert.Throws<NotSupportedException>(() => new GcapStartupChecker(exceptionHelper.Object, new GcapManifestWriter(), context.Object).CheckObjectsAndRights());

            exceptionHelper.Verify(helper => helper.LogException(It.IsAny<NotSupportedException>(), NLogLogLevelName.Error, It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public void RequiredColumns_CoverEveryObjectTheAdapterWritesOrReads()
        {
            Assert.Equal(
                new[] { "BatchManifest", "MaintenanceRequest", "PublisherLease", "PurgeSummary", "RetirementHold", "WriterGap", "WriterStatus" },
                GcapStartupChecker.RequiredColumns.Keys.OrderBy(name => name, StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// Runs <see cref="GcapStartupChecker"/> against real databases: it passes on a fresh gcap install, as the adapter's
    /// own role too on PostgreSQL, and refuses, naming the object and the right, when the login can't make a write.
    /// Opt-in: see <see cref="GcapDatabaseTestSupport"/>. The probe's writes are rolled back.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapStartupCheckerDatabaseTests
    {
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task CheckObjectsAndRights_OnAFreshGcapInstall_PassesAndLeavesNothingBehind(string provider)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
            var before = await CountProbeRowsAsync(provider);

            await new GcapStartupChecker(new Mock<IExceptionHelper>().Object, new GcapManifestWriter(), context).CheckObjectsAndRightsAsync(TestContext.Current.CancellationToken);

            Assert.Equal(before, await CountProbeRowsAsync(provider));
        }

        [Fact]
        public async Task CheckObjectsAndRights_OnPostgreSqlAsTheAdaptersRole_Passes()
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync("PostgreSQL", "geotabadapter_client");

            await new GcapStartupChecker(new Mock<IExceptionHelper>().Object, new GcapManifestWriter(), context).CheckObjectsAndRightsAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task CheckObjectsAndRights_OnPostgreSqlAsARoleWithoutGcapGrants_RefusesNamingTheObjects()
        {
            // pg_monitor holds no right on gcap, which revokes everything from PUBLIC, so it sees none of its columns.
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync("PostgreSQL", "pg_monitor");

            var exception = await Assert.ThrowsAsync<Exception>(() => new GcapStartupChecker(new Mock<IExceptionHelper>().Object, new GcapManifestWriter(), context).CheckObjectsAndRightsAsync(TestContext.Current.CancellationToken));

            Assert.Contains("gcap.BatchManifest", exception.Message);
            Assert.Contains("EnableBatchManifest", exception.Message);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task CheckObjectsAndRights_WhenAWriteIsRefused_NamesTheObjectAndTheRight(string provider)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
            var refusingWriter = new Mock<IGcapManifestWriter>();
            refusingWriter
                .Setup(writer => writer.InsertBatchEntryAsync(It.IsAny<DbConnection>(), It.IsAny<DbTransaction>(), It.IsAny<DataAccessProviderType>(), It.IsAny<GcapManifestEntry>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("permission denied for table BatchManifest"));

            var exception = await Assert.ThrowsAsync<Exception>(() => new GcapStartupChecker(new Mock<IExceptionHelper>().Object, refusingWriter.Object, context).CheckObjectsAndRightsAsync(TestContext.Current.CancellationToken));

            Assert.Contains("'gcap.BatchManifest'", exception.Message);
            Assert.Contains("INSERT", exception.Message);
            Assert.IsType<InvalidOperationException>(exception.InnerException);
        }

        static async Task<int> CountProbeRowsAsync(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var providerType = GcapDatabaseTestSupport.ProviderType(provider);
            string Count(string table) => $"(SELECT COUNT(*) FROM {GcapDatabaseObjectNames.Qualify(table, providerType)})";
            return await connection.ExecuteScalarAsync<int>(
                $"SELECT {Count(GcapDatabaseObjectNames.BatchManifestTableName)} + {Count(GcapDatabaseObjectNames.PurgeSummaryTableName)} + {Count(GcapDatabaseObjectNames.WriterGapTableName)} + {Count(GcapDatabaseObjectNames.WriterStatusTableName)};");
        }
    }
}
