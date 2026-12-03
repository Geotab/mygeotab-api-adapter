using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The 29 declarations as reviewed: the published tables in order, 402 adapter columns with the types both engines'
    /// columns map to, every key a declared column, the keys as the design's table lists them, and the streamed tables'
    /// keys and stamps as the stream catalog the adapter writes by. The database tests compare them with both engines.
    /// </summary>
    public class TableDeclarationsTests
    {
        static readonly Dictionary<string, int> ColumnCounts = new()
        {
            ["AuditLogs2"] = 8, ["BinaryData2"] = 9, ["ChargeEvents2"] = 22, ["DVIRDefectRemarks2"] = 8, ["DVIRDefects2"] = 16,
            ["DVIRLogs2"] = 25, ["DefectSeverities2"] = 2, ["DeviceStatusInfo2"] = 14, ["Devices2"] = 18, ["DiagnosticIds2"] = 6,
            ["Diagnostics2"] = 15, ["DriverChanges2"] = 8, ["DutyStatusAvailabilities2"] = 20, ["DutyStatusLogs2"] = 34,
            ["ExceptionEvents2"] = 14, ["FaultData2"] = 29, ["FaultDataLocations2"] = 11, ["FuelAndEnergyUsed2"] = 10, ["Groups2"] = 9,
            ["LogRecords2"] = 8, ["RepairStatuses2"] = 2, ["Rules2"] = 12, ["ShipmentLogs2"] = 12, ["StatusData2"] = 7,
            ["StatusDataLocations2"] = 11, ["Trips2"] = 34, ["Users2"] = 15, ["ZoneTypes2"] = 6, ["Zones2"] = 17,
        };

        [Fact]
        public void All_DeclaresThePublishedTables_InTheirOrder_WithTheirClasses()
        {
            Assert.Equal(PublishedTables.All.Select(table => (table.TableName, table.TableClass)), TableDeclarations.All.Select(declaration => (declaration.TableName, declaration.TableClass)));
            Assert.Equal(29, TableDeclarations.All.Select(declaration => declaration.TableName).Distinct(StringComparer.Ordinal).Count());
            Assert.DoesNotContain(TableDeclarations.All, declaration => declaration.TableName == "EntityMetadata2");
            Assert.All(TableDeclarations.All, declaration => Assert.Equal(1, declaration.SchemaVersion));
        }

        [Fact]
        public void Columns_402InAll_EachTableCountedAndEachNameOnce()
        {
            Assert.Equal(402, TableDeclarations.All.Sum(declaration => declaration.Columns.Count));
            Assert.Equal(ColumnCounts.OrderBy(entry => entry.Key, StringComparer.Ordinal), TableDeclarations.All.Select(declaration => KeyValuePair.Create(declaration.TableName, declaration.Columns.Count)).OrderBy(entry => entry.Key, StringComparer.Ordinal));
            Assert.All(TableDeclarations.All, declaration =>
            {
                Assert.Equal(declaration.Columns.Count, declaration.Columns.Select(column => column.Name).Distinct(StringComparer.Ordinal).Count());
                Assert.DoesNotContain(declaration.Columns, column => column.Name.StartsWith("_publisher_", StringComparison.OrdinalIgnoreCase));
            });
        }

        [Fact]
        public void Types_AsTheEnginesMapToThem_TheWiderWhereTheyDiffer()
        {
            var counts = TableDeclarations.All.SelectMany(declaration => declaration.Columns).GroupBy(column => column.Type).ToDictionary(group => group.Key, group => group.Count());
            Assert.Equal(new Dictionary<ParquetType, int>
            {
                [ParquetType.String] = 126, [ParquetType.Int64] = 83, [ParquetType.Timestamp] = 69, [ParquetType.Double] = 40, [ParquetType.Boolean] = 26,
                [ParquetType.Int32] = 21, [ParquetType.Float] = 16, [ParquetType.Uuid] = 14, [ParquetType.Int16] = 6, [ParquetType.Bytes] = 1,
            }, counts);
            ParquetType TypeOf(TableDeclaration declaration, string column) => declaration.Columns.Single(declared => declared.Name == column).Type;
            // PostgreSQL smallint, SQL Server int: the wider wins.
            Assert.All(new[] { "EventCode", "EventRecordStatus", "EventType" }, column => Assert.Equal(ParquetType.Int32, TypeOf(TableDeclarations.DutyStatusLogs2, column)));
            // smallint, and tinyint on SQL Server.
            Assert.Equal(ParquetType.Int16, TypeOf(TableDeclarations.FaultDataLocations2, "LongLatReason"));
            Assert.Equal(ParquetType.Int16, TypeOf(TableDeclarations.StatusDataLocations2, "LongLatReason"));
            Assert.Equal(ParquetType.Bytes, TypeOf(TableDeclarations.BinaryData2, "Data"));
            Assert.Equal(ParquetType.Timestamp, TypeOf(TableDeclarations.FaultData2, "DateTime"));
            Assert.Equal(new[] { "AuditLogs2.id", "BinaryData2.id", "ChargeEvents2.id", "DVIRLogs2.id", "DVIRDefects2.id", "DVIRDefects2.DVIRLogId", "DVIRDefectRemarks2.id", "DVIRDefectRemarks2.DVIRDefectId", "DriverChanges2.id", "DutyStatusLogs2.id", "ExceptionEvents2.id", "FuelAndEnergyUsed2.id", "ShipmentLogs2.id", "Devices2.TmpTrailerId" }.Order(StringComparer.Ordinal),
                TableDeclarations.All.SelectMany(declaration => declaration.Columns.Where(column => column.Type == ParquetType.Uuid).Select(column => declaration.TableName + "." + column.Name)).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void Keys_AreDeclaredColumns_AndThePartitionKeysAndStampsTimestamps()
        {
            Assert.All(TableDeclarations.All, declaration =>
            {
                var types = declaration.Columns.ToDictionary(column => column.Name, column => column.Type, StringComparer.Ordinal);
                Assert.All(declaration.MergeKey.Concat(declaration.PostgreSqlPagingKey).Concat(declaration.SqlServerPagingKey), key => Assert.True(types.ContainsKey(key), $"{declaration.TableName} has no column {key}."));
                Assert.NotEmpty(declaration.MergeKey);
                Assert.NotEmpty(declaration.PostgreSqlPagingKey);
                Assert.NotEmpty(declaration.SqlServerPagingKey);
                if (declaration.PartitionKey != null)
                {
                    Assert.Equal(ParquetType.Timestamp, types[declaration.PartitionKey]);
                }
                if (declaration.StampColumn != null)
                {
                    Assert.Equal(ParquetType.Timestamp, types[declaration.StampColumn]);
                }
            });
        }

        [Fact]
        public void Keys_AreTheDesignsByClass()
        {
            var naturalMergeKeys = new Dictionary<string, string[]>
            {
                ["Trips2"] = ["DeviceId", "Start"],
                ["Diagnostics2"] = ["GeotabGUIDString"],
                ["Groups2"] = ["GeotabId"],
                ["Rules2"] = ["GeotabId"],
                ["ZoneTypes2"] = ["GeotabId"],
                ["DiagnosticIds2"] = ["GeotabGUIDString", "GeotabId"],
            };
            foreach (var declaration in TableDeclarations.All)
            {
                Assert.Equal(naturalMergeKeys.TryGetValue(declaration.TableName, out var merge) ? merge : new[] { "id" }, declaration.MergeKey);
                switch (declaration.TableClass)
                {
                    case PublishedTableClass.InsertOnlyFeed:
                        Assert.Equal("DateTime", declaration.PartitionKey);
                        Assert.Equal("RecordCreationTimeUtc", declaration.StampColumn);
                        var (postgreSql, sqlServer) = declaration.TableName switch
                        {
                            "BinaryData2" => (new[] { "DateTime", "id" }, new[] { "DateTime", "id" }),
                            "AuditLogs2" => (new[] { "id" }, new[] { "id" }),
                            _ => (new[] { "DateTime", "id" }, new[] { "id" }),
                        };
                        Assert.Equal(postgreSql, declaration.PostgreSqlPagingKey);
                        Assert.Equal(sqlServer, declaration.SqlServerPagingKey);
                        break;
                    case PublishedTableClass.Location:
                        Assert.Equal("DateTime", declaration.PartitionKey);
                        Assert.Equal("RecordLastChangedUtc", declaration.StampColumn);
                        Assert.Equal(new[] { "DateTime", "id" }, declaration.PostgreSqlPagingKey);
                        Assert.Equal(new[] { "DateTime", "id" }, declaration.SqlServerPagingKey);
                        break;
                    case PublishedTableClass.PartitionedUpsert:
                        Assert.NotNull(declaration.PartitionKey);
                        Assert.Equal("RecordLastChangedUtc", declaration.StampColumn);
                        Assert.Equal(new[] { declaration.PartitionKey, "id" }, declaration.PostgreSqlPagingKey);
                        Assert.Equal(new[] { declaration.PartitionKey, "id" }, declaration.SqlServerPagingKey);
                        break;
                    case PublishedTableClass.Reference:
                        Assert.Null(declaration.PartitionKey);
                        Assert.Equal("RecordLastChangedUtc", declaration.StampColumn);
                        Assert.Equal(new[] { "id" }, declaration.PostgreSqlPagingKey);
                        Assert.Equal(new[] { "id" }, declaration.SqlServerPagingKey);
                        break;
                    case PublishedTableClass.FullExport:
                        Assert.Null(declaration.PartitionKey);
                        Assert.Null(declaration.StampColumn);
                        Assert.Equal(new[] { "id" }, declaration.PostgreSqlPagingKey);
                        Assert.Equal(new[] { "id" }, declaration.SqlServerPagingKey);
                        break;
                    default:
                        throw new NotSupportedException(declaration.TableClass.ToString());
                }
            }
        }

        [Fact]
        public void StreamedTables_TheirPartitionKeysAndStampsAreTheStreamCatalogs()
        {
            var streamed = TableDeclarations.All.Where(declaration => declaration.TableClass != PublishedTableClass.FullExport).ToList();
            Assert.Equal(GcapStreamCatalog.Streams.Select(stream => stream.TableName), streamed.Select(declaration => declaration.TableName));
            Assert.All(streamed, declaration =>
            {
                var stream = GcapStreamCatalog.GetByTableName(declaration.TableName);
                Assert.Equal(stream.KeyColumn, declaration.PartitionKey);
                Assert.Equal(stream.StampColumn, declaration.StampColumn);
            });
        }
    }
}
