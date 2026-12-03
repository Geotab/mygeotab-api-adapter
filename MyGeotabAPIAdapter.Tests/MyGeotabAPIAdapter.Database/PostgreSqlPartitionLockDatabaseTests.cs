using Dapper;
using Npgsql;
using System;
using System.Data.Common;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the tests in <see cref="PostgreSqlPartitionLockDatabaseTests"/> one at a time, and no other tests alongside
    /// them: each removes and creates partitions of every partitioned table, which locks them all, and a partition another
    /// test expects may be missing meanwhile.
    /// </summary>
    [CollectionDefinition(nameof(PostgreSqlPartitionLockDatabaseTestCollection), DisableParallelization = true)]
    public class PostgreSqlPartitionLockDatabaseTestCollection
    {
    }

    /// <summary>
    /// Measures how many entries of PostgreSQL's shared lock table one call of spManagePartitions takes. PostgreSQL holds
    /// every lock a transaction takes until it ends, and the lock table is shared by every database on the server and
    /// sized when the server starts: max_locks_per_transaction times the number of backend slots (7,808 entries with
    /// the default settings). A call that creates many partitions in one transaction can fill it, and then fails with
    /// "out of shared memory" - as can any other session on the server while that transaction holds its entries.
    /// <para>
    /// Opt-in: the scratch adapter database (version 5.3.0.0 or later, any partition interval) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING names; without one, a test is skipped. The login must own the
    /// adapter's tables, or be a superuser. A measurement detaches and drops the newest periods' partitions of every
    /// partitioned table (each must be empty) and commits; calls the function once in a transaction that is rolled back,
    /// counting the entries it took; and then calls the function again, committed, to create the partitions it removed,
    /// leaving the database with the partitions it had. The measured call takes under a thousand lock table entries; the
    /// committed removal before it takes more, and a test is skipped on a database where it would take too many (see
    /// <see cref="MaxDatedPartitionsPerTable"/>). Don't point it at a database an adapter is writing to.
    /// </para>
    /// </summary>
    [Collection(nameof(PostgreSqlPartitionLockDatabaseTestCollection))]
    public class PostgreSqlPartitionLockDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;

        // The function with two arguments, so with its default cap of 180 partitions - the cap the adapter passes - and the
        // values recorded when the database was set up.
        const string ManagePartitionsSql = @"SELECT public.""spManagePartitions""(@MinDateTimeUTC::timestamp without time zone, @PartitionInterval::text);";

        // This backend's entries in the shared lock table. A lock held through the fast path is not one of them.
        const string SharedLockEntriesSql = "SELECT count(*) FROM pg_catalog.pg_locks WHERE pid = pg_catalog.pg_backend_pid() AND NOT fastpath;";

        // The dated partitions created in the current transaction, under the partitioned tables of public.
        const string PartitionsCreatedSql = @"
SELECT count(*)
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'public'
  AND k.xmin = pg_catalog.pg_current_xact_id()::xid
  AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT';";

        // The lock table's size, as PostgreSQL 13 to 17 compute it: max_locks_per_transaction x (max_connections +
        // autovacuum_max_workers + 1 + max_worker_processes + max_wal_senders + max_prepared_transactions).
        const string LockTableCapacitySql = @"
SELECT current_setting('max_locks_per_transaction')::int
     * (current_setting('max_connections')::int + current_setting('autovacuum_max_workers')::int + 1
        + current_setting('max_worker_processes')::int + current_setting('max_wal_senders')::int
        + current_setting('max_prepared_transactions')::int);";

        sealed record PartitionInfo(DateTime InitialMinDateTimeUTC, string InitialPartitionInterval);

        sealed record Measurement(long SharedLockEntries, long PartitionsCreated);

        /// <summary>
        /// Detaches and drops, in the current transaction, the newest <paramref name="periods"/> dated partitions of every
        /// partitioned table in public - referencing tables first, as spManagePartitions orders them, so that no foreign
        /// key refuses a detach. Refuses a partition that holds a row. A partition referenced by a foreign key can't be
        /// dropped while attached, hence DETACH then DROP.
        /// </summary>
        /// <summary>
        /// The most dated partitions a partitioned table may have for these tests to remove partitions; above it, a test that
        /// removes partitions is skipped. Removing a period's partitions takes entries in PostgreSQL's shared lock table for
        /// each partition removed, and for the partitions of the tables a foreign key links it to: measured on PostgreSQL 16,
        /// about 600 entries for the first period removed in a transaction and 430 for each more on a database with 6
        /// partitions a table, but about 1,800 and 760 with 62. Every database on the server shares that table (7,808
        /// entries with the default settings), so a test must not take a large share of it.
        /// </summary>
        internal const int MaxDatedPartitionsPerTable = 40;

        // The most dated partitions any partitioned table in public has.
        const string MostDatedPartitionsInATableSql = @"
