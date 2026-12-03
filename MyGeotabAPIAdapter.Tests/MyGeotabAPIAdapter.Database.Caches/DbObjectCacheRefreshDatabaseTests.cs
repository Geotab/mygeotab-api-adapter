using Dapper;
using Microsoft.Data.SqlClient;
using Moq;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Caches;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.MyGeotabAPI;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the production database caches against a real database, through the real repository and its SQL, on
    /// PostgreSQL and SQL Server. Each refresh must reload every row changed since the cache's default date: one query
    /// then serves all the lookups after the update interval, a row that appears after the cache's last update with an
    /// earlier stamp is still loaded, and a row stamped with exactly the default date, as the schema scripts stamp the
    /// sentinel rows, stays out of the cache. The interval is stepped through each cache's date-time helper instead of
    /// being waited out, and a wrapper around the real repository records each query.
    /// <para>
    /// Opt-in, like <see cref="UnitOfWorkPartialCommitDatabaseTests"/>, whose collection this joins so that the two never
    /// use a database at the same time: set MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and/or
    /// MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to the connection string of a scratch adapter database at the
    /// current version. Without a connection string, a test is skipped. A test adds rows that it recognises by their
    /// GeotabIds, which start with "cacherefreshtest-" (its devices' ids run from 993000001), and deletes them before and
    /// after it runs. It reads whole tables but changes no other row.
    /// </para>
    /// </summary>
    [Collection(nameof(UnitOfWorkPartialCommitDatabaseTestCollection))]
    public class DbObjectCacheRefreshDatabaseTests
    {
        const string TestGeotabIdPrefix = "cacherefreshtest-";
        const string TestGeotabIdPattern = TestGeotabIdPrefix + "%";
        const int TestRowCount = 50;
        const long FirstTestDeviceId = 993000001;
        const long LastTestDeviceId = FirstTestDeviceId + TestRowCount - 1;

        sealed class TestConnectionInfoContainer(ConnectionInfo adapterDatabaseConnectionInfo) : IAdapterDatabaseConnectionInfoContainer
        {
            public ConnectionInfo AdapterDatabaseConnectionInfo { get; } = adapterDatabaseConnectionInfo;
        }

        /// <summary>
        /// Creates the real repository for <typeparamref name="T"/>, wrapped to record each GetAllAsync query: its
        /// changedSince and how many rows it returned.
        /// </summary>
        sealed class RecordingRepository<T> where T : class
        {
            public List<(DateTime? ChangedSince, int RowCount)> Queries { get; } = new();

            public IBaseRepository<T> Create(IConnectionContext connectionContext)
            {
                var realRepository = new BaseRepository<T>(connectionContext);
                var repository = new Mock<IBaseRepository<T>>(MockBehavior.Strict);
                repository
                    .Setup(repo => repo.GetAllAsync(It.IsAny<CancellationTokenSource>(), It.IsAny<int?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                        It.IsAny<bool>(), It.IsAny<IDatabaseUnitOfWorkContext>()))
                    .Returns(async (CancellationTokenSource cancellationTokenSource, int? resultsLimit, DateTime? changedSince, string sortColumnName,
                        bool useStandaloneDbConnection, IDatabaseUnitOfWorkContext uowContext) =>
                    {
                        var rows = (await realRepository.GetAllAsync(cancellationTokenSource, resultsLimit, changedSince, sortColumnName,
                            useStandaloneDbConnection, uowContext)).ToList();
                        Queries.Add((changedSince, rows.Count));
                        return (IEnumerable<T>)rows;
                    });
                return repository.Object;
            }
        }

        /// <summary>
        /// The scratch database's connection string for the <paramref name="provider"/>, or a skip if none was supplied.
        /// </summary>
        static string ConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch adapter database to run this test.");
            }
            return connectionString;
        }

        static DbConnection OpenConnection(string provider, string connectionString)
        {
            DbConnection connection = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
            connection.Open();
            return connection;
        }

        static AdapterDatabaseUnitOfWorkContext CreateContext(string provider, string connectionString) =>
            new(new TestConnectionInfoContainer(new ConnectionInfo(connectionString, provider, Databases.AdapterDatabase, 30)));

        static string Sql(string provider, string postgreSql, string sqlServer) => provider == "PostgreSQL" ? postgreSql : sqlServer;

        // Unspecified, so that PostgreSQL stores it as-is in a timestamp without time zone.
        static DateTime AsStored(DateTime utcDateTime) => DateTime.SpecifyKind(utcDateTime, DateTimeKind.Unspecified);

        static async Task ExecuteAsync(string provider, string connectionString, string postgreSql, string sqlServer, object parameters)
        {
            using var connection = OpenConnection(provider, connectionString);
            await connection.ExecuteAsync(Sql(provider, postgreSql, sqlServer), parameters);
        }

        /// <summary>
        /// Counts the rows of <paramref name="tableName"/> changed since <paramref name="changedSince"/>.
        /// </summary>
        static async Task<long> CountRowsChangedSinceAsync(string provider, string connectionString, string tableName, DateTime changedSince)
        {
            using var connection = OpenConnection(provider, connectionString);
            return await connection.ExecuteScalarAsync<long>(Sql(provider, $@"SELECT COUNT(*) FROM public.""{tableName}"" WHERE ""RecordLastChangedUtc"" > @ChangedSince;",
                $"SELECT COUNT_BIG(*) FROM [dbo].[{tableName}] WHERE RecordLastChangedUtc > @ChangedSince;"), new { ChangedSince = AsStored(changedSince) });
        }

        /// <summary>
        /// Refuses a database in which a device that these tests didn't add has one of the test devices' ids.
        /// </summary>
        static async Task RefuseForeignDevicesInTheTestIdRangeAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            var foreignDevices = await connection.ExecuteScalarAsync<long>(Sql(provider,
                @"SELECT COUNT(*) FROM public.""Devices2"" WHERE id BETWEEN @First AND @Last AND ""GeotabId"" NOT LIKE @Pattern;",
                "SELECT COUNT_BIG(*) FROM [dbo].[Devices2] WHERE id BETWEEN @First AND @Last AND GeotabId NOT LIKE @Pattern;"),
                new { First = FirstTestDeviceId, Last = LastTestDeviceId, Pattern = TestGeotabIdPattern });
            Assert.True(foreignDevices == 0, $"The database holds {foreignDevices} device(s) with ids from {FirstTestDeviceId} to {LastTestDeviceId} that these tests didn't add. Point the tests at a scratch adapter database.");
        }

        /// <summary>
        /// Deletes the rows that these tests add, including any that a stopped run left behind.
        /// </summary>
        static Task DeleteTestRowsAsync(string provider, string connectionString) => ExecuteAsync(provider, connectionString,
            @"DELETE FROM public.""DiagnosticIds2"" WHERE ""GeotabId"" LIKE @Pattern;
DELETE FROM public.""Diagnostics2"" WHERE ""GeotabId"" LIKE @Pattern;
DELETE FROM public.""Devices2"" WHERE id BETWEEN @First AND @Last AND ""GeotabId"" LIKE @Pattern;",
            @"DELETE FROM [dbo].[DiagnosticIds2] WHERE GeotabId LIKE @Pattern;
DELETE FROM [dbo].[Diagnostics2] WHERE GeotabId LIKE @Pattern;
DELETE FROM [dbo].[Devices2] WHERE id BETWEEN @First AND @Last AND GeotabId LIKE @Pattern;",
            new { First = FirstTestDeviceId, Last = LastTestDeviceId, Pattern = TestGeotabIdPattern });

        /// <summary>
        /// Adds test diagnostics numbered from <paramref name="first"/> to Diagnostics2 and DiagnosticIds2. Their
        /// DiagnosticIds2 rows are stamped <paramref name="recordLastChangedUtc"/>, or by the database's clock if it is null.
        /// </summary>
        static Task AddTestDiagnosticsAsync(string provider, string connectionString, int first, int count, DateTime? recordLastChangedUtc = null)
        {
            var postgreSqlStamp = recordLastChangedUtc == null ? "clock_timestamp() AT TIME ZONE 'UTC'" : "@Stamp";
            var sqlServerStamp = recordLastChangedUtc == null ? "SYSUTCDATETIME()" : "@Stamp";
            var parameters = new DynamicParameters(new { Prefix = TestGeotabIdPrefix, Pattern = TestGeotabIdPattern, First = first, Count = count });
            if (recordLastChangedUtc != null)
            {
                parameters.Add("Stamp", AsStored((DateTime)recordLastChangedUtc));
            }
            return ExecuteAsync(provider, connectionString,
                $@"INSERT INTO public.""Diagnostics2"" (""GeotabId"", ""GeotabGUIDString"", ""HasShimId"", ""DiagnosticName"", ""DiagnosticSourceId"", ""DiagnosticSourceName"", ""DiagnosticUnitOfMeasureId"", ""DiagnosticUnitOfMeasureName"", ""EntityStatus"", ""RecordLastChangedUtc"")
SELECT @Prefix || g, gen_random_uuid()::text, false, 'Cache refresh test diagnostic ' || g, 'SourceTestId', 'Test source', 'UnitOfMeasureNoneId', 'None', 1, clock_timestamp() AT TIME ZONE 'UTC'
FROM generate_series(@First, @First + @Count - 1) AS g;
INSERT INTO public.""DiagnosticIds2"" (""GeotabGUIDString"", ""GeotabId"", ""HasShimId"", ""RecordLastChangedUtc"")
SELECT d.""GeotabGUIDString"", d.""GeotabId"", false, {postgreSqlStamp} FROM public.""Diagnostics2"" d
WHERE d.""GeotabId"" LIKE @Pattern AND NOT EXISTS (SELECT 1 FROM public.""DiagnosticIds2"" i WHERE i.""GeotabId"" = d.""GeotabId"");",
                $@"WITH n AS (SELECT TOP (@Count) @First - 1 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects)
INSERT INTO [dbo].[Diagnostics2] (GeotabId, GeotabGUIDString, HasShimId, DiagnosticName, DiagnosticSourceId, DiagnosticSourceName, DiagnosticUnitOfMeasureId, DiagnosticUnitOfMeasureName, EntityStatus, RecordLastChangedUtc)
SELECT CONCAT(@Prefix, g), CONVERT(nvarchar(36), NEWID()), 0, CONCAT(N'Cache refresh test diagnostic ', g), N'SourceTestId', N'Test source', N'UnitOfMeasureNoneId', N'None', 1, SYSUTCDATETIME() FROM n;
INSERT INTO [dbo].[DiagnosticIds2] (GeotabGUIDString, GeotabId, HasShimId, RecordLastChangedUtc)
SELECT d.GeotabGUIDString, d.GeotabId, 0, {sqlServerStamp} FROM [dbo].[Diagnostics2] d
WHERE d.GeotabId LIKE @Pattern AND NOT EXISTS (SELECT 1 FROM [dbo].[DiagnosticIds2] i WHERE i.GeotabId = d.GeotabId);",
                parameters);
        }

        /// <summary>
        /// Adds the active test devices, stamped by the database's clock.
        /// </summary>
        static Task AddTestDevicesAsync(string provider, string connectionString) => ExecuteAsync(provider, connectionString,
            @"INSERT INTO public.""Devices2"" (id, ""GeotabId"", ""DeviceType"", ""Name"", ""EntityStatus"", ""RecordLastChangedUtc"")
SELECT @FirstId + g - 1, @Prefix || g, 'GO9', 'Cache refresh test device ' || g, 1, clock_timestamp() AT TIME ZONE 'UTC'
FROM generate_series(1, @Count) AS g;",
            @"WITH n AS (SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects)
INSERT INTO [dbo].[Devices2] (id, GeotabId, DeviceType, Name, EntityStatus, RecordLastChangedUtc)
SELECT @FirstId + g - 1, CONCAT(@Prefix, g), N'GO9', CONCAT(N'Cache refresh test device ', g), 1, SYSUTCDATETIME() FROM n;",
            new { FirstId = FirstTestDeviceId, Prefix = TestGeotabIdPrefix, Count = TestRowCount });

        static async Task<List<string>> TestDiagnosticGUIDStringsAsync(string provider, string connectionString)
        {
            using var connection = OpenConnection(provider, connectionString);
            return (await connection.QueryAsync<string>(Sql(provider,
                @"SELECT ""GeotabGUIDString"" FROM public.""DiagnosticIds2"" WHERE ""GeotabId"" LIKE @Pattern;",
                "SELECT GeotabGUIDString FROM [dbo].[DiagnosticIds2] WHERE GeotabId LIKE @Pattern;"), new { Pattern = TestGeotabIdPattern })).ToList();
        }

        /// <summary>
        /// After the update interval, all the lookups between them make one query, which reads every row changed since the
        /// default date, and a diagnostic added during the interval is found, even one stamped before the cache's last
        /// update, as a late commit or a database clock behind the adapter's can leave it.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DiagnosticIdCache_LookupsAfterTheInterval_MakeOneFullReload(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await DeleteTestRowsAsync(provider, connectionString);
            try
            {
                await AddTestDiagnosticsAsync(provider, connectionString, 1, TestRowCount);
                var context = CreateContext(provider, connectionString);
                var repository = new RecordingRepository<DbDiagnosticId2>();
                var clock = new CacheUpdateIntervalClock();
                var cache = new GenericGeotabGUIDCacheableDbObjectCache2<DbDiagnosticId2, AdapterDatabaseUnitOfWorkContext>(clock.CreateDateTimeHelper(),
                    new GeotabIdConverter(new ExceptionHelper()), context, repository.Create(context));
                await cache.InitializeAsync(Databases.AdapterDatabase);

                // A diagnostic added during the interval, stamped a minute before the cache's last update, as a late
                // commit or a database clock behind the adapter's can leave it.
                await AddTestDiagnosticsAsync(provider, connectionString, TestRowCount + 1, 1, cache.LastUpdated.AddMinutes(-1));
                await clock.PassTheIntervalAsync(cache.LastUpdated);
                var testGeotabGUIDStrings = await TestDiagnosticGUIDStringsAsync(provider, connectionString);
                foreach (var geotabGUIDString in testGeotabGUIDStrings)
                {
                    Assert.NotNull(await cache.GetObjectIdByGeotabGUIDStringAsync(geotabGUIDString));
                }

                // The initial load, then one reload for all the lookups after the interval, each for every row changed
                // since the default date.
                var expectedRowCount = await CountRowsChangedSinceAsync(provider, connectionString, "DiagnosticIds2", cache.DefaultDateTime);
                Assert.Equal(TestRowCount + 1, testGeotabGUIDStrings.Count);
                Assert.Equal(2, repository.Queries.Count);
                Assert.Equal(expectedRowCount, repository.Queries[1].RowCount);
                Assert.All(repository.Queries, query => Assert.Equal(cache.DefaultDateTime, query.ChangedSince));
            }
            finally
            {
                await DeleteTestRowsAsync(provider, connectionString);
            }
        }

        /// <summary>
        /// After a merge marks a device deleted, a forced refresh, which each reference processor requests after a
        /// merge, loads the change with every other row changed since the default date, even when the database stamped
        /// the change with a clock behind the adapter's. A device stamped with exactly the default date, as the schema
        /// scripts stamp the sentinel rows, stays out of the cache.
        /// </summary>
        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task DeviceCache_AForcedRefreshAfterADeviceIsMarkedDeleted_LoadsTheChange(string provider)
        {
            var connectionString = ConnectionStringOrSkip(provider);
            await RefuseForeignDevicesInTheTestIdRangeAsync(provider, connectionString);
            await DeleteTestRowsAsync(provider, connectionString);
            try
            {
                await AddTestDevicesAsync(provider, connectionString);
                var context = new GenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext>(CreateContext(provider, connectionString));
                var repository = new RecordingRepository<DbDevice2>();
                var cache = new AdapterGenericDbObjectCache<DbDevice2>(new CacheUpdateIntervalClock().CreateDateTimeHelper(), context, repository.Create(context));

                // A test device stamped with exactly the default date, as the schema scripts stamp the sentinel rows.
                var defaultDatedDeviceId = LastTestDeviceId;
                await ExecuteAsync(provider, connectionString,
                    @"UPDATE public.""Devices2"" SET ""RecordLastChangedUtc"" = @Stamp WHERE id = @Id;",
                    "UPDATE [dbo].[Devices2] SET RecordLastChangedUtc = @Stamp WHERE id = @Id;",
                    new { Id = defaultDatedDeviceId, Stamp = AsStored(cache.DefaultDateTime) });
                await cache.InitializeAsync(Databases.AdapterDatabase);

                // As a merge marks a device that is missing from MyGeotab, with the change stamped a minute before the
                // cache's last update, as a database clock behind the adapter's would stamp it.
                var deletedDeviceId = FirstTestDeviceId + 1;
                await ExecuteAsync(provider, connectionString,
                    @"UPDATE public.""Devices2"" SET ""EntityStatus"" = 0, ""RecordLastChangedUtc"" = @Stamp WHERE id = @Id;",
                    "UPDATE [dbo].[Devices2] SET EntityStatus = 0, RecordLastChangedUtc = @Stamp WHERE id = @Id;",
                    new { Id = deletedDeviceId, Stamp = AsStored(cache.LastUpdated.AddMinutes(-1)) });
                await cache.UpdateAsync(true);

                var expectedRowCount = await CountRowsChangedSinceAsync(provider, connectionString, "Devices2", cache.DefaultDateTime);
                Assert.Equal(0, (await cache.GetObjectAsync(deletedDeviceId)).EntityStatus);
                Assert.Equal(1, (await cache.GetObjectAsync(FirstTestDeviceId)).EntityStatus);
                Assert.Null(await cache.GetObjectAsync(defaultDatedDeviceId));
                Assert.Equal(expectedRowCount, cache.Count);
                // The initial load and the forced refresh, each for every row changed since the default date.
                Assert.Equal(2, repository.Queries.Count);
                Assert.Equal(expectedRowCount, repository.Queries[1].RowCount);
                Assert.All(repository.Queries, query => Assert.Equal(cache.DefaultDateTime, query.ChangedSince));
            }
            finally
            {
                await DeleteTestRowsAsync(provider, connectionString);
            }
        }
    }
}
