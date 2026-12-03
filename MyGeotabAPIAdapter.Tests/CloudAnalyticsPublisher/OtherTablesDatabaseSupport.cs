using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Rows of the other streams' tables in a scratch database for the read tests: AuditLogs2, BinaryData2, ShipmentLogs2,
    /// Trips2, Devices2 and StatusDataLocations2, under test-only ids and GeotabIds, on the read tests' devices, committed
    /// so the reader's own connections see them; each location row with its StatusData2 row, which SQL Server's foreign
    /// key needs, under a test diagnostic and its id. The fake gets every row of each table as the engine stored them, so a reference
    /// read, which reads by stamp alone, finds the same rows on both sides. They're deleted afterwards.
    /// </summary>
    static class OtherTablesDatabaseSupport
    {
        public const string GeotabIdPrefix = "gcapother";
        public const long FirstLocationId = 7_700_000_100_000;
        public const long LocationIdCount = 1_000_000;
        public const long FirstTripId = 7_700_000_200_000;
        public const long FirstReferenceDeviceId = FirstDeviceId + 100;
        public const long DiagnosticId = 7_700_000_300_000;

        static readonly string[] tables = ["AuditLogs2", "BinaryData2", "ShipmentLogs2", "Trips2", "Devices2", "StatusDataLocations2"];

        static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>
        /// Clears any test rows left, then inserts the read tests' devices, with no rows of their own.
        /// </summary>
        public static async Task PrepareAsync(DbConnection admin, string provider)
        {
            await CleanUpAsync(admin, provider);
            await SeedAsync(admin, provider, []);
            await InsertAsync(admin, provider, "Diagnostics2", new Dictionary<string, object>
            {
                ["id"] = DiagnosticId,
                ["GeotabId"] = $"{GeotabIdPrefix}-diagnostic",
                ["GeotabGUIDString"] = $"{GeotabIdPrefix}-diagnostic",
                ["HasShimId"] = false,
                ["DiagnosticName"] = "gcap other read test",
                ["DiagnosticSourceId"] = "gcap",
                ["DiagnosticSourceName"] = "gcap",
                ["DiagnosticUnitOfMeasureId"] = "gcap",
                ["DiagnosticUnitOfMeasureName"] = "gcap",
                ["EntityStatus"] = 1,
                ["RecordLastChangedUtc"] = ReadPlanScenario.Stamp,
            });
            await InsertAsync(admin, provider, "DiagnosticIds2", new Dictionary<string, object>
            {
                ["id"] = DiagnosticId,
                ["GeotabGUIDString"] = $"{GeotabIdPrefix}-diagnostic",
                ["GeotabId"] = $"{GeotabIdPrefix}-diagnostic",
                ["HasShimId"] = false,
                ["RecordLastChangedUtc"] = ReadPlanScenario.Stamp,
            });
        }

        /// <summary>
        /// Inserts a StatusDataLocations2 row and, first, its StatusData2 row.
        /// </summary>
        public static async Task InsertLocationAsync(DbConnection admin, string provider, long id, DateTime key, DateTime stamp, bool processed)
        {
            await InsertAsync(admin, provider, "StatusData2", new Dictionary<string, object>
            {
                ["id"] = id,
                ["GeotabId"] = $"{GeotabIdPrefix}-status-{id}",
                ["DateTime"] = key,
                ["DeviceId"] = Device(1),
                ["DiagnosticId"] = DiagnosticId,
                ["RecordCreationTimeUtc"] = stamp,
            });
            await InsertAsync(admin, provider, "StatusDataLocations2", new Dictionary<string, object> { ["id"] = id, ["DeviceId"] = Device(1), ["DateTime"] = key, ["LongLatProcessed"] = processed, ["RecordLastChangedUtc"] = stamp });
        }

        /// <summary>
        /// Inserts <paramref name="row"/>, its columns by name, committed.
        /// </summary>
        public static async Task InsertAsync(DbConnection admin, string provider, string table, IReadOnlyDictionary<string, object> row)
        {
            var names = row.Keys.ToList();
            var parameters = new DynamicParameters();
            var values = new List<string>();
            for (var index = 0; index < names.Count; index++)
            {
                var name = "p" + index;
                values.Add("@" + name);
                switch (row[names[index]])
                {
                    case DateTime time:
                        parameters.AddDateTime(name, time);
                        break;
                    case Guid id:
                        parameters.Add(name, id, DbType.Guid);
                        break;
                    case long number:
                        parameters.Add(name, number, DbType.Int64);
                        break;
                    case int number:
                        parameters.Add(name, number, DbType.Int32);
                        break;
                    case bool flag:
                        parameters.Add(name, flag, DbType.Boolean);
                        break;
                    case float single:
                        parameters.Add(name, single, DbType.Single);
                        break;
                    case byte[] bytes:
                        parameters.Add(name, bytes, DbType.Binary);
                        break;
                    case string text:
                        parameters.Add(name, text, DbType.String);
                        break;
                    default:
                        throw new ArgumentException($"{table}'s column {names[index]} has a value of a type the tests don't insert.", nameof(row));
                }
            }
            var target = TableName(provider, table);
            var insert = $"INSERT INTO {target} ({string.Join(", ", names.Select(name => Quote(provider, name)))}) VALUES ({string.Join(", ", values)});";
            if (provider == "SQLServer" && table is "Trips2" or "Diagnostics2" or "DiagnosticIds2")
            {
                // Their ids are an identity on SQL Server.
                insert = $"SET IDENTITY_INSERT {target} ON; {insert} SET IDENTITY_INSERT {target} OFF;";
            }
            await admin.ExecuteAsync(new CommandDefinition(insert, parameters, cancellationToken: Token));
        }

        /// <summary>
        /// Every row of the tables, their declared columns as the engine stored them, with uuids in the engine's order.
        /// </summary>
        public static async Task<InMemoryAdapterTables> ReadBackAsync(DbConnection admin, string provider)
        {
            var stored = new InMemoryAdapterTables(UuidOrder.For(GcapDatabaseTestSupport.ProviderType(provider)));
            foreach (var table in tables)
            {
                var declaration = TableDeclarations.All.Single(candidate => candidate.TableName == table);
                var select = $"SELECT {string.Join(", ", declaration.Columns.Select(column => Quote(provider, column.Name)))} FROM {TableName(provider, table)}";
                foreach (IDictionary<string, object> row in await admin.QueryAsync(new CommandDefinition(select, cancellationToken: Token)))
                {
                    stored.Add(table, row.ToDictionary(pair => pair.Key, pair => pair.Value is DateTime time ? DbParameters.AsUtc(time) : pair.Value));
                }
            }
            return stored;
        }

        /// <summary>
        /// Deletes the test rows, then the read tests' devices.
        /// </summary>
        public static async Task CleanUpAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var byGeotabId = $"WHERE {Q("GeotabId")} LIKE '{GeotabIdPrefix}%'";
            var text =
                $"DELETE FROM {TableName(provider, "AuditLogs2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "BinaryData2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "ShipmentLogs2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "Trips2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "StatusDataLocations2")} WHERE {Q("id")} >= @FirstLocation AND {Q("id")} < @EndLocation; " +
                $"DELETE FROM {TableName(provider, "StatusData2")} WHERE {Q("id")} >= @FirstLocation AND {Q("id")} < @EndLocation; " +
                $"DELETE FROM {TableName(provider, "DiagnosticIds2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "Diagnostics2")} {byGeotabId}; " +
                $"DELETE FROM {TableName(provider, "Devices2")} {byGeotabId};";
            await admin.ExecuteAsync(new CommandDefinition(text, new { FirstLocation = FirstLocationId, EndLocation = FirstLocationId + LocationIdCount }, cancellationToken: CancellationToken.None));
            await AdapterTablesDatabaseSupport.CleanUpAsync(admin, provider);
        }

        /// <summary>
        /// How many test rows are left, which a test that cleaned up leaves at none.
        /// </summary>
        public static async Task<long> CountTestRowsAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var byGeotabId = $"WHERE {Q("GeotabId")} LIKE '{GeotabIdPrefix}%'";
            var text =
                $"SELECT (SELECT COUNT(*) FROM {TableName(provider, "AuditLogs2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "BinaryData2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "ShipmentLogs2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "Trips2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "StatusDataLocations2")} WHERE {Q("id")} >= @FirstLocation AND {Q("id")} < @EndLocation) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "StatusData2")} WHERE {Q("id")} >= @FirstLocation AND {Q("id")} < @EndLocation) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "DiagnosticIds2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "Diagnostics2")} {byGeotabId}) + " +
                $"(SELECT COUNT(*) FROM {TableName(provider, "Devices2")} {byGeotabId})";
            return await admin.ExecuteScalarAsync<long>(new CommandDefinition(text, new { FirstLocation = FirstLocationId, EndLocation = FirstLocationId + LocationIdCount }, cancellationToken: CancellationToken.None));
        }
    }
}
