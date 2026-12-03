using Dapper;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's PostgreSQL partition function, gda."spManageDigPartitions", against a real database and
    /// checks how it splits the partitions it creates into batches - one call creates at most MaxPartitionsToCreate
    /// partitions, in whole periods, oldest first, and returns TRUE while more remain; a row waiting in a DEFAULT partition
    /// moves only with its own period's batch - and that the batches change none of what it did before: the series resumes
    /// above the newest period, a table behind the others is backfilled from the pinned start, and its refusals stand.
    /// <para>
    /// The tests named F5_ call the function with two arguments and branch on its result type, so that they also run
    /// against the function as version 5.2.0.0 defined it (returning void, one call creating everything), where they must
    /// pass too: their partition counts are small enough for one transaction.
    /// </para>
    /// <para>
    /// Opt-in: set GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING to the connection string of a scratch database holding
    /// the current gda schema; without it, a test is skipped. The login must own the gda tables, or be a superuser. A test
    /// refuses a database the adapter has used, or whose partitioned tables hold any row. Each test runs inside one
    /// transaction that is always rolled back, so it leaves the database as it was: it first removes, in that transaction,
    /// every dated partition and the DigPartitionInfo row, then works from that empty state on the monthly interval, where
    /// every test stays within the transaction ceilings of <see cref="DIGPartitionTestDatabase"/>. Because every call runs in
    /// that one transaction, these tests check which partitions each call creates, not the locks it takes (see
    /// <see cref="DIGPartitionLockDatabaseTests"/>, measured one call per transaction).
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGManagePartitionsDatabaseTests
    {
        const string ThreeArgumentCallSql = @"SELECT gda.""spManageDigPartitions""(@MinDateTimeUtc::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer);";
        const string TwoArgumentCallSql = @"SELECT gda.""spManageDigPartitions""(@MinDateTimeUtc::timestamp without time zone, @PartitionInterval::text);";

        /// <summary>
        /// The first day of the UTC month <paramref name="monthsFromNow"/> months from this one, as the function's
        /// arguments and partition bounds carry it.
        /// </summary>
        internal static DateTime MonthStart(int monthsFromNow)
        {
            var now = DateTime.UtcNow;
            return new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(monthsFromNow);
        }

        /// <summary>
        /// A test's connection and its one transaction, rolled back when disposed.
        /// </summary>
        internal sealed class Scratch : IAsyncDisposable
        {
            public NpgsqlConnection Connection { get; private init; }
            public NpgsqlTransaction Transaction { get; private init; }
            public TransactionBudget Budget { get; } = new();
            public List<string> Tables { get; private set; }
            int savepoints;

            public static async Task<Scratch> OpenAsync()
            {
                var connection = await OpenPostgreSqlAsync(ConnectionStringOrSkip("PostgreSQL"));
                await RefuseUsedDatabaseAsync(connection, "PostgreSQL");
                var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                var scratch = new Scratch { Connection = connection, Transaction = transaction };
                scratch.Tables = await PartitionedTablesAsync(connection, transaction);
                Assert.True(scratch.Tables.Count > 1, "Expected the database to have more than one partitioned gda table.");
                return scratch;
            }

            /// <summary>
            /// Removes, in this transaction, every dated partition and the DigPartitionInfo row, so that the test starts
            /// from a database whose partition management has never run.
            /// </summary>
            public async Task ResetAsync()
            {
                var dated = await DatedPartitionsAsync(Connection, Transaction);
                Budget.Reserve(0, dated.Count, "Removing the database's dated partitions");
                await DropPartitionsAsync(Connection, Transaction, dated);
                await Connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"";", transaction: Transaction);
            }

            /// <summary>
            /// Whether the function is the batched one, returning boolean, rather than version 5.2.0.0's, returning void.
            /// </summary>
            public async Task<bool> IsBatchedAsync()
            {
                return await Connection.ExecuteScalarAsync<bool>(
                    @"SELECT to_regprocedure('gda.""spManageDigPartitions""(timestamp without time zone, text, integer)') IS NOT NULL;", transaction: Transaction);
            }

            public async Task<bool> CallAsync(DateTime minDateTimeUtc, string partitionInterval, int? maxPartitionsToCreate)
            {
                return await Connection.ExecuteScalarAsync<bool>(ThreeArgumentCallSql,
                    new { MinDateTimeUtc = minDateTimeUtc, PartitionInterval = partitionInterval, MaxPartitionsToCreate = maxPartitionsToCreate },
                    Transaction, CommandTimeoutSeconds);
            }

            /// <summary>
            /// Calls the function with two arguments and returns what it returned: a boolean, or null from a void function.
            /// </summary>
            public async Task<object> CallWithTwoArgumentsAsync(DateTime minDateTimeUtc, string partitionInterval)
            {
                var result = await Connection.ExecuteScalarAsync<object>(TwoArgumentCallSql,
                    new { MinDateTimeUtc = minDateTimeUtc, PartitionInterval = partitionInterval }, Transaction, CommandTimeoutSeconds);
                return result is DBNull ? null : result;
            }

            /// <summary>
            /// Calls the function with two arguments until it reports that none remain, or once if it returns nothing.
            /// </summary>
            public async Task CallWithTwoArgumentsUntilNoneRemainAsync(DateTime minDateTimeUtc, string partitionInterval)
            {
                for (var call = 0; call < 50; call++)
                {
                    if (await CallWithTwoArgumentsAsync(minDateTimeUtc, partitionInterval) is not true)
                    {
                        return;
                    }
                }
                throw new InvalidOperationException("spManageDigPartitions still reported partitions remaining after 50 calls.");
            }

            /// <summary>
            /// Runs <paramref name="call"/>, which must fail, under a savepoint, and rolls back to the savepoint, so that the
            /// transaction can carry on. Returns the refusal.
            /// </summary>
            public async Task<PostgresException> RefusalOfAsync(Func<Task> call)
            {
                var savepoint = $"refusal_{++savepoints}";
                await Transaction.SaveAsync(savepoint, TestContext.Current.CancellationToken);
                var refusal = await Assert.ThrowsAsync<PostgresException>(call);
                await Transaction.RollbackAsync(savepoint, TestContext.Current.CancellationToken);
                return refusal;
            }

            public Task<List<Partition>> DatedAsync() => DatedPartitionsAsync(Connection, Transaction);

            public async ValueTask DisposeAsync()
            {
                await Transaction.RollbackAsync();
                await Transaction.DisposeAsync();
                await Connection.DisposeAsync();
            }
        }

        static HashSet<string> Keys(IEnumerable<Partition> partitions) => partitions.Select(partition => partition.Key).ToHashSet();

        static List<Partition> CreatedSince(IEnumerable<Partition> now, IEnumerable<Partition> before)
        {
            var keys = Keys(before);
            return now.Where(partition => keys.Contains(partition.Key) == false).ToList();
        }

        /// <summary>
        /// Five periods missing (from three months back to next month) and a cap of exactly one period's partitions: five
        /// calls, TRUE four times and then FALSE, each creating the oldest period still missing, in every table; a sixth call
        /// creates nothing and returns FALSE.
        /// </summary>
        [Fact]
        public async Task Calls_CreateTheMissingPeriodsOldestFirst_OneWholePeriodEach_UntilNoneRemain()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var tables = scratch.Tables.Count;
            var periods = Enumerable.Range(-3, 5).Select(MonthStart).ToList();
            scratch.Budget.Reserve(periods.Count * tables, 0, "Creating five months of partitions");

            var results = new List<bool>();
            for (var call = 0; call < periods.Count; call++)
            {
                results.Add(await scratch.CallAsync(periods[0], "monthly", tables));
                var created = await scratch.DatedAsync();
                Assert.Equal(periods.Take(call + 1).ToHashSet(), created.Select(partition => partition.PeriodStart.Value).ToHashSet());
                Assert.Equal((call + 1) * tables, created.Count);
            }
            Assert.Equal(new[] { true, true, true, true, false }, results);

            var before = await scratch.DatedAsync();
            Assert.False(await scratch.CallAsync(periods[0], "monthly", tables));
            Assert.Equal(Keys(before), Keys(await scratch.DatedAsync()));
        }

        /// <summary>
        /// A cap below the number of tables still creates one whole period: a batch never splits a period between calls.
        /// </summary>
        [Fact]
        public async Task ACapBelowThePartitionsOfOnePeriod_StillCreatesThatWholePeriod()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            scratch.Budget.Reserve(3 * scratch.Tables.Count, 0, "Creating three months of partitions");

            Assert.True(await scratch.CallAsync(MonthStart(-1), "monthly", 1));

            var created = await scratch.DatedAsync();
            Assert.Equal(scratch.Tables, created.Select(partition => partition.TableName).OrderBy(name => name, StringComparer.Ordinal).ToList());
            Assert.All(created, partition => Assert.Equal(MonthStart(-1), partition.PeriodStart));
        }

        /// <summary>
        /// A cap of exactly two periods' partitions, with three periods missing: the first call creates two whole periods and
        /// returns TRUE, the second creates the last and returns FALSE - a batch fills the cap exactly, rather than stopping
        /// one period short of it.
        /// </summary>
        [Fact]
        public async Task ABatchFillsTheCapExactly()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var tables = scratch.Tables.Count;
            scratch.Budget.Reserve(3 * tables, 0, "Creating three months of partitions");

            Assert.True(await scratch.CallAsync(MonthStart(-1), "monthly", 2 * tables));
            var created = await scratch.DatedAsync();
            Assert.Equal(new[] { MonthStart(-1), MonthStart(0) }.ToHashSet(), created.Select(partition => partition.PeriodStart.Value).ToHashSet());
            Assert.Equal(2 * tables, created.Count);

            Assert.False(await scratch.CallAsync(MonthStart(-1), "monthly", 2 * tables));
            Assert.Equal(3 * tables, (await scratch.DatedAsync()).Count);
        }

        /// <summary>
        /// A cap below one is refused. (What a refused call would have created or pinned is rolled back with it, by the
        /// error itself, so only the refusal can be observed here.)
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(null)]
        public async Task ACapBelowOne_IsRefused(int? maxPartitionsToCreate)
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();

            var refusal = await scratch.RefusalOfAsync(() => scratch.CallAsync(MonthStart(0), "monthly", maxPartitionsToCreate));

            Assert.Contains("MaxPartitionsToCreate must be 1 or more", refusal.MessageText);
        }

        /// <summary>
        /// A failure record dated in each of two missing periods, so that each waits in the DEFAULT partition. The call whose
        /// batch holds the first period moves the first record into that period's partition and leaves the second where it
        /// is, untouched (same physical row position), through every call until the one whose batch holds its period, which
        /// moves it.
        /// </summary>
        [Fact]
        public async Task RowsInDefault_MoveWithTheirOwnPeriodsBatchOnly()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            await SkipIfTooManyPartitionsToReadThroughAParentAsync(scratch.Connection, scratch.Transaction);
            var tables = scratch.Tables.Count;
            scratch.Budget.Reserve(4 * tables, 0, "Creating four months of partitions");
            var connection = scratch.Connection;
            var transaction = scratch.Transaction;

            var first = await InsertFailRecordAsync(connection, transaction, VinFailTable, MonthStart(-2).AddHours(1));
            var later = await InsertFailRecordAsync(connection, transaction, VinFailTable, MonthStart(0).AddHours(1));
            Assert.Equal($"{VinFailTable}_default", await HomeOfAsync(connection, transaction, VinFailTable, first));
            async Task<string> PositionOfLaterAsync() => await connection.ExecuteScalarAsync<string>(
                $@"SELECT tableoid::regclass::text || ctid::text FROM gda.""{VinFailTable}"" WHERE ""id"" = @Id;", new { Id = later }, transaction);
            var laterInDefault = await PositionOfLaterAsync();
            Assert.StartsWith($"gda.\"{VinFailTable}_default\"", laterInDefault);

            Assert.True(await scratch.CallAsync(MonthStart(-2), "monthly", tables));
            Assert.Equal($"{VinFailTable}_{MonthStart(-2):yyyyMM}", await HomeOfAsync(connection, transaction, VinFailTable, first));
            Assert.Equal(laterInDefault, await PositionOfLaterAsync());

            Assert.True(await scratch.CallAsync(MonthStart(-2), "monthly", tables));
            Assert.Equal(laterInDefault, await PositionOfLaterAsync());

            Assert.True(await scratch.CallAsync(MonthStart(-2), "monthly", tables));
            Assert.Equal($"{VinFailTable}_{MonthStart(0):yyyyMM}", await HomeOfAsync(connection, transaction, VinFailTable, later));

            Assert.False(await scratch.CallAsync(MonthStart(-2), "monthly", tables));
            Assert.Equal($"{VinFailTable}_{MonthStart(-2):yyyyMM}", await HomeOfAsync(connection, transaction, VinFailTable, first));
            Assert.Equal(2, await connection.ExecuteScalarAsync<long>($@"SELECT count(*) FROM gda.""{VinFailTable}"";", transaction: transaction));
        }

        /// <summary>
        /// A call with nothing to create returns FALSE and creates nothing.
        /// </summary>
        [Fact]
        public async Task ACallWithNothingToCreate_ReturnsFalse_AndCreatesNothing()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            scratch.Budget.Reserve(2 * scratch.Tables.Count, 0, "Creating two months of partitions");
            Assert.False(await scratch.CallAsync(MonthStart(0), "monthly", 180));
            var before = await scratch.DatedAsync();
            Assert.Equal(2 * scratch.Tables.Count, before.Count);

            Assert.False(await scratch.CallAsync(MonthStart(0), "monthly", 180));

            Assert.Equal(Keys(before), Keys(await scratch.DatedAsync()));
        }

        /// <summary>
        /// A call giving two arguments means the batched function with its default cap of 180: with fifteen months missing,
        /// the first call creates the thirteen whole months that fit within 180 partitions and returns TRUE, and the second
        /// creates the rest and returns FALSE. Both return a boolean.
        /// </summary>
        [Fact]
        public async Task ATwoArgumentCall_UsesTheDefaultCap_AndReturnsABoolean()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var tables = scratch.Tables.Count;
            scratch.Budget.Reserve(15 * tables, 0, "Creating fifteen months of partitions");
            var periodsInTheFirstBatch = 180 / tables;

            Assert.True(Assert.IsType<bool>(await scratch.CallWithTwoArgumentsAsync(MonthStart(-13), "monthly")));
            var created = await scratch.DatedAsync();
            Assert.Equal(Enumerable.Range(-13, periodsInTheFirstBatch).Select(MonthStart).ToHashSet(), created.Select(partition => partition.PeriodStart.Value).ToHashSet());
            Assert.Equal(periodsInTheFirstBatch * tables, created.Count);

            Assert.False(Assert.IsType<bool>(await scratch.CallWithTwoArgumentsAsync(MonthStart(-13), "monthly")));
            Assert.Equal(15 * tables, (await scratch.DatedAsync()).Count);
        }

        /// <summary>
        /// The oldest period's partitions dropped - as retirement drops them - are not created again: the series resumes
        /// above the newest period.
        /// </summary>
        [Fact]
        public async Task F5_TheOldestPeriodsPartitionsDropped_AreNotCreatedAgain()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var tables = scratch.Tables.Count;
            scratch.Budget.Reserve(5 * tables, tables, "Creating five months of partitions and dropping the oldest");
            await scratch.CallWithTwoArgumentsUntilNoneRemainAsync(MonthStart(-3), "monthly");
            var oldest = (await scratch.DatedAsync()).Where(partition => partition.PeriodStart == MonthStart(-3)).ToList();
            Assert.Equal(tables, oldest.Count);
            await DropPartitionsAsync(scratch.Connection, scratch.Transaction, oldest);
            var afterDrop = await scratch.DatedAsync();

            await scratch.CallWithTwoArgumentsUntilNoneRemainAsync(MonthStart(-3), "monthly");

            Assert.Equal(Keys(afterDrop), Keys(await scratch.DatedAsync()));
        }

        /// <summary>
        /// One table with only its DEFAULT partition while the others have every period - as a table added by a later release
        /// would be - is backfilled from the pinned start. The batched function does it in batches: with a cap of one, each
        /// call creates that table's oldest missing period and nothing else.
        /// </summary>
        [Fact]
        public async Task F5_ATableWithOnlyItsDefault_IsBackfilledFromThePinnedStart_InBatches()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var tables = scratch.Tables.Count;
            scratch.Budget.Reserve(5 * tables + 5, 5, "Creating five months of partitions, then one table's again");
            await scratch.CallWithTwoArgumentsUntilNoneRemainAsync(MonthStart(-3), "monthly");
            var complete = await scratch.DatedAsync();
            var vinPartitions = complete.Where(partition => partition.TableName == VinFailTable).ToList();
            Assert.Equal(5, vinPartitions.Count);
            await DropPartitionsAsync(scratch.Connection, scratch.Transaction, vinPartitions);
            var others = await scratch.DatedAsync();

            if (await scratch.IsBatchedAsync())
            {
                var results = new List<bool>();
                for (var call = 0; call < 5; call++)
                {
                    results.Add(await scratch.CallAsync(MonthStart(-3), "monthly", 1));
                    var created = CreatedSince(await scratch.DatedAsync(), others);
                    Assert.All(created, partition => Assert.Equal(VinFailTable, partition.TableName));
                    Assert.Equal(Enumerable.Range(-3, call + 1).Select(MonthStart).ToHashSet(), created.Select(partition => partition.PeriodStart.Value).ToHashSet());
                }
                Assert.Equal(new[] { true, true, true, true, false }, results);
            }
            else
            {
                await scratch.CallWithTwoArgumentsUntilNoneRemainAsync(MonthStart(-3), "monthly");
            }

            Assert.Equal(Keys(complete), Keys(await scratch.DatedAsync()));
        }

        /// <summary>
        /// A MinDateTimeUtc implying more than 2,000 periods per table is refused. (What it would have created or pinned is
        /// rolled back with it, by the error itself, so only the refusal can be observed here.)
        /// </summary>
        [Fact]
        public async Task F5_MoreThanTwoThousandPeriods_IsRefused()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();

            var refusal = await scratch.RefusalOfAsync(() => scratch.CallWithTwoArgumentsAsync(DateTime.UtcNow.Date.AddDays(-2100), "daily"));

            Assert.Contains("above the safety limit of 2000", refusal.MessageText);
        }

        /// <summary>
        /// Once DigPartitionInfo is pinned, a call with another interval, or with an earlier MinDateTimeUtc, is refused.
        /// </summary>
        [Fact]
        public async Task F5_ADifferentIntervalOrAnEarlierMinDate_IsRefusedOncePinned()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            scratch.Budget.Reserve(2 * scratch.Tables.Count, 0, "Creating two months of partitions");
            await scratch.CallWithTwoArgumentsUntilNoneRemainAsync(MonthStart(0), "monthly");
            Assert.Single(await PartitionInfoAsync(scratch.Connection, "PostgreSQL", scratch.Transaction));

            var intervalRefusal = await scratch.RefusalOfAsync(() => scratch.CallWithTwoArgumentsAsync(MonthStart(0), "weekly"));
            var minDateRefusal = await scratch.RefusalOfAsync(() => scratch.CallWithTwoArgumentsAsync(MonthStart(-1), "monthly"));

            Assert.Contains("The PartitionInterval cannot differ from the value recorded", intervalRefusal.MessageText);
            Assert.Contains("The MinDateTimeUtc cannot be earlier than the value recorded", minDateRefusal.MessageText);
        }
    }
}
