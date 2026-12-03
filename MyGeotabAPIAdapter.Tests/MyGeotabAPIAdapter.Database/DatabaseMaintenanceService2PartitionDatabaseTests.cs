using Dapper;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using MyGeotabAPIAdapter.Services;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs <see cref="DatabaseMaintenanceService2"/>'s partition run at startup against a real PostgreSQL database, with
    /// the adapter's own unit of work context and repositories, where more partitions are missing than one call of
    /// spManagePartitions creates. The run must call the function until it reports that none remain, each call a
    /// transaction of its own, and so end with every missing partition created, in two batches. The service's unit tests
    /// mock the repository; only a real database shows that the call, its parameters and the read of its result work.
    /// <para>
    /// Opt-in: the scratch adapter database (version 5.3.0.0 or later, any partition interval) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING names; without one, the test is skipped. The login must own the
    /// adapter's tables, or be a superuser. The test first creates any partitions still missing, committed; then detaches
    /// and drops the newest periods' partitions of every partitioned table (each must be empty), one period per committed
    /// transaction, so that no transaction takes many lock table entries; and runs the service, which creates them again.
    /// If the run fails, the test creates them again itself. Don't point it at a database an adapter is writing to.
    /// </para>
    /// </summary>
    [Collection(nameof(PostgreSqlPartitionLockDatabaseTestCollection))]
    public class DatabaseMaintenanceService2PartitionDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;

        // The most partitions one call creates, as the service passes it.
        const int MaxPartitionsToCreatePerCall = 180;

        const string ManagePartitionsSql = @"SELECT public.""spManagePartitions""(@MinDateTimeUTC::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer);";

        const string PartitionedTableCountSql = @"
SELECT count(*)
FROM pg_catalog.pg_partitioned_table pt
JOIN pg_catalog.pg_class pc ON pc.oid = pt.partrelid
JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
WHERE pn.nspname = 'public';";

        // Every dated partition of the partitioned tables in public: its table, name and bounds, and the transaction that
        // created it (pg_class.xmin).
        const string DatedPartitionsSql = @"
