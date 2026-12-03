using MyGeotabAPIAdapter.Database;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using DigMaintenanceService = GeotabDIGAdapter.Services.DatabaseMaintenanceService;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The Geotab DIG Adapter's DatabaseMaintenanceService calls the PostgreSQL partition functions, spManageDigPartitions
    /// and spRetireDigPartitions, in batches: each call is its own transaction and reports whether more remain, and
    /// <see cref="DigMaintenanceService.CallUntilNoneRemainAsync"/> calls again until none do. These tests check that loop
    /// without a database - when it stops, how it counts, its guard against a function that never stops reporting more,
    /// cancellation and the retirement time budget between calls - and the statements and parameter objects the service
    /// passes to each function. The DIG database tests run the same code against real functions.
    /// </summary>
    public class DIGPartitionBatchLoopTests
    {
        const string FunctionName = "gda.spTestPartitions";

        /// <summary>
        /// A stand-in for the function: returns the given results in turn, recording the call numbers it was given.
        /// </summary>
        sealed class ScriptedCalls
        {
            readonly Queue<Func<bool>> results;

            public ScriptedCalls(params Func<bool>[] results)
            {
                this.results = new Queue<Func<bool>>(results);
            }

            public ScriptedCalls(params bool[] results) : this(results.Select(result => (Func<bool>)(() => result)).ToArray())
            {
            }

            public List<int> CallNumbers { get; } = new();

            public Task<bool> CallAsync(int callNumber)
            {
                CallNumbers.Add(callNumber);
                Assert.True(results.Count > 0, $"Call {callNumber} was made, beyond the scripted calls.");
                return Task.FromResult(results.Dequeue()());
            }
        }

        static Task<(int Calls, bool MoreRemain)> RunAsync(ScriptedCalls calls, List<int> moreRemainReports, int maxCalls = 100, Func<bool> mayStartAnotherCall = null)
        {
            return RunWithTokenAsync(calls, moreRemainReports, TestContext.Current.CancellationToken, maxCalls, mayStartAnotherCall);
        }

        static Task<(int Calls, bool MoreRemain)> RunWithTokenAsync(ScriptedCalls calls, List<int> moreRemainReports, CancellationToken cancellationToken, int maxCalls = 100, Func<bool> mayStartAnotherCall = null)
        {
            return DigMaintenanceService.CallUntilNoneRemainAsync(calls.CallAsync, maxCalls, mayStartAnotherCall, moreRemainReports.Add, FunctionName, cancellationToken);
        }

        [Fact]
        public async Task AFirstCallThatReportsNoneRemain_IsTheOnlyCall()
        {
            var calls = new ScriptedCalls(false);
            var moreRemainReports = new List<int>();

            var outcome = await RunAsync(calls, moreRemainReports);

            Assert.Equal((1, false), outcome);
            Assert.Equal(new[] { 1 }, calls.CallNumbers);
            Assert.Empty(moreRemainReports);
        }

        [Fact]
        public async Task ThreeCallsReportingMore_AreFollowedByAFourth_ThatEndsTheRun()
        {
            var calls = new ScriptedCalls(true, true, true, false);
            var moreRemainReports = new List<int>();

            var outcome = await RunAsync(calls, moreRemainReports);

            Assert.Equal((4, false), outcome);
            Assert.Equal(new[] { 1, 2, 3, 4 }, calls.CallNumbers);
            Assert.Equal(new[] { 1, 2, 3 }, moreRemainReports);
        }

        [Fact]
        public async Task AFunctionStillReportingMoreAtTheMaximum_FailsTheRun_WithoutAnotherCall()
        {
            var calls = new ScriptedCalls(true, true, true);
            var moreRemainReports = new List<int>();

            var exception = await Assert.ThrowsAsync<Exception>(() => RunAsync(calls, moreRemainReports, maxCalls: 3));

            Assert.Equal(new[] { 1, 2, 3 }, calls.CallNumbers);
            Assert.Contains(FunctionName, exception.Message);
            Assert.Contains("after 3 calls", exception.Message);
            Assert.Equal(new[] { 1, 2 }, moreRemainReports);
        }

        [Fact]
        public async Task ALastAllowedCallThatReportsNoneRemain_EndsTheRun()
        {
            var calls = new ScriptedCalls(true, true, false);

            var outcome = await RunAsync(calls, new List<int>(), maxCalls: 3);

            Assert.Equal((3, false), outcome);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task AMaximumBelowOne_IsRefused(int maxCalls)
        {
            var calls = new ScriptedCalls(Array.Empty<bool>());

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RunAsync(calls, new List<int>(), maxCalls: maxCalls));

            Assert.Empty(calls.CallNumbers);
        }

        [Fact]
        public async Task CancellationDuringACall_StopsTheRunBeforeTheNextCall()
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var calls = new ScriptedCalls(() => true, () => { cancellationTokenSource.Cancel(); return true; }, () => false);
            var moreRemainReports = new List<int>();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWithTokenAsync(calls, moreRemainReports, cancellationTokenSource.Token));

            Assert.Equal(new[] { 1, 2 }, calls.CallNumbers);
            Assert.Equal(new[] { 1 }, moreRemainReports);
        }

        [Fact]
        public async Task CancellationDuringTheLastCall_DoesNotFailARunThatHasFinished()
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var calls = new ScriptedCalls(() => true, () => { cancellationTokenSource.Cancel(); return false; });

            var outcome = await RunWithTokenAsync(calls, new List<int>(), cancellationTokenSource.Token);

            Assert.Equal((2, false), outcome);
        }

        [Fact]
        public async Task ACallsException_Propagates_AndNoFurtherCallIsMade()
        {
            var failure = new InvalidOperationException("call 2 failed");
            var calls = new ScriptedCalls(() => true, () => throw failure, () => false);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(calls, new List<int>()));

            Assert.Same(failure, exception);
            Assert.Equal(new[] { 1, 2 }, calls.CallNumbers);
        }

        [Fact]
        public async Task WhenNoFurtherCallMayStart_TheRunStops_ReportingThatMoreRemain()
        {
            var calls = new ScriptedCalls(true, true, true, false);
            var moreRemainReports = new List<int>();
            var budgetChecks = 0;

            // The budget allows a second call and no third.
            var outcome = await RunAsync(calls, moreRemainReports, mayStartAnotherCall: () => ++budgetChecks < 2);

            Assert.Equal((2, true), outcome);
            Assert.Equal(new[] { 1, 2 }, calls.CallNumbers);
            Assert.Equal(new[] { 1 }, moreRemainReports);
        }

        [Fact]
        public async Task TheBudget_IsNotConsultedAfterACallThatReportsNoneRemain()
        {
            var calls = new ScriptedCalls(false);

            var outcome = await RunAsync(calls, new List<int>(), mayStartAnotherCall: () => throw new InvalidOperationException("The budget was consulted."));

            Assert.Equal((1, false), outcome);
        }

        [Fact]
        public async Task TheMaximum_TakesPrecedenceOverAnExhaustedBudget()
        {
            var calls = new ScriptedCalls(true);

            // The last allowed call still reported more: that fails the run even though the budget would only stop it.
            await Assert.ThrowsAsync<Exception>(() => RunAsync(calls, new List<int>(), maxCalls: 1, mayStartAnotherCall: () => false));
        }

        /// <summary>
        /// The properties of a parameter object, by name, and whether it is a single object rather than a sequence of
        /// them: Dapper runs a statement once per element of a sequence, and a query refuses one.
        /// </summary>
        internal static Dictionary<string, object> PropertiesOf(object parameters)
        {
            Assert.False(parameters is IEnumerable, $"The parameters are a sequence ({parameters.GetType()}), not one object.");
            return parameters.GetType().GetProperties().ToDictionary(property => property.Name, property => property.GetValue(parameters));
        }

        [Fact]
        public void PostgreSQLPartitionCreation_CallsTheThreeArgumentFunction_WithOneParameterObject()
        {
            var minDateTimeUtc = new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc);

            var sql = DigMaintenanceService.BuildManagePartitionsSql(ConnectionInfo.DataAccessProviderType.PostgreSQL, "gda.spManageDigPartitions");
            var parameters = PropertiesOf(DigMaintenanceService.BuildManagePartitionsParameters(ConnectionInfo.DataAccessProviderType.PostgreSQL, minDateTimeUtc, "daily"));

            Assert.Equal(@"SELECT ""gda"".""spManageDigPartitions""(@MinDateTimeUtc::timestamp without time zone, @PartitionInterval::text, @MaxPartitionsToCreate::integer) AS ""MorePartitionsRemain"";", sql);
            Assert.Equal(new[] { "MaxPartitionsToCreate", "MinDateTimeUtc", "PartitionInterval" }, parameters.Keys.OrderBy(key => key, StringComparer.Ordinal));
            Assert.Equal(180, parameters["MaxPartitionsToCreate"]);
            Assert.Equal("daily", parameters["PartitionInterval"]);
            var sentMinDateTimeUtc = Assert.IsType<DateTime>(parameters["MinDateTimeUtc"]);
            Assert.Equal(minDateTimeUtc.Ticks, sentMinDateTimeUtc.Ticks);
            Assert.Equal(DateTimeKind.Unspecified, sentMinDateTimeUtc.Kind);
        }

        [Fact]
        public void SQLServerPartitionCreation_IsUnchanged()
        {
            var sql = DigMaintenanceService.BuildManagePartitionsSql(ConnectionInfo.DataAccessProviderType.SQLServer, "gda.spManageDigPartitions");
            var parameters = DigMaintenanceService.BuildManagePartitionsParameters(ConnectionInfo.DataAccessProviderType.SQLServer, new DateTime(2026, 3, 4), "monthly");

            Assert.Equal("EXEC [gda].[spManageDigPartitions] @MinDateTimeUtc = @MinDateTimeUtc, @PartitionInterval = @PartitionInterval;", sql);
            var single = Assert.Single(Assert.IsAssignableFrom<object[]>(parameters));
            Assert.Equal(new[] { "MinDateTimeUtc", "PartitionInterval" }, single.GetType().GetProperties().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        }

        [Fact]
        public void PostgreSQLPartitionRetirement_CallsTheThreeArgumentFunction_WithOneParameterObject()
        {
            var olderThanUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

            var sql = DigMaintenanceService.BuildRetirePartitionsSql(ConnectionInfo.DataAccessProviderType.PostgreSQL, "gda.spRetireDigPartitions");
            var parameters = PropertiesOf(DigMaintenanceService.BuildRetirePartitionsParameters(ConnectionInfo.DataAccessProviderType.PostgreSQL, olderThanUtc));

            Assert.Equal(@"SELECT * FROM ""gda"".""spRetireDigPartitions""(@OlderThan::timestamp without time zone, @Execute::boolean, @MaxPartitionsToRetire::integer);", sql);
            Assert.Equal(new[] { "Execute", "MaxPartitionsToRetire", "OlderThan" }, parameters.Keys.OrderBy(key => key, StringComparer.Ordinal));
            Assert.True((bool)parameters["Execute"]);
            Assert.Equal(100, parameters["MaxPartitionsToRetire"]);
            Assert.Equal(DateTimeKind.Unspecified, Assert.IsType<DateTime>(parameters["OlderThan"]).Kind);
        }

        [Fact]
        public void SQLServerPartitionRetirement_IsUnchanged()
        {
            var sql = DigMaintenanceService.BuildRetirePartitionsSql(ConnectionInfo.DataAccessProviderType.SQLServer, "gda.spRetireDigPartitions");
            var parameters = PropertiesOf(DigMaintenanceService.BuildRetirePartitionsParameters(ConnectionInfo.DataAccessProviderType.SQLServer, new DateTime(2026, 1, 2)));

            Assert.Equal("EXEC [gda].[spRetireDigPartitions] @OlderThan = @OlderThan, @Execute = @Execute;", sql);
            Assert.Equal(new[] { "Execute", "OlderThan" }, parameters.Keys.OrderBy(key => key, StringComparer.Ordinal));
        }
    }
}
