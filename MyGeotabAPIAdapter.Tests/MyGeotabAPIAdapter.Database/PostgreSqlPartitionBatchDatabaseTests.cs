using Dapper;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs spManagePartitions against a real PostgreSQL database and checks how it splits the partitions it creates into
    /// batches: one call creates at most MaxPartitionsToCreate partitions, in whole periods, oldest first, and returns
    /// TRUE while more remain; a row waiting in a DEFAULT partition moves only with its own period's batch.
    /// <para>
    /// Opt-in: the scratch adapter database (version 5.3.0.0 or later, any partition interval) that
    /// MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING names; without one, a test is skipped. The login must own the
    /// adapter's tables, or be a superuser. Each test runs inside one transaction that is always rolled back, so it leaves
    /// the database as it was: it first creates any partitions still missing up to today's horizon, then detaches and
    /// drops the newest periods' partitions (each must be empty), and calls the function to create them again. Because
    /// every call runs in that one transaction, these tests check which partitions each call creates, not the locks it
    /// takes: PostgreSQL keeps a transaction's locks until it ends (see <see cref="PostgreSqlPartitionLockDatabaseTests"/>
    /// for the lock counts, measured one call per transaction).
    /// </para>
    /// </summary>
    [Collection(nameof(PostgreSqlPartitionLockDatabaseTestCollection))]
    public class PostgreSqlPartitionBatchDatabaseTests
    {
        const int CommandTimeoutSeconds = 300;
        const string ManagePartitionsSql = @"SELECT public.""spManagePartitions""(@MinDateTimeUTC::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer);";

        // Every dated partition of the partitioned tables in public: its table, the start of its period, and its bounds.
        const string DatedPartitionsSql = @"
SELECT parent.relname AS ""TableName"",
       substring(pg_catalog.pg_get_expr(k.relpartbound, k.oid) FROM 'FROM \(''([^'']+)''\)')::timestamp AS ""PeriodStart"",
       k.relname AS ""PartitionName"",
       pg_catalog.pg_get_expr(k.relpartbound, k.oid) AS ""Bounds""
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'public' AND pg_catalog.pg_get_expr(k.relpartbound, k.oid) <> 'DEFAULT';";

        sealed record PartitionInfo(DateTime InitialMinDateTimeUTC, string InitialPartitionInterval);

        sealed record DatedPartition(string TableName, DateTime PeriodStart, string PartitionName, string Bounds);

        sealed class Scratch : IAsyncDisposable
        {
            public NpgsqlConnection Connection { get; private init; }
            public NpgsqlTransaction Transaction { get; private init; }
            public PartitionInfo PartitionInfo { get; private init; }

            public static async Task<Scratch> OpenAsync()
            {
                var connection = new NpgsqlConnection(UnitOfWorkPartialCommitDatabaseTests.ConnectionStringOrSkip("PostgreSQL"));
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                var partitionInfo = await connection.QuerySingleAsync<PartitionInfo>(
                    @"SELECT ""InitialMinDateTimeUTC"", ""InitialPartitionInterval"" FROM public.""DBPartitionInfo2"" ORDER BY id LIMIT 1;", transaction: transaction);
                return new Scratch { Connection = connection, Transaction = transaction, PartitionInfo = partitionInfo };
            }

            public async Task<bool> CallAsync(int? maxPartitionsToCreate, DateTime? minDateTimeUtc = null)
            {
                return await Connection.ExecuteScalarAsync<bool>(ManagePartitionsSql,
                    new { MinDateTimeUTC = minDateTimeUtc ?? PartitionInfo.InitialMinDateTimeUTC, PartitionInterval = PartitionInfo.InitialPartitionInterval, MaxPartitionsToCreate = maxPartitionsToCreate },
                    Transaction, CommandTimeoutSeconds);
            }

            /// <summary>
            /// Creates every partition still missing up to the function's horizon, so that what a test removes is all
            /// that is missing, whenever the database was set up.
            /// </summary>
            public async Task BringUpToDateAsync()
            {
                for (var call = 0; call < 100; call++)
                {
                    if (await CallAsync(100000) == false)
                    {
                        return;
                    }
                }
                throw new InvalidOperationException("spManagePartitions still reported partitions remaining after 100 calls.");
            }

            public async Task RemoveNewestPeriodsAsync(int periods)
            {
                await PostgreSqlPartitionLockDatabaseTests.SkipIfTooManyPartitionsToRemoveAsync(Connection, Transaction);
                await Connection.ExecuteAsync(PostgreSqlPartitionLockDatabaseTests.DropNewestPeriodsSql(periods), transaction: Transaction, commandTimeout: CommandTimeoutSeconds);
            }

            public async Task<List<DatedPartition>> DatedPartitionsAsync()
            {
                return (await Connection.QueryAsync<DatedPartition>(DatedPartitionsSql, transaction: Transaction)).ToList();
            }

            public async ValueTask DisposeAsync()
            {
                await Transaction.RollbackAsync();
                await Transaction.DisposeAsync();
                await Connection.DisposeAsync();
            }
        }

        static HashSet<string> Keys(IEnumerable<DatedPartition> partitions) => partitions.Select(partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToHashSet();

        /// <summary>
        /// Three periods missing and a cap of exactly one period's partitions: three calls, TRUE, TRUE, FALSE, each creating
        /// the oldest period still missing, in every table; a fourth call creates nothing and returns FALSE; and the
        /// partitions in the end are those there were before, with the same names and bounds.
        /// </summary>
        [Fact]
        public async Task Calls_CreateTheMissingPeriodsOldestFirst_OneBatchEach_UntilNoneRemain()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.BringUpToDateAsync();
            var before = await scratch.DatedPartitionsAsync();

            await scratch.RemoveNewestPeriodsAsync(3);
            var afterRemoval = await scratch.DatedPartitionsAsync();
            var removed = before.ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            var removedPeriods = removed.Select(partition => partition.PeriodStart).Distinct().OrderBy(start => start).ToList();
            var tables = removed.Select(partition => partition.TableName).Distinct().Count();
            Assert.Equal(3, removedPeriods.Count);
            Assert.True(tables > 1, "Expected the database to have more than one partitioned table.");
            Assert.All(removedPeriods, period => Assert.Equal(tables, removed.Count(partition => partition.PeriodStart == period)));

            var results = new List<bool>();
            for (var call = 0; call < 3; call++)
            {
                results.Add(await scratch.CallAsync(tables));
                var now = await scratch.DatedPartitionsAsync();
                var created = now.ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
                // After call n, exactly the n oldest removed periods exist again, in every table.
                Assert.Equal(removedPeriods.Take(call + 1).ToHashSet(), created.Select(partition => partition.PeriodStart).ToHashSet());
                Assert.Equal((call + 1) * tables, created.Count);
            }
            Assert.Equal(new[] { true, true, false }, results);

            Assert.False(await scratch.CallAsync(tables));
            Assert.Equal(Keys(before), Keys(await scratch.DatedPartitionsAsync()));
        }

        /// <summary>
        /// A cap below the number of tables still creates one whole period: a batch never splits a period between calls.
        /// </summary>
        [Fact]
        public async Task ACapBelowThePartitionsOfOnePeriod_StillCreatesThatWholePeriod()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.BringUpToDateAsync();
            var before = await scratch.DatedPartitionsAsync();
            await scratch.RemoveNewestPeriodsAsync(2);
            var afterRemoval = await scratch.DatedPartitionsAsync();
            var removed = before.ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            var oldestRemovedPeriod = removed.Min(partition => partition.PeriodStart);

            Assert.True(await scratch.CallAsync(1));

            var created = (await scratch.DatedPartitionsAsync()).ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            Assert.Equal(Keys(removed.Where(partition => partition.PeriodStart == oldestRemovedPeriod)), Keys(created));
        }

        /// <summary>
        /// A cap of exactly two periods' partitions, with three periods missing: the first call creates two whole periods
        /// and returns TRUE, the second creates the last and returns FALSE - a batch fills the cap exactly, rather than
        /// stopping one period short of it.
        /// </summary>
        [Fact]
        public async Task ABatchFillsTheCapExactly()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.BringUpToDateAsync();
            var before = await scratch.DatedPartitionsAsync();
            await scratch.RemoveNewestPeriodsAsync(3);
            var afterRemoval = await scratch.DatedPartitionsAsync();
            var removed = before.ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            var removedPeriods = removed.Select(partition => partition.PeriodStart).Distinct().OrderBy(start => start).ToList();
            var tables = removed.Select(partition => partition.TableName).Distinct().Count();
            Assert.Equal(3, removedPeriods.Count);

            Assert.True(await scratch.CallAsync(2 * tables));
            var created = (await scratch.DatedPartitionsAsync()).ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            Assert.Equal(removedPeriods.Take(2).ToHashSet(), created.Select(partition => partition.PeriodStart).ToHashSet());
            Assert.Equal(2 * tables, created.Count);

            Assert.False(await scratch.CallAsync(2 * tables));
            Assert.Equal(Keys(before), Keys(await scratch.DatedPartitionsAsync()));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(null)]
        public async Task ACapBelowOne_IsRefused(int? maxPartitionsToCreate)
        {
            await using var scratch = await Scratch.OpenAsync();

            var refusal = await Assert.ThrowsAsync<PostgresException>(() => scratch.CallAsync(maxPartitionsToCreate));

            Assert.Contains("MaxPartitionsToCreate must be 1 or more", refusal.MessageText);
        }

        /// <summary>
        /// A DVIR log with a defect and a remark - a chain of foreign keys across three partitioned tables - dated in each
        /// of two missing periods, so that each chain waits in the DEFAULT partitions. The call whose batch holds the first
        /// period moves the first chain into that period's partitions and leaves the second chain where it is, untouched
        /// (same physical row position); the call whose batch holds the second period moves it.
        /// </summary>
        [Fact]
        public async Task RowsInDefault_MoveWithTheirOwnPeriodsBatchOnly()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.BringUpToDateAsync();
            var before = await scratch.DatedPartitionsAsync();
            await scratch.RemoveNewestPeriodsAsync(3);
            var afterRemoval = await scratch.DatedPartitionsAsync();
            var removed = before.ExceptBy(Keys(afterRemoval), partition => $"{partition.TableName}|{partition.PartitionName}|{partition.Bounds}").ToList();
            var removedPeriods = removed.Select(partition => partition.PeriodStart).Distinct().OrderBy(start => start).ToList();
            var tables = removed.Select(partition => partition.TableName).Distinct().Count();
            var firstChain = await InsertDvirChainAsync(scratch, removedPeriods[0].AddHours(1), 1);
            var lastChain = await InsertDvirChainAsync(scratch, removedPeriods[2].AddHours(1), 2);
            Assert.All(await HomesAsync(scratch, firstChain), home => Assert.EndsWith("_default", home.Partition));
            var lastChainInDefault = await HomesAsync(scratch, lastChain);
            Assert.All(lastChainInDefault, home => Assert.EndsWith("_default", home.Partition));

            Assert.True(await scratch.CallAsync(tables));

            Assert.All(await HomesAsync(scratch, firstChain), home => Assert.Equal(PartitionOf(removed, home.TableName, removedPeriods[0]), home.Partition));
            Assert.Equal(lastChainInDefault, await HomesAsync(scratch, lastChain));

            Assert.True(await scratch.CallAsync(tables));
            Assert.False(await scratch.CallAsync(tables));

            Assert.All(await HomesAsync(scratch, lastChain), home => Assert.Equal(PartitionOf(removed, home.TableName, removedPeriods[2]), home.Partition));
            Assert.Equal(1, await scratch.Connection.ExecuteScalarAsync<long>(@"
SELECT count(*)
FROM public.""DVIRLogs2"" l
JOIN public.""DVIRDefects2"" d ON d.""DVIRLogDateTime"" = l.""DateTime"" AND d.""DVIRLogId"" = l.""id""
JOIN public.""DVIRDefectRemarks2"" r ON r.""DVIRLogDateTime"" = d.""DVIRLogDateTime"" AND r.""DVIRDefectId"" = d.""id""
WHERE l.""id"" = @LogId;", new { LogId = lastChain.LogId }, scratch.Transaction));
        }

        /// <summary>
        /// Two new partitioned tables, the second with a foreign key to the first, set up in one call and, from the same
        /// start, in many calls of one period each: the foreign keys PostgreSQL creates for the referenced table's
        /// partitions get the same names either way. PostgreSQL numbers them in the order the referenced partitions are
        /// created, and the function used to create a table's DEFAULT partition after that call's dated partitions, so a
        /// table set up over several calls numbered them differently - and a new database built from the cumulative script
        /// differed from one built through the upgrade scripts. The tables start at the first day of this month, which
        /// keeps the test's lock table entries small on any partition interval, and are rolled back with the transaction.
        /// </summary>
        [Fact]
        public async Task ANewTableSetUpOverSeveralCalls_GetsTheSameForeignKeyNames_AsInOneCall()
        {
            const string ForeignKeysSql = @"
SELECT con.conname || '|' || con.conrelid::regclass::text || '|' || con.confrelid::regclass::text
FROM pg_catalog.pg_constraint con
WHERE con.contype = 'f' AND con.conrelid::regclass::text LIKE '%PartitionOrderTest%'
ORDER BY 1;";
            await using var scratch = await Scratch.OpenAsync();
            await scratch.BringUpToDateAsync();
            await scratch.Connection.ExecuteAsync(@"
CREATE TABLE public.""PartitionOrderTestParent"" (""id"" bigint NOT NULL, ""DateTime"" timestamp without time zone NOT NULL, PRIMARY KEY (""id"", ""DateTime"")) PARTITION BY RANGE (""DateTime"");
CREATE TABLE public.""PartitionOrderTestChild"" (""id"" bigint NOT NULL, ""ParentId"" bigint NOT NULL, ""DateTime"" timestamp without time zone NOT NULL, PRIMARY KEY (""id"", ""DateTime""),
    FOREIGN KEY (""ParentId"", ""DateTime"") REFERENCES public.""PartitionOrderTestParent"" (""id"", ""DateTime"")) PARTITION BY RANGE (""DateTime"");", transaction: scratch.Transaction);
            var today = DateTime.UtcNow;
            var start = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);

            await scratch.Transaction.SaveAsync("one_call", TestContext.Current.CancellationToken);
            Assert.False(await scratch.CallAsync(100000, start));
            var inOneCall = (await scratch.Connection.QueryAsync<string>(ForeignKeysSql, transaction: scratch.Transaction)).ToList();
            await scratch.Transaction.RollbackAsync("one_call", TestContext.Current.CancellationToken);

            var calls = 1;
            while (await scratch.CallAsync(1, start))
            {
                calls++;
                Assert.True(calls < 1000, "spManagePartitions still reported partitions remaining after 1000 calls.");
            }
            var inSeveralCalls = (await scratch.Connection.QueryAsync<string>(ForeignKeysSql, transaction: scratch.Transaction)).ToList();

            Assert.True(calls > 1, "Expected the new tables to need more than one call, one period each.");
            Assert.Contains(inOneCall, foreignKey => foreignKey.EndsWith("PartitionOrderTestParent_default\""));
            Assert.Equal(inOneCall, inSeveralCalls);
        }

        sealed record DvirChain(Guid LogId, Guid DefectId, Guid RemarkId);

        sealed record Home(string TableName, string Partition, string Position);

        static string PartitionOf(IEnumerable<DatedPartition> partitions, string tableName, DateTime periodStart)
        {
            return partitions.Single(partition => partition.TableName == tableName && partition.PeriodStart == periodStart).PartitionName;
        }

        static async Task<DvirChain> InsertDvirChainAsync(Scratch scratch, DateTime dateTime, int number)
        {
            var chain = new DvirChain(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await scratch.Connection.ExecuteAsync(@"
INSERT INTO public.""DVIRLogs2"" (""id"", ""GeotabId"", ""DateTime"", ""DeviceId"", ""RecordLastChangedUtc"")
VALUES (@LogId, @LogGeotabId, @DateTime, -1, @DateTime);
INSERT INTO public.""DVIRDefects2"" (""id"", ""GeotabId"", ""DVIRLogId"", ""DVIRLogDateTime"", ""RecordLastChangedUtc"")
VALUES (@DefectId, @DefectGeotabId, @LogId, @DateTime, @DateTime);
INSERT INTO public.""DVIRDefectRemarks2"" (""id"", ""GeotabId"", ""DVIRDefectId"", ""DVIRLogDateTime"", ""DateTime"", ""RecordLastChangedUtc"")
VALUES (@RemarkId, @RemarkGeotabId, @DefectId, @DateTime, @DateTime, @DateTime);",
                new
                {
                    chain.LogId,
                    chain.DefectId,
                    chain.RemarkId,
                    LogGeotabId = $"batchTestLog{number}",
                    DefectGeotabId = $"batchTestDefect{number}",
                    RemarkGeotabId = $"batchTestRemark{number}",
                    DateTime = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified)
                }, scratch.Transaction);
            return chain;
        }

        /// <summary>
        /// Where each row of a chain is: its table, the partition holding it, and its physical position there, which
        /// changes if the row is deleted and inserted again.
        /// </summary>
        static async Task<List<Home>> HomesAsync(Scratch scratch, DvirChain chain)
        {
            return (await scratch.Connection.QueryAsync<Home>(@"
SELECT 'DVIRLogs2' AS ""TableName"", c.relname AS ""Partition"", l.ctid::text AS ""Position""
FROM public.""DVIRLogs2"" l JOIN pg_catalog.pg_class c ON c.oid = l.tableoid WHERE l.""id"" = @LogId
UNION ALL
SELECT 'DVIRDefects2', c.relname, d.ctid::text
FROM public.""DVIRDefects2"" d JOIN pg_catalog.pg_class c ON c.oid = d.tableoid WHERE d.""id"" = @DefectId
UNION ALL
SELECT 'DVIRDefectRemarks2', c.relname, r.ctid::text
FROM public.""DVIRDefectRemarks2"" r JOIN pg_catalog.pg_class c ON c.oid = r.tableoid WHERE r.""id"" = @RemarkId
ORDER BY 1;", new { chain.LogId, chain.DefectId, chain.RemarkId }, scratch.Transaction)).ToList();
        }
    }
}
