using Dapper;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGManagePartitionsDatabaseTests;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Measures how many objects one call of each of the Geotab DIG Adapter's PostgreSQL partition functions locks in
    /// PostgreSQL's shared lock table, at the caps the DatabaseMaintenanceService passes. PostgreSQL holds every lock a
    /// transaction takes until it ends, and the lock table is shared by every database on the server and sized when the
    /// server starts: max_locks_per_transaction times the number of backend slots (7,808 entries with the default
    /// settings), one entry per locked object. A call that creates or drops many partitions in one transaction can fill it,
    /// and then fails with "out of shared memory" - as can any other session on the server while it holds them. Batching
    /// keeps each call under <see cref="MaxLockedObjectsPerCall"/>.
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING to a scratch database holding the current gda schema;
    /// without it, the test is skipped. The login must own the gda tables, or be a superuser. The test refuses a database
    /// the adapter has used, or whose partitioned tables hold any row. It commits: it removes every dated partition and the
    /// DigPartitionInfo row, then creates fifteen months of partitions, measuring the first call, in its own fresh
    /// transaction; then measures one retirement call in a fresh transaction that is rolled back; and finally puts back the
    /// partitions and the DigPartitionInfo row the database had. Each step commits after every
    /// <see cref="DropsPerCleanupTransaction"/> partitions, and no transaction comes near the ceilings of
    /// <see cref="DIGPartitionTestDatabase"/>. Don't point it at a database an adapter is writing to.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGPartitionLockDatabaseTests
    {
        /// <summary>
        /// The most objects one call may lock: creation at the default cap is about 930, and retirement about 950 plus up to
        /// thirteen DEFAULT partitions emptied.
        /// </summary>
        const int MaxLockedObjectsPerCall = 1100;

        // The objects this backend holds a lock on in the shared lock table: one entry per object, whatever the number of
        // lock modes held on it. A lock held through the fast path is not in that table.
        const string LockedObjectsSql = @"
SELECT count(DISTINCT concat_ws('|', locktype, database, relation, page, tuple, virtualxid, transactionid, classid, objid, objsubid))
FROM pg_catalog.pg_locks
WHERE pid = pg_catalog.pg_backend_pid() AND NOT fastpath;";

        // The dated partitions created in the current transaction.
        const string PartitionsCreatedSql = @"
SELECT count(*)
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'gda'
  AND k.xmin = pg_catalog.pg_current_xact_id()::xid
  AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT';";

        // The lock table's size, as PostgreSQL 13 to 17 compute it.
        const string LockTableCapacitySql = @"
SELECT current_setting('max_locks_per_transaction')::int
     * (current_setting('max_connections')::int + current_setting('autovacuum_max_workers')::int + 1
        + current_setting('max_worker_processes')::int + current_setting('max_wal_senders')::int
        + current_setting('max_prepared_transactions')::int);";

        const string ManageSql = @"SELECT gda.""spManageDigPartitions""(@MinDateTimeUtc::timestamp without time zone, 'monthly', 180);";
        const string RetireSql = @"SELECT ""Action"", ""MorePartitionsRemain"" FROM gda.""spRetireDigPartitions""(@OlderThan::timestamp without time zone, true, 100);";

        sealed record RetireRow(string Action, bool MorePartitionsRemain);

        /// <summary>
        /// Fifteen months missing: the first creation call creates the whole months that fit within 180 partitions and locks
        /// fewer than <see cref="MaxLockedObjectsPerCall"/> objects; with thirteen months retirable, the first retirement call
        /// retires 100 partitions and locks fewer than that too.
        /// </summary>
        [Fact]
        public async Task OneCallOfEitherFunctionAtTheServicesCap_LocksFewerThan1100Objects()
        {
            await using var connection = await OpenPostgreSqlAsync(ConnectionStringOrSkip("PostgreSQL"));
            await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
            var snapshot = await CaptureAsync(connection);
            try
            {
                await DropPartitionsCommittedAsync(connection, snapshot.DatedPartitions);
                await connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"";");
                var tables = (await PartitionedTablesAsync(connection)).Count;
                var minDateTimeUtc = MonthStart(-13);

                long creationObjects;
                long created;
                bool moreToCreate;
                await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
                {
                    var before = await connection.ExecuteScalarAsync<long>(LockedObjectsSql, transaction: transaction);
                    moreToCreate = await connection.ExecuteScalarAsync<bool>(ManageSql, new { MinDateTimeUtc = minDateTimeUtc }, transaction, CommandTimeoutSeconds);
                    // Read first, before any other query takes locks of its own.
                    creationObjects = await connection.ExecuteScalarAsync<long>(LockedObjectsSql, transaction: transaction) - before;
                    created = await connection.ExecuteScalarAsync<long>(PartitionsCreatedSql, transaction: transaction);
                    await transaction.CommitAsync(TestContext.Current.CancellationToken);
                }
                Assert.True(moreToCreate);
                Assert.Equal(180 / tables * tables, created);

                for (var call = 0; moreToCreate; call++)
                {
                    Assert.True(call < 10, "spManageDigPartitions still reported partitions remaining after 10 calls.");
                    moreToCreate = await connection.ExecuteScalarAsync<bool>(ManageSql, new { MinDateTimeUtc = minDateTimeUtc }, commandTimeout: CommandTimeoutSeconds);
                }

                long retirementObjects;
                RetireRow[] rows;
                await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
                {
                    var before = await connection.ExecuteScalarAsync<long>(LockedObjectsSql, transaction: transaction);
                    rows = (await connection.QueryAsync<RetireRow>(RetireSql, new { OlderThan = MonthStart(0) }, transaction, CommandTimeoutSeconds)).ToArray();
                    retirementObjects = await connection.ExecuteScalarAsync<long>(LockedObjectsSql, transaction: transaction) - before;
                    await transaction.RollbackAsync(TestContext.Current.CancellationToken);
                }
                Assert.Equal(100, rows.Count(row => row.Action == "RETIRED - detached and dropped"));
                Assert.All(rows, row => Assert.True(row.MorePartitionsRemain));

                var capacity = await connection.ExecuteScalarAsync<long>(LockTableCapacitySql);
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{tables} partitioned tables. One creation call creating {created} partitions locked {creationObjects} objects; one retirement call retiring 100 locked {retirementObjects}. This server's lock table: {capacity} entries.");

                Assert.True(creationObjects < MaxLockedObjectsPerCall, $"One creation call at the default cap locked {creationObjects} objects, not fewer than {MaxLockedObjectsPerCall}.");
                Assert.True(retirementObjects < MaxLockedObjectsPerCall, $"One retirement call at the default cap locked {retirementObjects} objects, not fewer than {MaxLockedObjectsPerCall}.");
            }
            finally
            {
                await RestoreAsync(connection, snapshot);
            }
        }
    }
}