SELECT COALESCE(max(partitions), 0)
FROM (SELECT i.inhparent, count(*) AS partitions
      FROM pg_catalog.pg_inherits i
      JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
      JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
      JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
      JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
      WHERE n.nspname = 'public' AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT'
      GROUP BY i.inhparent) counts;";

        /// <summary>
        /// Skips the test if a partitioned table has more than <see cref="MaxDatedPartitionsPerTable"/> dated partitions.
        /// Call it before removing partitions with <see cref="DropNewestPeriodsSql"/>.
        /// </summary>
        internal static async Task SkipIfTooManyPartitionsToRemoveAsync(DbConnection connection, DbTransaction transaction = null)
        {
            var mostInATable = await connection.ExecuteScalarAsync<long>(MostDatedPartitionsInATableSql, transaction: transaction);
            if (mostInATable > MaxDatedPartitionsPerTable)
            {
                Assert.Skip($"This test removes partitions, which takes PostgreSQL lock table entries in proportion to the partitions of the tables a foreign key links them to, and a partitioned table here has {mostInATable} dated partitions, more than {MaxDatedPartitionsPerTable}. Use a scratch database with fewer (monthly, or a recent minimum date), so that the test takes only a small share of the lock table every database on the server shares.");
            }
        }

        internal static string DropNewestPeriodsSql(int periods) => $@"
DO $$
DECLARE
    ordered TEXT[];
    t TEXT;
    part TEXT;
    row_count BIGINT;
BEGIN
    WITH RECURSIVE foreign_keys AS (
        SELECT DISTINCT con.confrelid AS referenced, con.conrelid AS referencing
        FROM pg_catalog.pg_constraint con
        WHERE con.contype = 'f' AND con.conrelid <> con.confrelid
          AND con.conrelid IN (SELECT partrelid FROM pg_catalog.pg_partitioned_table)
          AND con.confrelid IN (SELECT partrelid FROM pg_catalog.pg_partitioned_table)
    ), chains AS (
        SELECT pt.partrelid AS relid, 0 AS hops FROM pg_catalog.pg_partitioned_table pt
        UNION
        SELECT fk.referenced, c.hops + 1 FROM foreign_keys fk JOIN chains c ON c.relid = fk.referencing WHERE c.hops < 32
    )
    SELECT array_agg(pc.relname::TEXT ORDER BY t2.hops, pc.relname) INTO ordered
    FROM (SELECT relid, MAX(hops) AS hops FROM chains GROUP BY relid) t2
    JOIN pg_catalog.pg_class pc ON pc.oid = t2.relid
    JOIN pg_catalog.pg_namespace pn ON pn.oid = pc.relnamespace
    WHERE pn.nspname = 'public';

    FOREACH t IN ARRAY ordered LOOP
        FOR part IN
            SELECT k.relname
            FROM pg_catalog.pg_inherits i
            JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
            WHERE i.inhparent = ('public.' || quote_ident(t))::regclass
              AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT'
            ORDER BY substring(pg_catalog.pg_get_expr(k.relpartbound, k.oid) FROM 'FROM \(''([^'']+)''\)')::timestamp DESC
            LIMIT {periods}
        LOOP
            EXECUTE format('SELECT count(*) FROM public.%I', part) INTO row_count;
            IF row_count <> 0 THEN
                RAISE EXCEPTION 'Partition % holds % row(s): this test needs a scratch database whose newest partitions are empty.', part, row_count;
            END IF;
            EXECUTE format('ALTER TABLE public.%I DETACH PARTITION public.%I', t, part);
            EXECUTE format('DROP TABLE public.%I', part);
        END LOOP;
    END LOOP;
