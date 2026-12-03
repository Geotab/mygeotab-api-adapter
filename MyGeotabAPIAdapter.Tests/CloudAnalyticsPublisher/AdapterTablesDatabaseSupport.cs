using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// LogRecords2 rows in a scratch database for the read tests: test-only devices and rows, committed so the reader's
    /// own connections see them, read back as the engine stored them, and deleted afterwards.
    /// </summary>
    static class AdapterTablesDatabaseSupport
    {
        public const long FirstDeviceId = 7_700_000_001;
        public const int DeviceCount = 8;
        public const long FirstRowId = 7_700_000_000_000;

        static CancellationToken Token => TestContext.Current.CancellationToken;

        /// <summary>The id of the scenario's device <paramref name="number"/>, from 1.</summary>
        public static long Device(int number) => FirstDeviceId + number - 1;

        /// <summary>
        /// A row reader on the scratch database, as the publisher's role on PostgreSQL, with its own open gate.
        /// </summary>
        public static async Task<(AdapterRowReader Reader, ReadGate Gate)> CreateReaderAsync(string provider, AdapterReadLimits limits, Func<int, CancellationToken, Task> beforeAttempt = null)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "SQLServer" ? null : "geotabpublisher_client", sqlServerUser: provider == "SQLServer" ? "geotabpublisher_client" : null);
            var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
            gate.Open();
            return (new AdapterRowReader(context, gate, limits) { BeforeAttemptForTests = beforeAttempt }, gate);
        }

        public static string Quote(string provider, string name) => provider == "PostgreSQL" ? $"\"{name}\"" : $"[{name}]";

        public static string TableName(string provider, string name) => provider == "PostgreSQL" ? $"public.{Quote(provider, name)}" : $"[dbo].{Quote(provider, name)}";

        // Deletes the rows of table that aren't among rows, and puts each of rows back as it was, inserted again under its
        // own id if it's gone. Times go as the columns' own type: left to the driver, SQL Server would take them as datetime
        // and round them.
        public static async Task RestoreRowsAsync(DbConnection admin, string provider, string table, IReadOnlyList<IDictionary<string, object>> rows)
        {
            string Q(string name) => Quote(provider, name);
            string In(string parameter) => provider == "SQLServer" ? $"IN {parameter}" : $"= ANY({parameter})";
            await admin.ExecuteAsync($"DELETE FROM {TableName(provider, table)} WHERE NOT ({Q("id")} {In("@Ids")});", new { Ids = rows.Select(row => Convert.ToInt64(row["id"])).Append(long.MinValue).ToArray() });
            // An identity column on SQL Server takes an id only with IDENTITY_INSERT on; PostgreSQL's ids are sequence
            // defaults, which an id given overrides.
            var identity = provider == "SQLServer" && await admin.ExecuteScalarAsync<int>($"SELECT OBJECTPROPERTY(OBJECT_ID(N'{TableName(provider, table)}'), 'TableHasIdentity');") == 1;
            foreach (var row in rows)
            {
                var parameters = new DynamicParameters();
                foreach (var (column, value) in row)
                {
                    if (value is DateTime time)
                    {
                        parameters.AddDateTime(column, time);
                    }
                    else
                    {
                        parameters.Add(column, value);
                    }
                }
                var columns = row.Keys.Where(column => column != "id").ToList();
                if (await admin.ExecuteAsync($"UPDATE {TableName(provider, table)} SET {string.Join(", ", columns.Select(column => $"{Q(column)} = @{column}"))} WHERE {Q("id")} = @id;", parameters) != 0)
                {
                    continue;
                }
                var insert = $"INSERT INTO {TableName(provider, table)} ({string.Join(", ", row.Keys.Select(Q))}) VALUES ({string.Join(", ", row.Keys.Select(column => $"@{column}"))});";
                await admin.ExecuteAsync(identity ? $"SET IDENTITY_INSERT {TableName(provider, table)} ON; {insert} SET IDENTITY_INSERT {TableName(provider, table)} OFF;" : insert, parameters);
            }
        }

        /// <summary>
        /// Inserts the test devices and <paramref name="rows"/>, committed, and returns the rows as the engine stored them.
        /// </summary>
        public static async Task<InMemoryAdapterTables> SeedAsync(DbConnection admin, string provider, IEnumerable<IReadOnlyDictionary<string, object>> rows)
        {
            await CleanUpAsync(admin, provider);
            string Q(string name) => Quote(provider, name);
            var insertDevice = $"INSERT INTO {TableName(provider, "Devices2")} ({Q("id")}, {Q("GeotabId")}, {Q("DeviceType")}, {Q("Name")}, {Q("EntityStatus")}, {Q("RecordLastChangedUtc")}) VALUES (@Id, @GeotabId, 'GO9', @Name, 1, @Changed)";
            for (var number = 1; number <= DeviceCount; number++)
            {
                var parameters = new DynamicParameters(new { Id = Device(number), GeotabId = $"gcapread{number}", Name = $"gcap read test {number}" }).AddDateTime("Changed", Stamp);
                await admin.ExecuteAsync(new CommandDefinition(insertDevice, parameters, cancellationToken: Token));
            }
            await InsertLogRecordsAsync(admin, provider, rows);

            // As stored: PostgreSQL keeps whole microseconds.
            var columns = TableDeclarations.LogRecords2.Columns.Select(column => Q(column.Name)).ToList();
            var tables = new InMemoryAdapterTables();
            var select = $"SELECT {string.Join(", ", columns)} FROM {TableName(provider, "LogRecords2")} WHERE {Q("DeviceId")} >= @FirstDevice AND {Q("DeviceId")} < @EndDevice";
            foreach (IDictionary<string, object> stored in await admin.QueryAsync(new CommandDefinition(select, new { FirstDevice = FirstDeviceId, EndDevice = FirstDeviceId + DeviceCount }, cancellationToken: Token)))
            {
                tables.Add("LogRecords2", stored.ToDictionary(pair => pair.Key, pair => pair.Value is DateTime time ? DbParameters.AsUtc(time) : pair.Value));
            }
            return tables;
        }

        /// <summary>
        /// Inserts LogRecords2 <paramref name="rows"/>, committed, on devices already inserted.
        /// </summary>
        public static async Task InsertLogRecordsAsync(DbConnection admin, string provider, IEnumerable<IReadOnlyDictionary<string, object>> rows)
        {
            var columns = TableDeclarations.LogRecords2.Columns.Select(column => Quote(provider, column.Name)).ToList();
            var insertRow = $"INSERT INTO {TableName(provider, "LogRecords2")} ({string.Join(", ", columns)}) VALUES (@id, @GeotabId, @DateTime, @DeviceId, @Latitude, @Longitude, @Speed, @RecordCreationTimeUtc)";
            foreach (var row in rows)
            {
                var parameters = new DynamicParameters();
                parameters.Add("id", row["id"], DbType.Int64);
                parameters.Add("GeotabId", row["GeotabId"], DbType.String);
                parameters.AddDateTime("DateTime", (DateTime)row["DateTime"]);
                parameters.Add("DeviceId", row["DeviceId"], DbType.Int64);
                parameters.Add("Latitude", row["Latitude"], DbType.Double);
                parameters.Add("Longitude", row["Longitude"], DbType.Double);
                parameters.Add("Speed", row["Speed"], DbType.Single);
                parameters.AddDateTime("RecordCreationTimeUtc", (DateTime)row["RecordCreationTimeUtc"]);
                await admin.ExecuteAsync(new CommandDefinition(insertRow, parameters, cancellationToken: Token));
            }
        }

        public static async Task CleanUpAsync(DbConnection admin, string provider)
        {
            string Q(string name) => Quote(provider, name);
            var text = $"DELETE FROM {TableName(provider, "LogRecords2")} WHERE {Q("DeviceId")} >= @FirstDevice AND {Q("DeviceId")} < @EndDevice; DELETE FROM {TableName(provider, "Devices2")} WHERE {Q("id")} >= @FirstDevice AND {Q("id")} < @EndDevice;";
            await admin.ExecuteAsync(new CommandDefinition(text, new { FirstDevice = FirstDeviceId, EndDevice = FirstDeviceId + DeviceCount }, cancellationToken: CancellationToken.None));
        }
    }
}
