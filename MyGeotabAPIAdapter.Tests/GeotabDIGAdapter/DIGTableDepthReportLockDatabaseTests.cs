using Dapper;
using Moq;
using MyGeotabAPIAdapter.Configuration;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using MyGeotabAPIAdapter.Database.EntityPersisters;
using MyGeotabAPIAdapter.Database.Models;
using MyGeotabAPIAdapter.Helpers;
using MyGeotabAPIAdapter.Logging;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGDatabaseMaintenanceServicePartitionDatabaseTests;
using static MyGeotabAPIAdapter.Tests.DIGManagePartitionsDatabaseTests;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's table-depth report against real databases. On PostgreSQL it checks how much of the server's
    /// shared lock table the report holds at once, and that counting one table after another keeps the report within the one
    /// time limit it had as a single statement; on SQL Server, which has no fixed-size lock table, that the report's statements
    /// run and give the right counts. A read through a partitioned table locks every partition, and each partition's
    /// indexes, until the transaction ends - about three entries per partition - in a lock table that every database on the
    /// server shares and that is sized when the server starts (7,808 entries with the default settings). A report that counted
    /// every table in one statement held every fail table's partitions at once, which grows without limit as partitions
    /// accumulate. Counted one table per statement, each in a transaction of its own, it holds at most one table's.
    /// <para>
    /// The test sees what the report holds by making it wait: another session holds a lock on the DEFAULT partition of the
    /// fail table counted last, so the report stops there, still holding whatever it has already locked, and the test reads
    /// that backend's locks. Every gda relation it holds must belong to that one table.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING and/or GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING to
    /// a scratch database holding the current gda schema; without one, a test is skipped. The login must own the gda tables, or
    /// be a superuser. A test refuses a database the adapter has used, or whose partitioned tables hold any row. On SQL Server
    /// the test writes three failure records and deletes them again. The time-limit test changes nothing. The PostgreSQL lock
    /// test commits: it removes every dated partition and the
    /// DigPartitionInfo row, creates fourteen months of monthly partitions (fifteen partitions per table with the DEFAULT one),
    /// writes three failure records and deletes them again, and finally puts back the partitions and the DigPartitionInfo row
    /// the database had. Each step commits after every <see cref="DropsPerCleanupTransaction"/> partitions. With the report
    /// as it was, the waiting statement held locks on all 27 counted tables, 676 lock table entries; as it is, on the one table
    /// it was counting, 29 entries. Don't point it at a database an adapter is writing to.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGTableDepthReportLockDatabaseTests
    {
        const string ServiceLoggerName = "GeotabDIGAdapter.Services.DatabaseMaintenanceService";

        /// <summary>How long the test waits for the report to reach the locked partition.</summary>
        static readonly TimeSpan BlockedBackendWaitTimeout = TimeSpan.FromSeconds(15);

        // Each gda relation the backend holds a granted lock on, named by the table it belongs to: a partition, or the index
        // of a partition or of a partitioned table, by its top partitioned table (pg_partition_ancestors returns nothing for
        // a relation that is neither); the index of any other table by that table; a table by itself.
        const string HeldGdaTablesSql = @"
SELECT DISTINCT COALESCE(root.relname, indexed.relname, c.relname)
FROM pg_catalog.pg_locks l
JOIN pg_catalog.pg_class c ON c.oid = l.relation
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'gda'
LEFT JOIN pg_catalog.pg_index i ON i.indexrelid = c.oid
LEFT JOIN pg_catalog.pg_class indexed ON indexed.oid = i.indrelid
LEFT JOIN LATERAL (
    SELECT r.relname
    FROM pg_catalog.pg_partition_ancestors(COALESCE(i.indrelid, c.oid)) a
    JOIN pg_catalog.pg_class r ON r.oid = a.relid
    WHERE r.relispartition = false) root ON true
WHERE l.pid = @Pid AND l.granted AND l.locktype = 'relation';";

        // The objects the backend holds a lock on in the shared lock table: one entry per object, whatever the number of lock
        // modes held on it. A lock held through the fast path is not in that table.
        const string LockedObjectsSql = @"
SELECT count(DISTINCT concat_ws('|', locktype, database, relation, page, tuple, virtualxid, transactionid, classid, objid, objsubid))
FROM pg_catalog.pg_locks
WHERE pid = @Pid AND granted AND NOT fastpath;";

        // The tables the report counts, as the service finds them.
        const string CountableTablesSql = @"
SELECT count(*)
FROM pg_catalog.pg_class c
JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'gda'
WHERE c.relkind IN ('r', 'p') AND c.relispartition = false AND (left(c.relname, 2) = 'Q_' OR c.relname = 'DIGInvalidRecords');";

        const string MSSQLCountableTablesSql = @"
SELECT COUNT(*)
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = 'gda' AND (LEFT(t.name, 2) = 'Q_' OR t.name = 'DIGInvalidRecords');";

        const string MSSQLInsertVinFailSql = @"
INSERT INTO [gda].[Q_VinRecordsFail] ([OriginalQueueId], [ThirdPartyId], [DateTime], [VehicleIdentificationNumber], [OriginalRecordLastChangedUtc], [FailureReason], [RecordCreationTimeUtc])
VALUES (1, 'partition-test', @Created, '1HGCM82633A004352', @Created, 'partition test', @Created);";

        const string MSSQLInsertBinaryFailSql = @"
INSERT INTO [gda].[Q_BinaryRecordsFail] ([OriginalQueueId], [ThirdPartyId], [DateTime], [Data], [OriginalRecordLastChangedUtc], [FailureReason], [RecordCreationTimeUtc])
VALUES (1, 'partition-test', @Created, 0x00, @Created, 'partition test', @Created);";

        /// <summary>
        /// The service, with what its depth report reads: the configuration (no depth warning threshold), the database object
        /// names, a real identifier check and the database context, whose database timeout is the report's time limit.
        /// </summary>
        static DigMaintenanceService CreateService(string provider, string connectionString, IExceptionHelper exceptionHelper = null, int timeoutSecondsForDatabaseTasks = 30)
        {
            var configuration = new Mock<IDIGAdapterConfiguration>();
            configuration.Setup(adapterConfiguration => adapterConfiguration.QueueDepthWarningThreshold).Returns(0);
            return new DigMaintenanceService(configuration.Object, Mock.Of<IAdapterStopTokens>(), Mock.Of<global::GeotabDIGAdapter.IAdapterEnvironment<DbGdaOServiceTracking>>(),
                null, new DIGAdapterDatabaseObjectNames(), exceptionHelper ?? Mock.Of<IExceptionHelper>(), Mock.Of<IGenericEntityPersister<DbGdaDigMaintenanceLog>>(),
                Mock.Of<global::GeotabDIGAdapter.IServiceTracker<DbGdaOServiceTracking>>(), null, new StringHelper(), UnitOfWorkPartialCommitDatabaseTests.CreateContext(provider, connectionString, timeoutSecondsForDatabaseTasks));
        }

        /// <summary>
        /// Fifteen partitions per fail table, and another session holding the DEFAULT partition of the fail table counted
        /// last: while the report waits for it, it holds locks on that table alone - no partition, index or table of any other
        /// - and once the lock is released it logs its report as before, with the right counts.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_DepthReport_HoldsOnlyTheTableItIsCounting()
        {
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var snapshot = await CaptureAsync(connection);
            var serviceConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = $"DepthReportLockTest{Guid.NewGuid():N}" }.ConnectionString;
            var recordsWritten = false;
            try
            {
                await DropPartitionsCommittedAsync(connection, snapshot.DatedPartitions);
                await connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"";");
                await CreatePartitionsCommittedAsync(connection, MonthStart(-12), "monthly");
                var partitions = await PartitionsAsync(connection);
                var tables = await PartitionedTablesAsync(connection);
                Assert.Equal(VinFailTable, tables.Last());
                Assert.All(tables, table => Assert.Equal(15, partitions.Count(partition => partition.TableName == table)));
                await SkipIfTooManyPartitionsToReadThroughAParentAsync(connection);

                recordsWritten = true;
                await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
                {
                    var thisMonth = DateTime.UtcNow.Date;
                    await InsertFailRecordAsync(connection, transaction, VinFailTable, thisMonth);
                    await InsertFailRecordAsync(connection, transaction, VinFailTable, thisMonth);
                    await InsertFailRecordAsync(connection, transaction, BinaryFailTable, thisMonth);
                    await transaction.CommitAsync(TestContext.Current.CancellationToken);
                }
                var countableTables = await connection.ExecuteScalarAsync<long>(CountableTablesSql);

                var service = CreateService("PostgreSQL", serviceConnectionString);
                var lockedPartition = partitions.Single(partition => partition.TableName == VinFailTable && partition.IsDefault).PartitionName;
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                using var capture = new InfoLogCapture(ServiceLoggerName);

                List<string> heldTables;
                long lockedObjects;
                await using (var blocker = await OpenPostgreSqlAsync(connectionString))
                {
                    Task report;
                    await using (var blockerTransaction = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken))
                    {
                        await blocker.ExecuteAsync($@"LOCK TABLE ONLY gda.""{lockedPartition}"" IN ACCESS EXCLUSIVE MODE;", transaction: blockerTransaction);
                        report = service.ReportTableDepthsAsync(cancellationTokenSource);
                        try
                        {
                            var pid = await WaitForBlockedBackendAsync(connection, serviceConnectionString, report);
                            heldTables = (await connection.QueryAsync<string>(HeldGdaTablesSql, new { Pid = pid })).OrderBy(name => name, StringComparer.Ordinal).ToList();
                            lockedObjects = await connection.ExecuteScalarAsync<long>(LockedObjectsSql, new { Pid = pid });
                        }
                        finally
                        {
                            await blockerTransaction.RollbackAsync(TestContext.Current.CancellationToken);
                        }
                    }
                    await report;
                }

                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{tables.Count} partitioned tables of 15 partitions each. Waiting on {lockedPartition}, the report held locks on {heldTables.Count} gda table(s) [{string.Join(", ", heldTables)}] and {lockedObjects} lock table entries.");
                Assert.Equal(new[] { VinFailTable }, heldTables);

                var depthReport = Assert.Single(capture.Events, line => line.StartsWith("Info|Table depth report.", StringComparison.Ordinal));
                Assert.Contains("Live queues: 0 record(s) (delta: initial); fail tables: 3 (delta: initial); invalid records: 0 (delta: initial).", depthReport);
                Assert.Contains($"Non-empty: [{VinFailTable}:2, {BinaryFailTable}:1].", depthReport);
                Assert.Matches(new Regex($@"\. {countableTables} table\(s\) counted in \d+ms\.$"), depthReport);
            }
            finally
            {
                // The service opens its connections with the raised command timeout, so that is the pool to clear.
                using (var pooled = new NpgsqlConnection(ConnectionProvider.ConnectionStringWithCommandTimeout(serviceConnectionString, true)))
                {
                    NpgsqlConnection.ClearPool(pooled);
                }
                if (recordsWritten)
                {
                    await connection.ExecuteAsync(@"DELETE FROM gda.""Q_VinRecordsFail"" WHERE ""ThirdPartyId"" = 'partition-test'; DELETE FROM gda.""Q_BinaryRecordsFail"" WHERE ""ThirdPartyId"" = 'partition-test';");
                }
                await RestoreAsync(connection, snapshot);
            }
        }

        /// <summary>
        /// The report as a whole keeps the time limit it had as one statement, the database timeout - here 10 seconds. Another
        /// session holds the first fail table counted for 7 seconds, less than the limit, and the last one for longer than the
        /// test waits: the report gives up once its 10 seconds are spent, while it waits for the last table, rather than give that
        /// table 10 seconds of its own and give up after 17.
        /// </summary>
        [Fact]
        public async Task PostgreSQL_DepthReport_GivesUpWhenItsTimeLimitIsSpent()
        {
            const int timeLimitSeconds = 10;
            var connectionString = ConnectionStringOrSkip("PostgreSQL");
            await using var connection = await OpenPostgreSqlAsync(connectionString);
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            await SkipIfTooManyPartitionsToReadThroughAParentAsync(connection);
            var partitions = await PartitionsAsync(connection);
            var tables = await PartitionedTablesAsync(connection);
            Assert.Equal(VinFailTable, tables.Last());
            var firstLocked = partitions.Single(partition => partition.TableName == tables.First() && partition.IsDefault).PartitionName;
            var lastLocked = partitions.Single(partition => partition.TableName == VinFailTable && partition.IsDefault).PartitionName;

            var exceptionHelper = new Mock<IExceptionHelper>();
            var service = CreateService("PostgreSQL", connectionString, exceptionHelper.Object, timeLimitSeconds);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var capture = new InfoLogCapture(ServiceLoggerName);

            TimeSpan elapsed;
            bool finished;
            await using (var firstBlocker = await OpenPostgreSqlAsync(connectionString))
            await using (var lastBlocker = await OpenPostgreSqlAsync(connectionString))
            {
                await using var firstTransaction = await firstBlocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await using var lastTransaction = await lastBlocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await firstBlocker.ExecuteAsync($@"LOCK TABLE ONLY gda.""{firstLocked}"" IN ACCESS EXCLUSIVE MODE;", transaction: firstTransaction);
                await lastBlocker.ExecuteAsync($@"LOCK TABLE ONLY gda.""{lastLocked}"" IN ACCESS EXCLUSIVE MODE;", transaction: lastTransaction);

                var stopwatch = Stopwatch.StartNew();
                var report = service.ReportTableDepthsAsync(cancellationTokenSource);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
                    await firstTransaction.RollbackAsync(TestContext.Current.CancellationToken);
                    finished = await Task.WhenAny(report, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)) == report;
                    elapsed = stopwatch.Elapsed;
                }
                finally
                {
                    await lastTransaction.RollbackAsync(TestContext.Current.CancellationToken);
                    await report;
                }
            }

            TestContext.Current.TestOutputHelper?.WriteLine($"With a time limit of {timeLimitSeconds} s, the report ended after {elapsed.TotalSeconds:0.0} s.");
            Assert.True(finished, $"The report was still running {elapsed.TotalSeconds:0.0} s after it started.");
            Assert.DoesNotContain(capture.Events, line => line.StartsWith("Info|Table depth report.", StringComparison.Ordinal));
            exceptionHelper.Verify(helper => helper.LogException(It.IsAny<Exception>(), NLogLogLevelName.Warn, It.Is<string>(message => message.Contains("could not report table depths"))), Times.Once);
            Assert.InRange(elapsed.TotalSeconds, timeLimitSeconds - 0.5, timeLimitSeconds + 3.5);
        }

        /// <summary>
        /// On SQL Server the report counts each table in a statement of its own too: every statement runs, its two columns are
        /// read, and the report is logged as before, with the right counts.
        /// </summary>
        [Fact]
        public async Task SQLServer_DepthReport_CountsEveryTable()
        {
            var connectionString = ConnectionStringOrSkip("SQLServer");
            using var connection = UnitOfWorkPartialCommitDatabaseTests.OpenConnection("SQLServer", connectionString);
            await RefuseUsedDatabaseAsync(connection, "SQLServer");
            var countableTables = await connection.ExecuteScalarAsync<int>(MSSQLCountableTablesSql);
            try
            {
                var created = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Unspecified);
                await connection.ExecuteAsync(MSSQLInsertVinFailSql, new { Created = created });
                await connection.ExecuteAsync(MSSQLInsertVinFailSql, new { Created = created });
                await connection.ExecuteAsync(MSSQLInsertBinaryFailSql, new { Created = created });

                var service = CreateService("SQLServer", connectionString);
                using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                IList<string> events;
                using (var capture = new InfoLogCapture(ServiceLoggerName))
                {
                    await service.ReportTableDepthsAsync(cancellationTokenSource);
                    events = capture.Events;
                }

                var depthReport = Assert.Single(events, line => line.StartsWith("Info|Table depth report.", StringComparison.Ordinal));
                Assert.Contains("Live queues: 0 record(s) (delta: initial); fail tables: 3 (delta: initial); invalid records: 0 (delta: initial).", depthReport);
                Assert.Contains($"Non-empty: [{VinFailTable}:2, {BinaryFailTable}:1].", depthReport);
                Assert.Matches(new Regex($@"\. {countableTables} table\(s\) counted in \d+ms\.$"), depthReport);
            }
            finally
            {
                await connection.ExecuteAsync("DELETE FROM [gda].[Q_VinRecordsFail] WHERE [ThirdPartyId] = 'partition-test'; DELETE FROM [gda].[Q_BinaryRecordsFail] WHERE [ThirdPartyId] = 'partition-test';");
            }
        }

        /// <summary>
        /// Waits until the backend with the service's Application Name is waiting for a lock, and returns its pid. Fails if the
        /// report ends first, or after <see cref="BlockedBackendWaitTimeout"/>.
        /// </summary>
        static async Task<int> WaitForBlockedBackendAsync(NpgsqlConnection connection, string serviceConnectionString, Task report)
        {
            var applicationName = new NpgsqlConnectionStringBuilder(serviceConnectionString).ApplicationName;
            var deadline = DateTime.UtcNow + BlockedBackendWaitTimeout;
            while (DateTime.UtcNow < deadline)
            {
                Assert.False(report.IsCompleted, "The depth report ended before it reached the locked partition.");
                var pid = await connection.ExecuteScalarAsync<int?>(
                    "SELECT pid FROM pg_catalog.pg_stat_activity WHERE application_name = @ApplicationName AND wait_event_type = 'Lock';",
                    new { ApplicationName = applicationName });
                if (pid != null)
                {
                    return pid.Value;
                }
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
            Assert.Fail($"The depth report did not wait for the locked partition within {BlockedBackendWaitTimeout.TotalSeconds} seconds.");
            return 0;
        }
    }
}
