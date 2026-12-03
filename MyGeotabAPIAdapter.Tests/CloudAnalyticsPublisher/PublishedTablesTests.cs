using Microsoft.Extensions.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.Database;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The 29 published tables: the 24 streamed tables of the shared stream catalog, in its order, then the 5 snapshot
    /// tables; looked up without regard to case, as configuration keys are, and returned under the database's spelling.
    /// </summary>
    public class PublishedTablesTests
    {
        [Fact]
        public void All_IsTheCatalogsStreamedTablesThenTheFiveSnapshotTables()
        {
            Assert.Equal(29, PublishedTables.All.Count);
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName), PublishedTables.All.Take(24).Select(table => table.TableName));
            Assert.Equal(["DeviceStatusInfo2", "DutyStatusAvailabilities2", "DiagnosticIds2", "DefectSeverities2", "RepairStatuses2"], PublishedTables.All.Skip(24).Select(table => table.TableName));
            Assert.Equal(29, PublishedTables.All.Select(table => table.TableName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void All_HasFiveInsertOnlyTwoLocationTenUpsertSevenReferenceAndFiveSnapshotTables()
        {
            var counts = PublishedTables.All.GroupBy(table => table.TableClass).ToDictionary(group => group.Key, group => group.Count());
            Assert.Equal(5, counts[PublishedTableClass.InsertOnlyFeed]);
            Assert.Equal(2, counts[PublishedTableClass.Location]);
            Assert.Equal(10, counts[PublishedTableClass.PartitionedUpsert]);
            Assert.Equal(7, counts[PublishedTableClass.Reference]);
            Assert.Equal(5, counts[PublishedTableClass.FullExport]);
        }

        [Theory]
        [InlineData("LogRecords2", "LogRecords2")]
        [InlineData("logrecords2", "LogRecords2")]
        [InlineData(" DVIRDEFECTS2 ", "DVIRDefects2")]
        [InlineData("repairstatuses2", "RepairStatuses2")]
        public void TryGet_MatchesWithoutRegardToCaseAndReturnsTheDatabasesSpelling(string name, string expected)
        {
            Assert.True(PublishedTables.TryGet(name, out var table));
            Assert.Equal(expected, table.TableName);
        }

        [Theory]
        [InlineData("EntityMetadata2")]
        [InlineData("stg_Devices2")]
        [InlineData("LogRecords")]
        [InlineData("")]
        [InlineData(null)]
        public void TryGet_RefusesATableThatIsNotPublished(string name)
        {
            Assert.False(PublishedTables.TryGet(name, out _));
        }

        [Fact]
        public void ShippedSettings_ListEveryPublishedTableSwitchedOn()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && File.Exists(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.sln")) == false)
            {
                directory = directory.Parent;
            }
            Assert.True(directory != null, $"Could not find MyGeotabAPIAdapter.sln above {AppContext.BaseDirectory}.");
            var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(directory.FullName, "MyGeotabAPIAdapter.CloudAnalyticsPublisher", "appsettings.json")).Build();

            var tables = configuration.GetSection("PublisherSettings:Tables").GetChildren().ToList();
            Assert.Equal(PublishedTables.All.Select(table => table.TableName).Order(StringComparer.Ordinal), tables.Select(table => table.Key).Order(StringComparer.Ordinal));
            Assert.All(tables, table => Assert.Equal("True", table.Value));
        }
    }
}
