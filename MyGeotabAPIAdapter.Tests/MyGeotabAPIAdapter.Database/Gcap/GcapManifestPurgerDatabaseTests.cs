using Dapper;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="GcapManifestPurger"/> against real databases: it purges only rows past the age, oldest first, in
    /// chunks of 1,000, with one summary per stream per chunk that covers exactly what the chunk removed; the first row still
    /// too young ends the purge, so that no summary spans a row that stays; a chunk whose delete fails keeps its rows and
    /// leaves no summary; the adapter's own PostgreSQL role may make every write. The tests seed
    /// rows for two streams, identified by stamps in 2001, in a scratch database whose manifest holds no other rows, and
    /// remove everything they create. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapManifestPurgerDatabaseTests
    {
        const int MaxAgeDays = 30;
        static readonly DateTime From = new(2001, 1, 1);
        static readonly DateTime To = new(2002, 1, 1);
        static readonly DateTime StampBase = new(2001, 2, 3);
        static readonly DateTime KeyBase = new(2001, 1, 1);

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PurgeExpired_PurgesOnlyRowsPastTheAge_OldestFirstInChunksOf1000_WithOneSummaryPerStreamPerChunk(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                // 2,500 rows 31 days old, then 3 rows 29 days old.
                var firstId = await SeedAsync(connection, provider, 2500, 3);
                var purger = new GcapManifestPurger(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                var summaries = await purger.PurgeExpiredAsync(MaxAgeDays, TestContext.Current.CancellationToken);

                // Chunks of 1,000, 1,000 and 500 rows, each with both streams.
                var expected = ExpectedSummaries(firstId, 2500);
                Assert.Equal(new[] { 500, 500, 500, 500, 250, 250 }, expected.Select(summary => summary.BatchCount));
                Assert.Equal(expected, summaries);
                Assert.Equal(expected, await ReadTestSummariesAsync(connection, provider));
                Assert.Equal(new[] { firstId + 2500, firstId + 2501, firstId + 2502 }, await ReadTestManifestIdsAsync(connection, provider));

                Assert.Empty(await purger.PurgeExpiredAsync(MaxAgeDays, TestContext.Current.CancellationToken));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PurgeExpired_StopsAtTheFirstRowStillTooYoung_SoNoSummarySpansARowThatStays(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                // 3 rows 31 days old, 1 row 29 days old, then 2 more rows 31 days old: concurrent writers' ids and creation times
                // can disagree slightly.
                var firstId = await SeedAsync(connection, provider, 3, 1, 2);
                var purger = new GcapManifestPurger(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                var summaries = await purger.PurgeExpiredAsync(MaxAgeDays, TestContext.Current.CancellationToken);

                Assert.Equal(ExpectedSummaries(firstId, 3), summaries);
                Assert.Equal(new[] { firstId + 3, firstId + 4, firstId + 5 }, await ReadTestManifestIdsAsync(connection, provider));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PurgeExpired_WhenAChunksDeleteFails_KeepsItsRowsAndLeavesNoSummary(string provider)
        {
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var firstId = await SeedAsync(connection, provider, 10, 0);
                var purger = new GcapManifestPurger(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider));

                // Another session locks the chunk's last row, so the purge's delete waits on it after the summaries are written.
                await using var locker = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                await using var lockerTransaction = await locker.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await locker.ExecuteAsync(Sql(provider,
                    "SELECT 1 FROM gcap.\"BatchManifest\" WHERE \"id\" = @Id FOR UPDATE;",
                    "SELECT [id] FROM [gcap].[BatchManifest] WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE [id] = @Id;"), new { Id = firstId + 9 }, lockerTransaction);
                var lockerSession = await locker.ExecuteScalarAsync<int>(Sql(provider, "SELECT pg_backend_pid();", "SELECT @@SPID;"), transaction: lockerTransaction);

                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                cancellationTokenSource.CancelAfter(TimeSpan.FromMinutes(1));
                var purgeFailure = Assert.ThrowsAnyAsync<Exception>(() => purger.PurgeExpiredAsync(MaxAgeDays, cancellationTokenSource.Token));
                await WaitUntilASessionWaitsOnAsync(connection, provider, lockerSession);
                if (provider == "SQLServer")
                {
                    // A dirty read sees the chunk's two summaries, written in its transaction before the delete.
                    Assert.Equal(2, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM [gcap].[PurgeSummary] WITH (NOLOCK) WHERE [StampMin] >= @From AND [StampMin] < @To;", new { From, To }));
                }

                // The delete fails: cancelled while it waits.
                await cancellationTokenSource.CancelAsync();
                await purgeFailure;
                await lockerTransaction.RollbackAsync(TestContext.Current.CancellationToken);

                Assert.Empty(await ReadTestSummariesAsync(connection, provider));
                Assert.Equal(Enumerable.Range(0, 10).Select(offset => firstId + offset), await ReadTestManifestIdsAsync(connection, provider));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSqlAsTheAdaptersRole_EveryStatementIsAllowed()
        {
            const string provider = "PostgreSQL";
            await using var connection = await OpenAndPrepareAsync(provider);
            try
            {
                var firstId = await SeedAsync(connection, provider, 3, 1);
                var purger = new GcapManifestPurger(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, "geotabadapter_client"));

                var summaries = await purger.PurgeExpiredAsync(MaxAgeDays, TestContext.Current.CancellationToken);

                Assert.Equal(ExpectedSummaries(firstId, 3), summaries);
                Assert.Equal(new[] { firstId + 3 }, await ReadTestManifestIdsAsync(connection, provider));
            }
            finally
            {
                await CleanUpAsync(connection, provider);
            }
        }

        /// <summary>
        /// The summaries that purging the first <paramref name="expiredRowCount"/> seeded rows should write: per chunk, the
        /// odd rows' Devices2 stream first, then the even rows' Trips2 stream, whose key windows lie two minutes apart and so
        /// merge into one.
        /// </summary>
        static List<GcapPurgeSummary> ExpectedSummaries(long firstId, int expiredRowCount)
        {
            static string Utc(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            var expected = new List<GcapPurgeSummary>();
            for (var chunkStart = 1; chunkStart <= expiredRowCount; chunkStart += GcapManifestPurger.ChunkSize)
            {
                var chunk = Enumerable.Range(chunkStart, Math.Min(GcapManifestPurger.ChunkSize, expiredRowCount - chunkStart + 1)).ToList();
                foreach (var isTrip in new[] { false, true })
                {
                    var rows = chunk.Where(row => (row % 2 == 0) == isTrip).ToList();
                    var keyMin = KeyBase.AddMinutes(rows[0]);
                    var keyMax = KeyBase.AddMinutes(rows[^1]).AddSeconds(30);
                    expected.Add(new GcapPurgeSummary(isTrip ? "Trips2" : "Devices2", isTrip ? "TripProcessor2" : "DeviceProcessor2",
                        firstId + rows[0] - 1, firstId + rows[^1] - 1, rows.Count, rows.Sum(row => (long)row),
                        StampBase.AddSeconds(rows[0]), StampBase.AddSeconds(rows[^1]),
                        isTrip ? keyMin : null, isTrip ? keyMax : null,
                        isTrip ? $"[{{\"KeyMin\":\"{Utc(keyMin)}\",\"KeyMax\":\"{Utc(keyMax)}\"}}]" : null));
                }
            }
            return expected;
        }

        /// <summary>
        /// Seeds <paramref name="expiredRowCount"/> rows created 31 days ago, then <paramref name="freshRowCount"/> created 29
        /// days ago, then <paramref name="laterExpiredRowCount"/> created 31 days ago, by the database's clock. Row n (from 1)
        /// has a record count of n and both stamps n seconds after <see cref="StampBase"/>; odd rows are the Devices2 stream,
        /// without keys, and even rows the Trips2 stream, with the key window [n minutes, n minutes 30 seconds] after
        /// <see cref="KeyBase"/>. Returns the first row's id, after checking that the ids are consecutive.
        /// </summary>
        static async Task<long> SeedAsync(DbConnection connection, string provider, int expiredRowCount, int freshRowCount, int laterExpiredRowCount = 0)
        {
            await connection.ExecuteAsync(Sql(provider,
                "INSERT INTO gcap.\"BatchManifest\" (\"TableName\", \"ServiceId\", \"EntryKind\", \"RecordCount\", \"StampMin\", \"StampMax\", \"KeyMin\", \"KeyMax\", \"LocatorKind\", \"RecordCreationTimeUtc\") " +
                "SELECT CASE WHEN g % 2 = 0 THEN 'Trips2' ELSE 'Devices2' END, CASE WHEN g % 2 = 0 THEN 'TripProcessor2' ELSE 'DeviceProcessor2' END, 1, g, " +
                "@StampBase + g * INTERVAL '1 second', @StampBase + g * INTERVAL '1 second', " +
                "CASE WHEN g % 2 = 0 THEN @KeyBase + g * INTERVAL '1 minute' END, CASE WHEN g % 2 = 0 THEN @KeyBase + g * INTERVAL '1 minute' + INTERVAL '30 seconds' END, 0, " +
                "(clock_timestamp() AT TIME ZONE 'UTC') - make_interval(days => CASE WHEN g > @ExpiredRowCount AND g <= @ExpiredRowCount + @FreshRowCount THEN 29 ELSE 31 END) " +
                "FROM generate_series(1, @RowCount) AS g ORDER BY g;",
                "WITH n AS (SELECT TOP (@RowCount) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) AS g FROM sys.all_objects a CROSS JOIN sys.all_objects b) " +
                "INSERT INTO [gcap].[BatchManifest] ([TableName], [ServiceId], [EntryKind], [RecordCount], [StampMin], [StampMax], [KeyMin], [KeyMax], [LocatorKind], [RecordCreationTimeUtc]) " +
                "SELECT CASE WHEN g % 2 = 0 THEN N'Trips2' ELSE N'Devices2' END, CASE WHEN g % 2 = 0 THEN N'TripProcessor2' ELSE N'DeviceProcessor2' END, 1, g, " +
                "DATEADD(SECOND, g, @StampBase), DATEADD(SECOND, g, @StampBase), " +
                "CASE WHEN g % 2 = 0 THEN DATEADD(MINUTE, g, @KeyBase) END, CASE WHEN g % 2 = 0 THEN DATEADD(SECOND, 30, DATEADD(MINUTE, g, @KeyBase)) END, 0, " +
                "DATEADD(DAY, CASE WHEN g > @ExpiredRowCount AND g <= @ExpiredRowCount + @FreshRowCount THEN -29 ELSE -31 END, SYSUTCDATETIME()) " +
                "FROM n ORDER BY g;"),
                new { StampBase, KeyBase, ExpiredRowCount = expiredRowCount, FreshRowCount = freshRowCount, RowCount = expiredRowCount + freshRowCount + laterExpiredRowCount });
            var ids = await ReadTestManifestIdsAsync(connection, provider);
            Assert.Equal(expiredRowCount + freshRowCount + laterExpiredRowCount, ids.Count);
            Assert.Equal(ids[0] + ids.Count - 1, ids[^1]);
            return ids[0];
        }

        /// <summary>
        /// Waits until a session is blocked by <paramref name="blockingSession"/>, failing after 30 seconds.
        /// </summary>
        static async Task WaitUntilASessionWaitsOnAsync(DbConnection connection, string provider, int blockingSession)
        {
            var sql = Sql(provider,
                "SELECT COUNT(*) FROM pg_stat_activity WHERE @BlockingSession = ANY(pg_blocking_pids(pid));",
                "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @BlockingSession;");
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (await connection.ExecuteScalarAsync<int>(sql, new { BlockingSession = blockingSession }) == 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "The purge's delete never waited on the locked row.");
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }

        static async Task<List<GcapPurgeSummary>> ReadTestSummariesAsync(DbConnection connection, string provider)
        {
            return (await connection.QueryAsync<GcapPurgeSummary>(Sql(provider,
                "SELECT \"TableName\", \"ServiceId\", \"FirstManifestId\", \"LastManifestId\", \"BatchCount\", \"RecordCountTotal\", \"StampMin\", \"StampMax\", \"KeyMin\", \"KeyMax\", \"KeyRanges\" " +
                "FROM gcap.\"PurgeSummary\" WHERE \"StampMin\" >= @From AND \"StampMin\" < @To ORDER BY \"id\";",
                "SELECT [TableName], [ServiceId], [FirstManifestId], [LastManifestId], [BatchCount], [RecordCountTotal], [StampMin], [StampMax], [KeyMin], [KeyMax], [KeyRanges] " +
                "FROM [gcap].[PurgeSummary] WHERE [StampMin] >= @From AND [StampMin] < @To ORDER BY [id];"), new { From, To })).AsList();
        }

        static async Task<List<long>> ReadTestManifestIdsAsync(DbConnection connection, string provider)
        {
            return (await connection.QueryAsync<long>(Sql(provider,
                "SELECT \"id\" FROM gcap.\"BatchManifest\" WHERE \"StampMin\" >= @From AND \"StampMin\" < @To ORDER BY \"id\";",
                "SELECT [id] FROM [gcap].[BatchManifest] WHERE [StampMin] >= @From AND [StampMin] < @To ORDER BY [id];"), new { From, To })).AsList();
        }

        /// <summary>
        /// Opens the scratch database, checks that its manifest holds no row that these tests didn't create, since a purge
        /// would remove it, and removes what an earlier run may have left.
        /// </summary>
        static async Task<DbConnection> OpenAndPrepareAsync(string provider)
        {
            var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var foreignRows = await connection.ExecuteScalarAsync<int>(Sql(provider,
                "SELECT COUNT(*) FROM gcap.\"BatchManifest\" WHERE \"StampMin\" < @From OR \"StampMin\" >= @To;",
                "SELECT COUNT(*) FROM [gcap].[BatchManifest] WHERE [StampMin] < @From OR [StampMin] >= @To;"), new { From, To });
            if (foreignRows != 0)
            {
                await connection.DisposeAsync();
                Assert.Fail($"The manifest holds {foreignRows} row(s) that these tests didn't create, which a purge would remove. Point the tests at a scratch database.");
            }
            await CleanUpAsync(connection, provider);
            return connection;
        }

        static async Task CleanUpAsync(DbConnection connection, string provider)
        {
            await connection.ExecuteAsync(Sql(provider,
                "DELETE FROM gcap.\"BatchManifest\" WHERE \"StampMin\" >= @From AND \"StampMin\" < @To; " +
                "DELETE FROM gcap.\"PurgeSummary\" WHERE \"StampMin\" >= @From AND \"StampMin\" < @To;",
                "DELETE FROM [gcap].[BatchManifest] WHERE [StampMin] >= @From AND [StampMin] < @To; " +
                "DELETE FROM [gcap].[PurgeSummary] WHERE [StampMin] >= @From AND [StampMin] < @To;"), new { From, To });
        }
    }
}