END $$;";

        static async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL"));
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        static async Task<PartitionInfo> GetPartitionInfoAsync(DbConnection connection)
        {
            return await connection.QuerySingleAsync<PartitionInfo>(
                @"SELECT ""InitialMinDateTimeUTC"", ""InitialPartitionInterval"" FROM public.""DBPartitionInfo2"" ORDER BY id LIMIT 1;");
        }

        static async Task<long> CountDatedPartitionsAsync(DbConnection connection)
        {
            return await connection.ExecuteScalarAsync<long>(@"
SELECT count(*)
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'public' AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT';");
        }

        /// <summary>
        /// Calls the function, each call committed on its own, until it reports that no partitions remain - or once, for a
        /// version that returns nothing.
        /// </summary>
        static async Task CreateMissingPartitionsAsync(DbConnection connection, PartitionInfo partitionInfo)
        {
            for (var call = 0; call < 100; call++)
            {
                var result = await connection.ExecuteScalarAsync<object>(ManagePartitionsSql,
                    new { MinDateTimeUTC = partitionInfo.InitialMinDateTimeUTC, PartitionInterval = partitionInfo.InitialPartitionInterval },
                    commandTimeout: CommandTimeoutSeconds);
                if (result is not true)
                {
                    return;
                }
            }
            throw new InvalidOperationException("spManagePartitions still reported partitions remaining after 100 calls.");
        }

        /// <summary>
        /// Removes the newest <paramref name="periodsRemoved"/> periods' partitions, committed; then, in a fresh transaction
        /// that is rolled back, calls the function once and returns the lock table entries the call added and the
        /// partitions it created; and finally creates the removed partitions again, committed. The removal is committed
        /// first because PostgreSQL keeps a transaction's locks until it ends: measured in the transaction that dropped them,
        /// the call would find the tables it touches already locked, and seem to take fewer entries than it does.
        /// </summary>
        static async Task<Measurement> MeasureOneCallAsync(NpgsqlConnection connection, PartitionInfo partitionInfo, int periodsRemoved)
        {
            var partitionsAtStart = await CountDatedPartitionsAsync(connection);
            try
            {
                if (periodsRemoved > 0)
                {
                    await connection.ExecuteAsync(DropNewestPeriodsSql(periodsRemoved), commandTimeout: CommandTimeoutSeconds);
                }

                await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                try
                {
                    var before = await connection.ExecuteScalarAsync<long>(SharedLockEntriesSql, transaction: transaction);
                    await connection.ExecuteAsync(ManagePartitionsSql,
                        new { MinDateTimeUTC = partitionInfo.InitialMinDateTimeUTC, PartitionInterval = partitionInfo.InitialPartitionInterval },
                        transaction, CommandTimeoutSeconds);
                    // Read first, before any other query takes locks of its own.
                    var after = await connection.ExecuteScalarAsync<long>(SharedLockEntriesSql, transaction: transaction);
                    var created = await connection.ExecuteScalarAsync<long>(PartitionsCreatedSql, transaction: transaction);
                    return new Measurement(after - before, created);
                }
                finally
                {
                    await transaction.RollbackAsync(TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                await CreateMissingPartitionsAsync(connection, partitionInfo);
                Assert.Equal(partitionsAtStart, await CountDatedPartitionsAsync(connection));
            }
        }

        /// <summary>
        /// One call of the function takes a fixed number of lock table entries - the DEFAULT partitions it scans - plus
        /// about nine for every partition it creates: the partition, its indexes and its TOAST table and index, each
        /// locked until the transaction ends. With the default settings, a call creating all of a daily database's
        /// partitions from the 1st of a month to the end of the next month, as setting the database up does, would need
        /// more entries than the whole server has.
        /// </summary>
        [Fact]
        public async Task OneCall_TakesAFixedNumberOfLockTableEntries_PlusAboutNinePerPartitionItCreates()
        {
            await using var connection = await OpenAsync();
            await SkipIfTooManyPartitionsToRemoveAsync(connection);
            var partitionInfo = await GetPartitionInfoAsync(connection);

            var none = await MeasureOneCallAsync(connection, partitionInfo, 0);
            var onePeriod = await MeasureOneCallAsync(connection, partitionInfo, 1);
            var twoPeriods = await MeasureOneCallAsync(connection, partitionInfo, 2);

            var tables = onePeriod.PartitionsCreated;
            Assert.Equal(0, none.PartitionsCreated);
            Assert.True(tables > 0, "The call created no partition after one period's partitions were removed.");
            Assert.Equal(2 * tables, twoPeriods.PartitionsCreated);

            // The model: a call creating nothing takes the fixed entries (the DEFAULT partitions it scans); a call creating
            // in a table also locks that table and its partitioned indexes (the per-table entries); and each partition it
            // creates adds its own (the per-partition entries).
            var fixedEntries = none.SharedLockEntries;
            var entriesPerPartition = (double)(twoPeriods.SharedLockEntries - onePeriod.SharedLockEntries) / (twoPeriods.PartitionsCreated - onePeriod.PartitionsCreated);
            var entriesPerTable = (onePeriod.SharedLockEntries - fixedEntries - entriesPerPartition * tables) / tables;
            var capacity = await connection.ExecuteScalarAsync<long>(LockTableCapacitySql);
            // Setting a daily database up on the 1st of a 31-day month creates 62 days of partitions plus one DEFAULT
            // partition per table - all in one call before batching.
            var dailySetupFromTheFirst = fixedEntries + entriesPerTable * tables + entriesPerPartition * tables * (62 + 1);
            var daysThatFit = (int)Math.Floor((7808 - fixedEntries - entriesPerTable * tables) / (entriesPerPartition * tables) - 1);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"{tables} partitioned tables; fixed {fixedEntries} entries; {entriesPerTable:0.00} per table created in; {entriesPerPartition:0.00} per partition created " +
                $"(none: {none.SharedLockEntries}, one period: {onePeriod.SharedLockEntries}, two: {twoPeriods.SharedLockEntries}). This server's lock table: {capacity} entries. " +
                $"A daily setup from the 1st of a month in one call: about {dailySetupFromTheFirst:0} entries; with the default 7,808, " +
                $"one call fits at most {daysThatFit} days.");

            Assert.InRange(fixedEntries, 1, 400);
            Assert.InRange(entriesPerTable, 0.0, 20.0);
            Assert.InRange(entriesPerPartition, 5.0, 15.0);
            Assert.True(dailySetupFromTheFirst > 7808, $"Expected a daily setup from the 1st of a month in one call to need more than the default 7,808 entries; the model gives {dailySetupFromTheFirst:0}.");
        }
    }
}
