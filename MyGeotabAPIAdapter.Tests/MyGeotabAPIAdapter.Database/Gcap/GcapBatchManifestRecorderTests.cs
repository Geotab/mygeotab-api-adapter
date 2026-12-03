using Dapper;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Unit tests for <see cref="GcapTimeRange"/> and for <see cref="GcapBatchManifestRecorder"/>'s refusal of an entry
    /// whose class is written on another connection: a manifest row on the wrong connection would commit with the wrong
    /// part of a unit of work.
    /// </summary>
    public class GcapBatchManifestRecorderTests
    {
        static readonly DateTime T = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void TimeRange_Of_FindsTheLowestAndHighest_OrNullForNoItems()
        {
            var times = new[] { T.AddHours(2), T, T.AddHours(-3), T.AddHours(1) };

            Assert.Equal(new GcapTimeRange(T.AddHours(-3), T.AddHours(2)), GcapTimeRange.Of(times, time => time));
            Assert.Null(GcapTimeRange.Of(Array.Empty<DateTime>(), time => time));
        }

        [Fact]
        public void TimeRange_OfNullableValues_SkipsNulls()
        {
            var times = new DateTime?[] { null, T, null, T.AddMinutes(5) };

            Assert.Equal(new GcapTimeRange(T, T.AddMinutes(5)), GcapTimeRange.Of(times, time => time));
            Assert.Null(GcapTimeRange.Of(new DateTime?[] { null }, time => time));
        }

        [Fact]
        public void TimeRange_Union_CoversEveryRangeAndIgnoresNulls()
        {
            var union = GcapTimeRange.Union(new GcapTimeRange(T, T.AddHours(1)), null, new GcapTimeRange(T.AddDays(-1), T.AddMinutes(1)));

            Assert.Equal(new GcapTimeRange(T.AddDays(-1), T.AddHours(1)), union);
            Assert.Null(GcapTimeRange.Union(null, null));
        }

        [Fact]
        public async Task Recorder_WithAnEntryOfAnotherClass_RefusesItBeforeTouchingTheDatabase()
        {
            var writer = new Mock<IGcapManifestWriter>(MockBehavior.Strict);
            var context = new Mock<IDatabaseUnitOfWorkContext>(MockBehavior.Strict);
            var recorder = new GcapBatchManifestRecorder(writer.Object);
            var insertOnly = GcapManifestEntry.ForInsertOnlyFeed(GcapStreamCatalog.GetByTableName("BinaryData2"), 1, 1, T, T, GcapLocatorChooser.ChooseForWindowsOnly(GcapStreamCatalog.GetByTableName("BinaryData2"), new[] { T }));
            var merge = GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("Trips2"), 1, 1, T, T, T, T);
            var intent = GcapManifestEntry.ForLocationIntent(GcapStreamCatalog.GetByTableName("StatusDataLocations2"), 1, T, T, T);

            await Assert.ThrowsAsync<ArgumentException>(() => recorder.RecordMergeAsync(context.Object, insertOnly, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => recorder.RecordInsertOnlyFeedBatchAsync(context.Object, merge, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => recorder.RecordLocationIntentAsync(context.Object, merge, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => recorder.RecordMergeAsync(context.Object, intent, TestContext.Current.CancellationToken));
        }
    }

    /// <summary>
    /// Runs <see cref="GcapBatchManifestRecorder"/> inside real units of work. A manifest row must commit exactly when
    /// its batch does: an insert-only feed's on the bulk connection with its rows and tracking update, a merge's on the base
    /// connection with the merge, and a location intent on a connection of its own, durable before its update starts.
    /// Each test identifies its rows by stamps in 2001 and deletes them afterwards. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapBatchManifestRecorderDatabaseTests
    {
        static readonly DateTime TestStamp = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        static GcapManifestEntry InsertOnlyFeedEntry()
        {
            var stream = GcapStreamCatalog.GetByTableName("LogRecords2");
            return GcapManifestEntry.ForInsertOnlyFeed(stream, 11, 1, TestStamp, TestStamp, GcapLocatorChooser.ChooseForDeviceFeed(stream, new[] { (1L, TestStamp) }));
        }

        static GcapManifestEntry MergeEntry()
        {
            return GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("Trips2"), 12, 1, TestStamp, TestStamp, TestStamp, TestStamp);
        }

        [Theory]
        [InlineData("PostgreSQL", true)]
        [InlineData("PostgreSQL", false)]
        [InlineData("SQLServer", true)]
        [InlineData("SQLServer", false)]
        public async Task EachRow_IsWrittenOnItsBatchsConnection_AndCommitsOrRollsBackWithIt(string provider, bool commit)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
            var recorder = new GcapBatchManifestRecorder(new GcapManifestWriter());
            try
            {
                using (var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase))
                {
                    await recorder.RecordInsertOnlyFeedBatchAsync(context, InsertOnlyFeedEntry(), TestContext.Current.CancellationToken);
                    await recorder.RecordMergeAsync(context, MergeEntry(), TestContext.Current.CancellationToken);

                    var bulk = provider == "PostgreSQL" ? ((DbConnection)context.GetNpgsqlConnection(), (DbTransaction)context.GetNpgsqlTransaction()) : (context.GetSqlConnection(), context.GetSqlTransaction());
                    var @base = (context.GetConnection(), context.GetTransaction());
                    Assert.Equal(1, await CountTestRowsAsync(bulk, provider, "LogRecords2"));
                    Assert.Equal(0, await CountTestRowsAsync(@base, provider, "LogRecords2"));
                    Assert.Equal(1, await CountTestRowsAsync(@base, provider, "Trips2"));
                    Assert.Equal(0, await CountTestRowsAsync(bulk, provider, "Trips2"));

                    if (commit)
                    {
                        await unitOfWork.CommitAsync();
                    }
                    else
                    {
                        await unitOfWork.RollBackAsync();
                    }
                }

                await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                var expected = commit ? 1 : 0;
                Assert.Equal(expected, await CountTestRowsAsync((connection, null), provider, "LogRecords2"));
                Assert.Equal(expected, await CountTestRowsAsync((connection, null), provider, "Trips2"));
            }
            finally
            {
                await DeleteTestRowsAsync(provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ALocationIntent_IsDurableBeforeItsUpdateStarts(string provider)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
            var recorder = new GcapBatchManifestRecorder(new GcapManifestWriter());
            var intent = GcapManifestEntry.ForLocationIntent(GcapStreamCatalog.GetByTableName("FaultDataLocations2"), 3, TestStamp, TestStamp.AddDays(-1), TestStamp);
            try
            {
                await recorder.RecordLocationIntentAsync(context, intent, TestContext.Current.CancellationToken);

                await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                Assert.Equal(1, await CountTestRowsAsync((connection, null), provider, "FaultDataLocations2"));
            }
            finally
            {
                await DeleteTestRowsAsync(provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ReadDatabaseUtcNow_RunsOnTheBaseConnectionInsideTheUnitOfWork(string provider)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider);
            var recorder = new GcapBatchManifestRecorder(new GcapManifestWriter());

            using var unitOfWork = context.CreateUnitOfWork(Databases.AdapterDatabase);
            var databaseUtcNow = await recorder.ReadDatabaseUtcNowAsync(context, TestContext.Current.CancellationToken);
            await unitOfWork.RollBackAsync();

            Assert.InRange(databaseUtcNow, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        }

        /// <summary>
        /// Counts this test's rows for <paramref name="tableName"/> as <paramref name="session"/> sees them. On SQL Server
        /// the read skips rows another session holds locked (READPAST), as PostgreSQL's snapshot does, rather than waiting
        /// for them.
        /// </summary>
        static async Task<int> CountTestRowsAsync((DbConnection Connection, DbTransaction Transaction) session, string provider, string tableName)
        {
            var sql = provider == "PostgreSQL"
                ? "SELECT COUNT(*) FROM gcap.\"BatchManifest\" WHERE \"TableName\" = @TableName AND \"StampMin\" >= @From AND \"StampMin\" < @To;"
                : "SELECT COUNT(*) FROM [gcap].[BatchManifest] WITH (READPAST) WHERE [TableName] = @TableName AND [StampMin] >= @From AND [StampMin] < @To;";
            return await session.Connection.ExecuteScalarAsync<int>(sql, new { TableName = tableName, From = new DateTime(2001, 1, 1), To = new DateTime(2002, 1, 1) }, session.Transaction);
        }

        static async Task DeleteTestRowsAsync(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var sql = provider == "PostgreSQL"
                ? "DELETE FROM gcap.\"BatchManifest\" WHERE \"StampMin\" >= @From AND \"StampMin\" < @To;"
                : "DELETE FROM [gcap].[BatchManifest] WHERE [StampMin] >= @From AND [StampMin] < @To;";
            await connection.ExecuteAsync(sql, new { From = new DateTime(2001, 1, 1), To = new DateTime(2002, 1, 1) });
        }
    }
}