SELECT parent.relname AS ""TableName"",
       k.relname AS ""PartitionName"",
       pg_catalog.pg_get_expr(k.relpartbound, k.oid) AS ""Bounds"",
       k.xmin::text AS ""CreatedBy""
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'public' AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT';";

        sealed record DatedPartition(string TableName, string PartitionName, string Bounds, string CreatedBy)
        {
            public string Key => $"{TableName}|{PartitionName}|{Bounds}";
        }

        static async Task<List<DatedPartition>> DatedPartitionsAsync(NpgsqlConnection connection)
        {
            return (await connection.QueryAsync<DatedPartition>(DatedPartitionsSql, commandTimeout: CommandTimeoutSeconds)).ToList();
        }

        /// <summary>
        /// Calls the function, each call committed on its own, until it reports that no partitions remain.
        /// </summary>
        static async Task CreateMissingPartitionsAsync(NpgsqlConnection connection, DbDBPartitionInfo2 partitionInfo)
        {
            for (var call = 0; call < 1000; call++)
            {
                var morePartitionsRemain = await connection.ExecuteScalarAsync<bool>(ManagePartitionsSql,
                    new { MinDateTimeUTC = partitionInfo.InitialMinDateTimeUTC, PartitionInterval = partitionInfo.InitialPartitionInterval, MaxPartitionsToCreate = MaxPartitionsToCreatePerCall },
                    commandTimeout: CommandTimeoutSeconds);
                if (morePartitionsRemain == false)
                {
                    return;
                }
            }
            throw new InvalidOperationException("spManagePartitions still reported partitions remaining after 1000 calls.");
        }

        static DatabaseMaintenanceService2 CreateService(IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, DbDBPartitionInfo2 partitionInfo)
        {
            var service = new DatabaseMaintenanceService2(Mock.Of<IAdapterConfiguration>(), Mock.Of<IAdapterEnvironment<DbOServiceTracking2>>(), Mock.Of<IAdapterDatabaseObjectNames>(),
                new NoWaitAwaiter<DatabaseMaintenanceService2>(), Mock.Of<IDateTimeHelper>(), Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbDBMaintenanceLog2>>(),
                Mock.Of<IServiceTracker<DbOServiceTracking2>>(), new RecordingStateMachine(), Mock.Of<IStringHelper>(), context, Mock.Of<IGcapWriterStatusReporter>(),
                new Mock<IGcapManifestPurger>(MockBehavior.Strict).Object, new Mock<IGcapMaintenanceRequestStore>(MockBehavior.Strict).Object, Mock.Of<IAdapterStopTokens>());
            typeof(DatabaseMaintenanceService2).GetProperty(nameof(DatabaseMaintenanceService2.CurrentDbDBPartitionInfo2)).SetValue(service, partitionInfo);
            return service;
        }

        /// <summary>
        /// With more partitions missing than one call creates, the partition run at startup creates every one of them again,
        /// with its name and bounds, in two calls committed separately: the recreated partitions carry exactly two creating
        /// transactions, neither with more than one call's worth of partitions.
        /// </summary>
        [Fact]
        public async Task StartupPartitionRun_WithMorePartitionsMissingThanOneCallCreates_CreatesThemAllInTwoTransactions()
        {
            var connectionString = UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            var partitionInfo = await connection.QuerySingleOrDefaultAsync<DbDBPartitionInfo2>(
                @"SELECT id, ""InitialMinDateTimeUTC"", ""InitialPartitionInterval"", ""RecordCreationTimeUtc"" FROM public.""DBPartitionInfo2"" ORDER BY id LIMIT 1;");
            if (partitionInfo == null)
            {
                Assert.Skip("The database has no DBPartitionInfo2 row: set it up, partitions included, before running this test.");
            }

            // Bring the partitions up to date first, so that the partitions missing are exactly those removed below.
            await CreateMissingPartitionsAsync(connection, partitionInfo);

            var tables = await connection.ExecuteScalarAsync<int>(PartitionedTableCountSql);
            Assert.True(tables > 0, "The database has no partitioned tables in public.");
            // Enough periods that their partitions are more than one call creates.
            var periods = MaxPartitionsToCreatePerCall / tables + 2;

            var partitionsBefore = await DatedPartitionsAsync(connection);
            // Each table keeps at least one dated partition, from which the function resumes; with none, it would start at
            // the database's first period, and create partitions that were never there.
            var fewestPartitionsInATable = partitionsBefore.GroupBy(partition => partition.TableName).Select(group => group.Count()).DefaultIfEmpty(0).Min();
            if (fewestPartitionsInATable < periods + 1)
            {
                Assert.Skip($"This test removes the newest {periods} periods' partitions ({tables} partitioned tables; one call creates at most {MaxPartitionsToCreatePerCall}), and needs at least {periods + 1} dated partitions in every partitioned table; the fewest in one is {fewestPartitionsInATable}. Set the database up with an earlier minimum date.");
            }

            await PostgreSqlPartitionLockDatabaseTests.SkipIfTooManyPartitionsToRemoveAsync(connection);

            var runSucceeded = false;
            try
            {
                // One period per committed transaction, so that no transaction holds many lock table entries.
                for (var period = 0; period < periods; period++)
                {
                    await connection.ExecuteAsync(PostgreSqlPartitionLockDatabaseTests.DropNewestPeriodsSql(1), commandTimeout: CommandTimeoutSeconds);
                }
                var keysAfterRemoval = (await DatedPartitionsAsync(connection)).Select(partition => partition.Key).ToHashSet();
                var removed = partitionsBefore.Where(partition => keysAfterRemoval.Contains(partition.Key) == false).ToList();
                Assert.Equal(periods * tables, removed.Count);
                Assert.True(removed.Count > MaxPartitionsToCreatePerCall);

                var context = UnitOfWorkPartialCommitDatabaseTests.CreateContext("PostgreSQL", connectionString);
                var service = CreateService(context, partitionInfo);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

                var maintenanceLog = await service.PartitionDatabaseIfNeededAsync(cancellationTokenSource, TestContext.Current.CancellationToken);

                Assert.NotNull(maintenanceLog);
                Assert.True(maintenanceLog.Success);
                runSucceeded = true;

                var partitionsAfter = (await DatedPartitionsAsync(connection)).ToDictionary(partition => partition.Key);
                var missing = removed.Where(partition => partitionsAfter.ContainsKey(partition.Key) == false).Select(partition => partition.PartitionName).ToList();
                Assert.True(missing.Count == 0, $"{missing.Count} removed partition(s) were not created again with the same name and bounds, among them: {string.Join(", ", missing.Take(10))}.");
                Assert.Equal(partitionsBefore.Count, partitionsAfter.Count);

                var batches = removed.GroupBy(partition => partitionsAfter[partition.Key].CreatedBy).Select(group => group.Count()).ToList();
                Assert.True(batches.Count == 2, $"The recreated partitions were created by {batches.Count} transaction(s), not 2: {string.Join(", ", batches)} partition(s) each.");
                Assert.All(batches, batch => Assert.InRange(batch, 1, MaxPartitionsToCreatePerCall));
            }
            finally
            {
                if (runSucceeded == false)
                {
                    await CreateMissingPartitionsAsync(connection, partitionInfo);
                }
            }
        }
    }
}
