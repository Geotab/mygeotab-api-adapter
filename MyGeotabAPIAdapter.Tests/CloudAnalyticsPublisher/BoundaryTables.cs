using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Boundary rows in all 29 published tables of a scratch database, inserted straight into the tables, parents first.
    /// Row r of a table takes each column's r-th boundary value (<see cref="BoundaryValues"/>), or an ordinary value past
    /// its last, so every value of every column appears; the database assigns the ids it assigns. A column a relation
    /// binds takes its value from the relation: a foreign key a parent row's key (the generated rows' own, so the keys
    /// carry boundary values too); a location row its status or fault data row's id, device and time, one to one, and
    /// located, since the publisher reads only located rows; the lookup tables' ids pass the scripts' own. The rows are
    /// deleted by <see cref="DeleteAsync"/>, children first.
    /// </summary>
    sealed class BoundaryTables
    {
        readonly DbConnection admin;
        readonly string provider;
        readonly List<(string Table, List<Dictionary<string, object>> Rows)> inserted = [];

        BoundaryTables(DbConnection admin, string provider, (bool Double, bool Single) keepsNegativeZero)
        {
            this.admin = admin;
            this.provider = provider;
            KeepsNegativeZero = keepsNegativeZero;
        }

        /// <summary>Whether the engine keeps -0.0 in a float and a real column, and so whether the rows hold it.</summary>
        public (bool Double, bool Single) KeepsNegativeZero { get; }

        /// <summary>The rows inserted, by table, each as its columns' values.</summary>
        public IReadOnlyDictionary<string, List<Dictionary<string, object>>> Rows => inserted.ToDictionary(pair => pair.Table, pair => pair.Rows, StringComparer.Ordinal);

        /// <summary>
        /// The generator for <paramref name="provider"/>'s scratch database, having probed whether it keeps -0.0.
        /// </summary>
        public static async Task<BoundaryTables> CreateAsync(DbConnection admin, string provider) =>
            new(admin, provider, await BoundaryValues.KeepsNegativeZeroAsync(admin, provider));

        /// <summary>
        /// Inserts the boundary rows of all 29 published tables, parents first.
        /// </summary>
        public async Task InsertAllAsync()
        {
            var devices = await InsertAsync("Devices2");
            object Device(int row) => devices[row % devices.Count]["id"];
            var diagnostics = await InsertAsync("Diagnostics2");
            var diagnosticIds = await InsertAsync("DiagnosticIds2", new()
            {
                ["GeotabGUIDString"] = row => diagnostics[row % diagnostics.Count]["GeotabGUIDString"],
                ["FormerShimGeotabGUIDString"] = row => row == 0 ? null : diagnostics[(row + 1) % diagnostics.Count]["GeotabGUIDString"],
            });
            object DiagnosticId(int row) => diagnosticIds[row % diagnosticIds.Count]["id"];
            foreach (var table in new[] { "Groups2", "Rules2", "Users2", "Zones2", "ZoneTypes2", "DutyStatusAvailabilities2", "AuditLogs2" })
            {
                await InsertAsync(table);
            }

            // The lookups' ids pass the scripts' own: -1 to 2.
            short[] lookupIds = [short.MinValue, short.MaxValue, (short)BoundaryValues.Negative, 42];
            object LookupId(int row) => row < lookupIds.Length ? lookupIds[row] : (short)(100 + row);
            var severities = await InsertAsync("DefectSeverities2", new() { ["id"] = LookupId });
            var statuses = await InsertAsync("RepairStatuses2", new() { ["id"] = LookupId });

            // Each status and fault data row with at most one location row, located.
            foreach (var (table, locations) in new[] { ("StatusData2", "StatusDataLocations2"), ("FaultData2", "FaultDataLocations2") })
            {
                var located = new[] { "id", "DeviceId", "DateTime", "LongLatProcessed" };
                var parents = await InsertAsync(table, new() { ["DeviceId"] = Device, ["DiagnosticId"] = DiagnosticId }, atLeast: await CountAsync(locations, located));
                await InsertAsync(locations, new()
                {
                    ["id"] = row => parents[row]["id"],
                    ["DeviceId"] = row => parents[row]["DeviceId"],
                    ["DateTime"] = row => parents[row]["DateTime"],
                    ["LongLatProcessed"] = _ => true,
                });
            }

            foreach (var table in new[] { "LogRecords2", "BinaryData2", "ChargeEvents2", "DriverChanges2", "ExceptionEvents2", "FuelAndEnergyUsed2", "Trips2", "DeviceStatusInfo2" })
            {
                await InsertAsync(table, new() { ["DeviceId"] = Device });
            }
            // A device the table takes NULL for, in its first row; DutyStatusLogs2's has no foreign key, so it takes the
            // boundary values.
            await InsertAsync("ShipmentLogs2", new() { ["DeviceId"] = row => row == 0 ? null : Device(row) });
            await InsertAsync("DutyStatusLogs2");

            var logs = await InsertAsync("DVIRLogs2", new() { ["DeviceId"] = Device });
            object Nullable(List<Dictionary<string, object>> parents, int row) => row % (parents.Count + 1) == parents.Count ? null : parents[row % (parents.Count + 1)]["id"];
            var defects = await InsertAsync("DVIRDefects2", new()
            {
                ["DVIRLogId"] = row => logs[row % logs.Count]["id"],
                ["DVIRLogDateTime"] = row => logs[row % logs.Count]["DateTime"],
                ["DefectSeverityId"] = row => Nullable(severities, row),
                ["RepairStatusId"] = row => Nullable(statuses, row),
            });
            await InsertAsync("DVIRDefectRemarks2", new()
            {
                ["DVIRDefectId"] = row => defects[row % defects.Count]["id"],
                ["DVIRLogDateTime"] = row => defects[row % defects.Count]["DVIRLogDateTime"],
            });
            Assert.Equal(29, inserted.Count);
        }

        /// <summary>
        /// Deletes the inserted rows by id, children first, each delete removing its one row, and fails naming any that
        /// didn't.
        /// </summary>
        public async Task DeleteAsync()
        {
            var failures = new List<string>();
            for (var index = inserted.Count - 1; index >= 0; index--)
            {
                var (table, rows) = inserted[index];
                foreach (var row in rows)
                {
                    try
                    {
                        var parameters = new DynamicParameters();
                        parameters.Add("Id", row["id"], row["id"] switch { long => DbType.Int64, short => DbType.Int16, Guid => DbType.Guid, _ => throw new NotSupportedException(row["id"].GetType().Name) });
                        var deleted = await admin.ExecuteAsync($"DELETE FROM {TableName(provider, table)} WHERE {Quote(provider, "id")} = @Id;", parameters);
                        if (deleted != 1)
                        {
                            failures.Add($"{table} id {PublishedValues.Show(row["id"])}: {deleted} rows deleted");
                        }
                    }
                    catch (DbException exception)
                    {
                        failures.Add($"{table} id {PublishedValues.Show(row["id"])}: {exception.Message}");
                    }
                }
            }
            inserted.Clear();
            Assert.True(failures.Count == 0, $"{provider}: the boundary rows weren't all deleted: {string.Join("; ", failures)}");
        }

        // The rows the table needs for every column's boundary values to appear, but the columns given.
        async Task<int> CountAsync(string table, IReadOnlyCollection<string> givenColumns)
        {
            var columns = await BoundaryValues.ReadCatalogAsync(admin, provider, table);
            return columns.Where(column => column.Assigned == false && givenColumns.Contains(column.Name) == false)
                .Select(column => BoundaryValues.Cases(provider, column, KeepsNegativeZero).Count)
                .DefaultIfEmpty(1)
                .Max();
        }

        // Inserts the table's rows, given's columns from given, the database's assigned id read back; the rows as written.
        async Task<List<Dictionary<string, object>>> InsertAsync(string table, Dictionary<string, Func<int, object>> given = null, int atLeast = 0)
        {
            given ??= [];
            var columns = await BoundaryValues.ReadCatalogAsync(admin, provider, table);
            Assert.All(given.Keys, name => Assert.Contains(name, columns.Select(column => column.Name)));
            var assigned = columns.SingleOrDefault(column => column.Assigned);
            var written = columns.Where(column => column.Assigned == false).ToList();
            var cases = written.ToDictionary(column => column.Name, column => BoundaryValues.Cases(provider, column, KeepsNegativeZero), StringComparer.Ordinal);
            var count = Math.Max(Math.Max(atLeast, 1), written.Where(column => given.ContainsKey(column.Name) == false).Select(column => cases[column.Name].Count).DefaultIfEmpty(1).Max());

            var names = string.Join(", ", written.Select(column => Quote(provider, column.Name)));
            var values = string.Join(", ", written.Select((_, index) => $"@p{index}"));
            var text = assigned == null
                ? $"INSERT INTO {TableName(provider, table)} ({names}) VALUES ({values});"
                : provider == "SQLServer"
                    ? $"INSERT INTO {TableName(provider, table)} ({names}) OUTPUT INSERTED.{Quote(provider, assigned.Name)} VALUES ({values});"
                    : $"INSERT INTO {TableName(provider, table)} ({names}) VALUES ({values}) RETURNING {Quote(provider, assigned.Name)};";

            var rows = new List<Dictionary<string, object>>();
            inserted.Add((table, rows));
            for (var row = 0; row < count; row++)
            {
                var stored = new Dictionary<string, object>(StringComparer.Ordinal);
                var parameters = new DynamicParameters();
                for (var index = 0; index < written.Count; index++)
                {
                    var column = written[index];
                    var value = given.TryGetValue(column.Name, out var give) ? give(row) : row < cases[column.Name].Count ? cases[column.Name][row] : BoundaryValues.Ordinary(column, row);
                    stored[column.Name] = value;
                    parameters.Add($"p{index}", value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : value, DbTypeOf(column.Kind));
                }
                if (assigned == null)
                {
                    await admin.ExecuteAsync(text, parameters);
                }
                else
                {
                    stored[assigned.Name] = await admin.ExecuteScalarAsync<long>(text, parameters);
                }
                rows.Add(stored);
            }
            return rows;
        }

        static DbType DbTypeOf(BoundaryKind kind) => kind switch
        {
            BoundaryKind.Int64 => DbType.Int64,
            BoundaryKind.Int32 => DbType.Int32,
            BoundaryKind.Int16 => DbType.Int16,
            BoundaryKind.Byte => DbType.Byte,
            BoundaryKind.Boolean => DbType.Boolean,
            BoundaryKind.Double => DbType.Double,
            BoundaryKind.Single => DbType.Single,
            BoundaryKind.Text => DbType.String,
            BoundaryKind.Uuid => DbType.Guid,
            BoundaryKind.Bytes => DbType.Binary,
            BoundaryKind.Timestamp => DbType.DateTime2,
            _ => throw new NotSupportedException(kind.ToString())
        };
    }
}
