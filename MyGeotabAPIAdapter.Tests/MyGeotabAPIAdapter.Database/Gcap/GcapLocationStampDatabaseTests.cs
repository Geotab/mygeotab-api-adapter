using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using Npgsql;
using NpgsqlTypes;
using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A location service's update, written by the adapter's own persister, stores its stamp exactly, so the Cloud Analytics
    /// Publisher can find the update's rows by the stamp its intent recorded. The PostgreSQL connections run in a session
    /// time zone with an odd offset, where a stamp converted through the zone would show as a shift. Opt-in, like the other
    /// gcap database tests.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapLocationStampDatabaseTests
    {
        const string SessionTimeZone = "Asia/Kathmandu";
        const string TestGeotabId = "GcapLocationStampTest";
        // The placeholder device that every adapter database has.
        const long DeviceId = -1;
        static readonly long[] Ids = { 7_700_000_001, 7_700_000_002 };
        static readonly DateTime RowDateTime = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Unspecified);
        static readonly DateTime StaleStamp = new(2001, 2, 3, 4, 5, 7, DateTimeKind.Unspecified);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PersistEntitiesToDatabaseAsync_ALocationUpdate_StoresItsStampExactly(string provider)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlTimeZone: SessionTimeZone);
            await using var connection = await OpenAsync(provider, cancellationToken);
            // As the location services assign it: the time, which has a seventh decimal digit, truncated to a whole microsecond.
            var updateDateTime = GcapTimeWidening.FloorToMicrosecond(new DateTime(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567));
            if (provider == "PostgreSQL")
            {
                // The control: a UTC-marked value that reached the server as timestamptz would be shifted on these connections.
                Assert.Equal(SessionTimeZone, await connection.ExecuteScalarAsync<string>("SHOW TimeZone;"));
                Assert.NotEqual(updateDateTime, await connection.ExecuteScalarAsync<DateTime>("SELECT CAST(@Stamp AS timestamp);", new { Stamp = updateDateTime }));
            }
            await CleanUpAsync(connection, provider);
            try
            {
                await SeedRowsAsync(connection, provider);
                var rows = Ids.Select((id, index) => new DbStatusDataLocation2
                {
                    id = id,
                    DeviceId = DeviceId,
                    DateTime = RowDateTime.AddMinutes(index),
                    DatabaseWriteOperationType = Common.DatabaseWriteOperationType.Update,
                    LongLatProcessed = true,
                    RecordLastChangedUtc = updateDateTime
                }).ToList();
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                // As StatusDataLocationService2 persists them: no transaction, a standalone connection.
                await new GenericEntityPersister<DbStatusDataLocation2>(new EntityPersistenceLogger()).PersistEntitiesToDatabaseAsync(context, rows, cancellationTokenSource, Logging.LogLevel.Info, true, true);

                var storedStamps = await connection.QueryAsync<DateTime>(provider == "PostgreSQL"
                    ? "SELECT \"RecordLastChangedUtc\" FROM public.\"StatusDataLocations2\" WHERE id = ANY(@Ids) AND \"LongLatProcessed\" ORDER BY id;"
                    : "SELECT [RecordLastChangedUtc] FROM [dbo].[StatusDataLocations2] WHERE [id] IN @Ids AND [LongLatProcessed] = 1 ORDER BY [id];", new { Ids });
                Assert.Equal(new[] { updateDateTime.Ticks, updateDateTime.Ticks }, storedStamps.Select(stamp => stamp.Ticks));
                Assert.Equal(2, await CountRowsStampedAsync(connection, updateDateTime, cancellationToken));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        static async Task<DbConnection> OpenAsync(string provider, CancellationToken cancellationToken)
        {
            var connectionString = GcapDatabaseTestSupport.ConnectionStringOrSkip(provider);
            DbConnection connection = provider == "PostgreSQL"
                ? new NpgsqlConnection(GcapDatabaseTestSupport.WithPostgreSqlTimeZone(connectionString, SessionTimeZone))
                : new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }

        /// <summary>
        /// Counts the test's rows whose stamp equals <paramref name="stamp"/>, bound by an explicit type as the publisher binds
        /// it.
        /// </summary>
        static async Task<long> CountRowsStampedAsync(DbConnection connection, DateTime stamp, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            if (connection is NpgsqlConnection)
            {
                command.CommandText = "SELECT COUNT(*) FROM public.\"StatusDataLocations2\" WHERE id = ANY(@ids) AND \"RecordLastChangedUtc\" = @stamp;";
                command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = Ids });
                command.Parameters.Add(new NpgsqlParameter("stamp", NpgsqlDbType.Timestamp) { Value = DateTime.SpecifyKind(stamp, DateTimeKind.Unspecified) });
            }
            else
            {
                command.CommandText = "SELECT COUNT(*) FROM [dbo].[StatusDataLocations2] WHERE [id] IN (@id0, @id1) AND [RecordLastChangedUtc] = @stamp;";
                command.Parameters.Add(new SqlParameter("id0", SqlDbType.BigInt) { Value = Ids[0] });
                command.Parameters.Add(new SqlParameter("id1", SqlDbType.BigInt) { Value = Ids[1] });
                command.Parameters.Add(new SqlParameter("stamp", SqlDbType.DateTime2) { Scale = 7, Value = DateTime.SpecifyKind(stamp, DateTimeKind.Unspecified) });
            }
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }

        /// <summary>
        /// Inserts the rows a location update finds, as StatusDataProcessor2 does: unprocessed, with an older stamp. On SQL
        /// Server each references a StatusData2 row, which references a diagnostic's id.
        /// </summary>
        static async Task SeedRowsAsync(DbConnection connection, string provider)
        {
            if (provider == "SQLServer")
            {
                var diagnostic = new { Guid = Guid.NewGuid().ToString(), GeotabId = TestGeotabId };
                await connection.ExecuteAsync("INSERT INTO [dbo].[Diagnostics2] ([GeotabId], [GeotabGUIDString], [HasShimId], [DiagnosticName], [DiagnosticSourceId], [DiagnosticSourceName], [DiagnosticUnitOfMeasureId], [DiagnosticUnitOfMeasureName], [EntityStatus], [RecordLastChangedUtc]) VALUES (@GeotabId, @Guid, 0, @GeotabId, @GeotabId, @GeotabId, @GeotabId, @GeotabId, 1, SYSUTCDATETIME());",
                    diagnostic);
                var diagnosticId = await connection.ExecuteScalarAsync<long>("INSERT INTO [dbo].[DiagnosticIds2] ([GeotabGUIDString], [GeotabId], [HasShimId], [RecordLastChangedUtc]) VALUES (@Guid, @GeotabId, 0, SYSUTCDATETIME()); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                    diagnostic);
                foreach (var (id, index) in Ids.Select((id, index) => (id, index)))
                {
                    await connection.ExecuteAsync("INSERT INTO [dbo].[StatusData2] ([id], [GeotabId], [Data], [DateTime], [DeviceId], [DiagnosticId], [RecordCreationTimeUtc]) VALUES (@Id, @GeotabId, 1, @DateTime, @DeviceId, @DiagnosticId, SYSUTCDATETIME());",
                        new { Id = id, GeotabId = TestGeotabId, DateTime = RowDateTime.AddMinutes(index), DeviceId, DiagnosticId = diagnosticId });
                }
            }
            var insert = provider == "PostgreSQL"
                ? "INSERT INTO public.\"StatusDataLocations2\" (id, \"DeviceId\", \"DateTime\", \"LongLatProcessed\", \"RecordLastChangedUtc\") VALUES (@Id, @DeviceId, @DateTime, false, @Stale);"
                : "INSERT INTO [dbo].[StatusDataLocations2] ([id], [DeviceId], [DateTime], [LongLatProcessed], [RecordLastChangedUtc]) VALUES (@Id, @DeviceId, @DateTime, 0, @Stale);";
            foreach (var (id, index) in Ids.Select((id, index) => (id, index)))
            {
                await connection.ExecuteAsync(insert, new { Id = id, DeviceId, DateTime = RowDateTime.AddMinutes(index), Stale = StaleStamp });
            }
        }

        static async Task CleanUpAsync(DbConnection connection, string provider)
        {
            if (provider == "PostgreSQL")
            {
                await connection.ExecuteAsync("DELETE FROM public.\"StatusDataLocations2\" WHERE id = ANY(@Ids);", new { Ids });
                return;
            }
            await connection.ExecuteAsync("DELETE FROM [dbo].[StatusDataLocations2] WHERE [id] IN @Ids; DELETE FROM [dbo].[StatusData2] WHERE [id] IN @Ids; DELETE FROM [dbo].[DiagnosticIds2] WHERE [GeotabId] = @GeotabId; DELETE FROM [dbo].[Diagnostics2] WHERE [GeotabId] = @GeotabId;",
                new { Ids, GeotabId = TestGeotabId });
        }
    }
}
