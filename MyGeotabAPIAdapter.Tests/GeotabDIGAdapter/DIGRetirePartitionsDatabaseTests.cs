using Dapper;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.DIGManagePartitionsDatabaseTests;
using static MyGeotabAPIAdapter.Tests.DIGPartitionTestDatabase;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's PostgreSQL retirement function, gda."spRetireDigPartitions", against a real database and
    /// checks its batches: in Execute mode one call retires at most MaxPartitionsToRetire partitions, the period partitions
    /// oldest period first across the tables and the DEFAULT partitions after them, a DEFAULT partition emptied counting as
    /// one; every row a call returns carries the same "MorePartitionsRemain", TRUE when the call stopped at the cap; and
    /// report mode is not capped and always returns FALSE.
    /// <para>
    /// Opt-in, as <see cref="DIGManagePartitionsDatabaseTests"/>, and the same way: one transaction per test, always rolled
    /// back, starting from no dated partitions and no DigPartitionInfo row, on the monthly interval.
    /// </para>
    /// </summary>
    [Collection(nameof(DIGPartitionDatabaseTestCollection))]
    public class DIGRetirePartitionsDatabaseTests
    {
        const string RetireSql = @"SELECT * FROM gda.""spRetireDigPartitions""(@OlderThan::timestamp without time zone, @Execute::boolean, @MaxPartitionsToRetire::integer);";

        sealed class ReportRow
        {
            public string Object { get; set; }
            public string Action { get; set; }
            public string Detail { get; set; }
            public bool MorePartitionsRemain { get; set; }
        }

        static async Task<List<ReportRow>> RetireAsync(Scratch scratch, DateTime olderThan, bool execute, int? maxPartitionsToRetire)
        {
            return (await scratch.Connection.QueryAsync<ReportRow>(RetireSql,
                new { OlderThan = olderThan, Execute = execute, MaxPartitionsToRetire = maxPartitionsToRetire },
                scratch.Transaction, commandTimeout: CommandTimeoutSeconds)).ToList();
        }

        /// <summary>
        /// The summary row, which every call ends with: its Object is the database's name.
        /// </summary>
        static ReportRow SummaryOf(List<ReportRow> rows, string databaseName)
        {
            var summary = rows.Last();
            Assert.Equal(databaseName, summary.Object);
            Assert.Single(rows, row => row.Object == databaseName);
            return summary;
        }

        static string Quoted(string partitionName) => $"gda.\"{partitionName}\"";

        /// <summary>
        /// Creates the monthly partitions from <paramref name="firstMonth"/> months back through next month, in the test's
        /// transaction, reserving them.
        /// </summary>
        static async Task<List<Partition>> CreateMonthsAsync(Scratch scratch, int firstMonth)
        {
            var months = 2 - firstMonth;
            scratch.Budget.Reserve(months * scratch.Tables.Count, 0, $"Creating {months} months of partitions");
            while (await scratch.CallAsync(MonthStart(firstMonth), "monthly", 180))
            {
            }
            var dated = await scratch.DatedAsync();
            Assert.Equal(months * scratch.Tables.Count, dated.Count);
            return dated;
        }

        /// <summary>
        /// Six months of partitions before this month, 78 retirable with thirteen tables, and a cap of ten: Execute calls
        /// retire them ten at a time, the oldest period first and, within a period, the tables in name order. Every row of a
        /// call that stopped at the cap carries TRUE, its summary says to call again, and every row of the last call carries
        /// FALSE. Afterwards nothing is retirable, and the partitions of this month and next are untouched.
        /// </summary>
        [Fact]
        public async Task ExecuteCalls_RetireOldestPeriodFirstAcrossTables_AtMostTheCapEach_AndFlagEveryRow_UntilNoneRemain()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var created = await CreateMonthsAsync(scratch, -6);
            var cutoff = MonthStart(0);
            var retirable = created.Where(partition => partition.PeriodStart < cutoff)
                .OrderBy(partition => partition.PeriodStart).ThenBy(partition => partition.TableName, StringComparer.Ordinal).ToList();
            scratch.Budget.Reserve(0, retirable.Count, "Retiring six months of partitions");
            var database = scratch.Connection.Database;
            const int Cap = 10;

            var retiredInOrder = new List<string>();
            var calls = 0;
            while (true)
            {
                calls++;
                Assert.True(calls <= retirable.Count / Cap + 2, "The calls did not end.");
                var rows = await RetireAsync(scratch, cutoff, true, Cap);
                var summary = SummaryOf(rows, database);
                var retired = rows.Where(row => row.Action == "RETIRED - detached and dropped").Select(row => row.Object).ToList();
                retiredInOrder.AddRange(retired);
                Assert.Equal(rows.Count - 1, retired.Count);
                var moreRemain = rows[0].MorePartitionsRemain;
                Assert.All(rows, row => Assert.Equal(moreRemain, row.MorePartitionsRemain));
                if (moreRemain)
                {
                    Assert.Equal(Cap, retired.Count);
                    Assert.EndsWith(" - more may remain; call again", summary.Action);
                    continue;
                }
                Assert.DoesNotContain("more remain", summary.Action);
                Assert.Equal(retirable.Count % Cap, retired.Count);
                break;
            }

            // A call that retires exactly the cap stops at the next partition and reports more, so the last call can find
            // nothing: one call per whole cap, plus the last.
            Assert.Equal(retirable.Count / Cap + 1, calls);
            Assert.Equal(retirable.Select(partition => Quoted(partition.PartitionName)), retiredInOrder);
            var after = SummaryOf(await RetireAsync(scratch, cutoff, false, Cap), database);
            Assert.StartsWith("Nothing to retire", after.Action);
            Assert.Equal(created.Where(partition => partition.PeriodStart >= cutoff).Select(partition => partition.Key).ToHashSet(),
                (await scratch.DatedAsync()).Select(partition => partition.Key).ToHashSet());
        }

        /// <summary>
        /// Report mode lists every retirable partition, whatever the cap, removes nothing, carries FALSE on every row, and its
        /// summary says how many Execute calls the run would take at that cap.
        /// </summary>
        [Fact]
        public async Task ReportMode_IsNotCapped_RemovesNothing_AndItsFlagIsFalse()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var created = await CreateMonthsAsync(scratch, -2);
            var retirable = created.Count(partition => partition.PeriodStart < MonthStart(0));

            var rows = await RetireAsync(scratch, MonthStart(0), false, 10);

            var summary = SummaryOf(rows, scratch.Connection.Database);
            Assert.Equal(retirable, rows.Count(row => row.Action == "WOULD RETIRE - detach and drop"));
            Assert.All(rows, row => Assert.False(row.MorePartitionsRemain));
            Assert.Equal($"{retirable} partition(s) would be retired", summary.Action);
            Assert.Contains($"a run needs about {(retirable + 9) / 10} call(s)", summary.Detail);
            Assert.Equal(created.Select(partition => partition.Key).ToHashSet(), (await scratch.DatedAsync()).Select(partition => partition.Key).ToHashSet());
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(-1, true)]
        [InlineData(null, true)]
        [InlineData(0, false)]
        [InlineData(null, false)]
        public async Task ACapBelowOne_IsRefused_InEitherMode(int? maxPartitionsToRetire, bool execute)
        {
            await using var scratch = await Scratch.OpenAsync();

            var refusal = await scratch.RefusalOfAsync(() => RetireAsync(scratch, MonthStart(0), execute, maxPartitionsToRetire));

            Assert.Contains("MaxPartitionsToRetire must be 1 or more", refusal.MessageText);
        }

        /// <summary>
        /// Two months of retirable partitions, and a DEFAULT partition whose only record predates every partition (it can
        /// never be filed into a period): a call capped at exactly the period partitions retires them all and stops,
        /// reporting that more remain, with the DEFAULT partition untouched; the next call empties it and reports none. A
        /// second DEFAULT partition holds a record newer than the cutoff, and is reported as not retirable yet in its turn,
        /// with the same flag as every other row of that call.
        /// </summary>
        [Fact]
        public async Task ADefaultPartition_IsEmptiedInItsTurn_AfterEveryPeriodPartition()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            var created = await CreateMonthsAsync(scratch, -2);
            var retirable = created.Count(partition => partition.PeriodStart < MonthStart(0));
            scratch.Budget.Reserve(0, retirable, "Retiring two months of partitions");
            await InsertFailRecordAsync(scratch.Connection, scratch.Transaction, VinFailTable, MonthStart(-5));
            await InsertFailRecordAsync(scratch.Connection, scratch.Transaction, BinaryFailTable, MonthStart(5));
            async Task<bool> VinDefaultHoldsRowsAsync() => await scratch.Connection.ExecuteScalarAsync<bool>(
                $@"SELECT EXISTS (SELECT 1 FROM gda.""{VinFailTable}_default"");", transaction: scratch.Transaction);

            var first = await RetireAsync(scratch, MonthStart(0), true, retirable);

            Assert.Equal(retirable, first.Count(row => row.Action == "RETIRED - detached and dropped"));
            Assert.All(first, row => Assert.True(row.MorePartitionsRemain));
            Assert.DoesNotContain(first, row => row.Object.EndsWith("_default\"", StringComparison.Ordinal));
            Assert.True(await VinDefaultHoldsRowsAsync());

            var second = await RetireAsync(scratch, MonthStart(0), true, retirable);

            Assert.Contains(second, row => row.Object == Quoted($"{VinFailTable}_default") && row.Action == "RETIRED - DEFAULT partition emptied");
            Assert.Contains(second, row => row.Object == Quoted($"{BinaryFailTable}_default") && row.Action == "NOT RETIRABLE YET - DEFAULT partition");
            Assert.All(second, row => Assert.False(row.MorePartitionsRemain));
            Assert.Equal("1 catch-all partition(s) emptied", SummaryOf(second, scratch.Connection.Database).Action);
            Assert.False(await VinDefaultHoldsRowsAsync());
        }

        /// <summary>
        /// Emptying a DEFAULT partition counts one towards the cap: two DEFAULT partitions whose records all predate the
        /// cutoff, and a cap of one, take two calls.
        /// </summary>
        [Fact]
        public async Task EmptyingADefaultPartition_CountsOneTowardsTheCap()
        {
            await using var scratch = await Scratch.OpenAsync();
            await scratch.ResetAsync();
            await CreateMonthsAsync(scratch, 0);
            await InsertFailRecordAsync(scratch.Connection, scratch.Transaction, BinaryFailTable, MonthStart(-5));
            await InsertFailRecordAsync(scratch.Connection, scratch.Transaction, VinFailTable, MonthStart(-5));

            var first = await RetireAsync(scratch, MonthStart(0), true, 1);
            var second = await RetireAsync(scratch, MonthStart(0), true, 1);

            Assert.Equal(new[] { Quoted($"{BinaryFailTable}_default") }, first.Where(row => row.Action == "RETIRED - DEFAULT partition emptied").Select(row => row.Object));
            Assert.All(first, row => Assert.True(row.MorePartitionsRemain));
            Assert.Equal(new[] { Quoted($"{VinFailTable}_default") }, second.Where(row => row.Action == "RETIRED - DEFAULT partition emptied").Select(row => row.Object));
            Assert.All(second, row => Assert.False(row.MorePartitionsRemain));
        }
    }
}
