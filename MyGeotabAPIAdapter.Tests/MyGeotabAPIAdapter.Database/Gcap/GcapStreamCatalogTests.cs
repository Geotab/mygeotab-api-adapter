using Dapper.Contrib.Extensions;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Models;
using System;
using System.Linq;
using System.Reflection;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapStreamCatalog"/>. The adapter's writers and the Cloud Analytics Publisher both read
    /// the catalog, and the publisher can't reference the adapter, so the catalog holds the service ids and column names
    /// as strings. These tests hold those strings to the adapter's own types: a misspelt service id would leave a stream
    /// that no service ever records, and a misspelt column would fail only when the publisher first read the table.
    /// </summary>
    public class GcapStreamCatalogTests
    {
        static readonly string[] DeviceFeedTables = { "LogRecords2", "StatusData2", "FaultData2" };
        static readonly string[] HundredMicrosecondKeyTables = { "FaultData2", "FaultDataLocations2" };

        [Fact]
        public void Streams_ListTwentyFourTablesOnceEach_WrittenByTwentyTwoServices()
        {
            var streams = GcapStreamCatalog.Streams;

            Assert.Equal(24, streams.Count);
            Assert.Equal(24, streams.Select(stream => stream.TableName).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(22, streams.Select(stream => stream.ServiceId).Distinct(StringComparer.Ordinal).Count());
        }

        [Fact]
        public void Streams_EachServiceId_IsAnAdapterServiceName()
        {
            var adapterServiceNames = Enum.GetNames<AdapterService>();

            var unknownServiceIds = GcapStreamCatalog.Streams
                .Select(stream => stream.ServiceId)
                .Where(serviceId => !adapterServiceNames.Contains(serviceId, StringComparer.Ordinal))
                .ToArray();

            Assert.Empty(unknownServiceIds);
        }

        [Theory]
        [InlineData(GcapTableClass.InsertOnlyFeed, 5)]
        [InlineData(GcapTableClass.Location, 2)]
        [InlineData(GcapTableClass.PartitionedUpsert, 10)]
        [InlineData(GcapTableClass.Reference, 7)]
        public void Streams_PerClass_HaveTheDocumentedCount(GcapTableClass tableClass, int expectedCount)
        {
            Assert.Equal(expectedCount, GcapStreamCatalog.Streams.Count(stream => stream.TableClass == tableClass));
        }

        [Fact]
        public void Streams_InsertOnlyFeeds_AreKeyedByDateTimeAndStampedOnCreation()
        {
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.TableClass == GcapTableClass.InsertOnlyFeed))
            {
                Assert.Equal("DateTime", stream.KeyColumn);
                Assert.Equal("RecordCreationTimeUtc", stream.StampColumn);
                Assert.NotEqual(GcapLocatorPolicy.None, stream.LocatorPolicy);
            }
        }

        [Fact]
        public void Streams_OnlyInsertOnlyFeeds_CarryALocator()
        {
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.TableClass != GcapTableClass.InsertOnlyFeed))
            {
                Assert.Equal(GcapLocatorPolicy.None, stream.LocatorPolicy);
            }
        }

        [Theory]
        [InlineData("LogRecords2", GcapLocatorPolicy.DeviceFeed)]
        [InlineData("StatusData2", GcapLocatorPolicy.DeviceFeed)]
        [InlineData("FaultData2", GcapLocatorPolicy.DeviceFeed)]
        [InlineData("BinaryData2", GcapLocatorPolicy.WindowsOnly)]
        [InlineData("AuditLogs2", GcapLocatorPolicy.KeyList)]
        public void Streams_InsertOnlyFeeds_HaveTheLocatorPolicyTheirIndexesSupport(string tableName, GcapLocatorPolicy expectedPolicy)
        {
            Assert.Equal(expectedPolicy, GcapStreamCatalog.GetByTableName(tableName).LocatorPolicy);
        }

        [Fact]
        public void Streams_ReferenceTables_HaveNoKeyAndAreStampedOnChange()
        {
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.TableClass == GcapTableClass.Reference))
            {
                Assert.Null(stream.KeyColumn);
                Assert.Null(stream.KeyPrecision);
                Assert.Equal("RecordLastChangedUtc", stream.StampColumn);
            }
        }

        [Fact]
        public void Streams_EveryPartitionedTable_HasAKeyColumnAndAPrecision()
        {
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.TableClass != GcapTableClass.Reference))
            {
                Assert.NotNull(stream.KeyColumn);
                Assert.NotNull(stream.KeyPrecision);
            }
        }

        [Fact]
        public void Streams_KeyPrecision_IsAHundredMicrosecondsOnlyWherePostgreSqlStoresFourDigits()
        {
            // PostgreSQL stores FaultData2.DateTime and FaultDataLocations2.DateTime as timestamp(4), which rounds to the
            // nearest 100 microseconds; every other key column keeps microseconds (and SQL Server's datetime2(7) keeps
            // more). A bound widened only to the microsecond on those two could miss a value the database rounded up.
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.KeyPrecision != null))
            {
                var expected = HundredMicrosecondKeyTables.Contains(stream.TableName)
                    ? GcapKeyPrecision.HundredMicroseconds
                    : GcapKeyPrecision.OneMicrosecond;
                Assert.True(expected == stream.KeyPrecision, $"{stream.TableName}: expected {expected}, found {stream.KeyPrecision}.");
            }
        }

        [Fact]
        public void Streams_WithAKeyList_KeepMicroseconds()
        {
            // A key list's keys are floored to the microsecond and read back with a range one microsecond wide, which
            // only finds a row whose column keeps microseconds.
            foreach (var stream in GcapStreamCatalog.Streams.Where(stream => stream.LocatorPolicy == GcapLocatorPolicy.KeyList))
            {
                Assert.Equal(GcapKeyPrecision.OneMicrosecond, stream.KeyPrecision);
            }
        }

        [Fact]
        public void Streams_EachTableAndColumn_ExistsOnTheAdapterModel()
        {
            var modelTypes = typeof(DbLogRecord2).Assembly.GetTypes()
                .Where(type => type.Namespace == typeof(DbLogRecord2).Namespace && type.GetCustomAttribute<TableAttribute>() != null)
                .ToArray();

            foreach (var stream in GcapStreamCatalog.Streams)
            {
                var models = modelTypes.Where(type => type.GetCustomAttribute<TableAttribute>().Name == stream.TableName).ToArray();
                Assert.True(models.Length == 1, $"{stream.TableName}: expected one model, found {models.Length}.");

                AssertDateTimeProperty(models[0], stream.StampColumn, stream.TableName);
                if (stream.KeyColumn != null)
                {
                    AssertDateTimeProperty(models[0], stream.KeyColumn, stream.TableName);
                }
            }
        }

        [Fact]
        public void GetByTableName_WithAStreamedTable_ReturnsItsStream()
        {
            var stream = GcapStreamCatalog.GetByTableName("Trips2");

            Assert.Equal("TripProcessor2", stream.ServiceId);
            Assert.Equal("Start", stream.KeyColumn);
            Assert.Equal(GcapTableClass.PartitionedUpsert, stream.TableClass);
        }

        [Theory]
        [InlineData("DeviceStatusInfo2")]
        [InlineData("logrecords2")]
        [InlineData("")]
        [InlineData(null)]
        public void GetByTableName_WithATableThatIsNotStreamed_Throws(string tableName)
        {
            var exception = Assert.Throws<ArgumentException>(() => GcapStreamCatalog.GetByTableName(tableName));

            Assert.Contains($"'{tableName}'", exception.Message);
        }

        [Fact]
        public void GetByServiceId_WithTheDvirService_ReturnsItsThreeStreamsInCatalogOrder()
        {
            var tableNames = GcapStreamCatalog.GetByServiceId("DVIRLogProcessor2").Select(stream => stream.TableName);

            Assert.Equal(new[] { "DVIRLogs2", "DVIRDefects2", "DVIRDefectRemarks2" }, tableNames);
        }

        [Theory]
        [InlineData("DatabaseMaintenanceService2")]
        [InlineData("LogRecordProcessor")]
        [InlineData("")]
        public void GetByServiceId_WithAServiceThatWritesNoStream_ReturnsNone(string serviceId)
        {
            Assert.Empty(GcapStreamCatalog.GetByServiceId(serviceId));
        }

        [Fact]
        public void DeviceFeedTables_AreExactlyTheTablesWithTheDeviceFeedPolicy()
        {
            var deviceFeedTables = GcapStreamCatalog.Streams
                .Where(stream => stream.LocatorPolicy == GcapLocatorPolicy.DeviceFeed)
                .Select(stream => stream.TableName);

            Assert.Equal(DeviceFeedTables, deviceFeedTables);
        }

        static void AssertDateTimeProperty(Type modelType, string propertyName, string tableName)
        {
            var property = modelType.GetProperty(propertyName);
            Assert.True(property != null, $"{tableName}: the model {modelType.Name} has no property {propertyName}.");
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            Assert.True(propertyType == typeof(DateTime), $"{tableName}.{propertyName}: expected DateTime, found {property.PropertyType.Name}.");
        }
    }
}
