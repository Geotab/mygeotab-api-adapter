using Dapper;
using Microsoft.Data.SqlClient;
using MyGeotabAPIAdapter.Database;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs spMerge_stg_ExceptionEvents2 and <see cref="ExceptionEventRuleIdResolver"/> against real databases, as
    /// ExceptionEventProcessor2 runs them: an exception event merged before its rule reaches Rules2 is saved with a null
    /// RuleId and its rule's GeotabId, and its RuleId is filled in, at the next batch's merge, once RuleProcessor2's merge
    /// has written the rule. Each test runs inside one transaction that is then rolled back, so it leaves nothing behind.
    /// Opt-in: the scratch adapter database (version 5.3.0.0 or later) that MYGEOTABAPIADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING
    /// or MYGEOTABAPIADAPTER_TEST_SQLSERVER_CONNECTIONSTRING names; without one, a test is skipped.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class ExceptionEventRuleIdResolverDatabaseTests
    {
        const int CommandTimeoutSeconds = 120;
        const long TestDeviceId = 990100001;
        const string KnownRule = "aRuleIdFillKnown";
        const int MaxRowsPerCall = 10000;

        // Whole microseconds, so that both engines store it exactly; SQL Server also keeps the seventh digit, checked below.
        static readonly DateTime ResolveStamp = new(2026, 10, 28, 12, 0, 0, 123, DateTimeKind.Unspecified);
        static readonly DateTime SevenDigitStamp = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Unspecified).AddTicks(1_234_567);
        static readonly DateTime StagedStamp = new(2026, 10, 28, 11, 0, 0, DateTimeKind.Unspecified);

        sealed class EventRow
        {
            public string GeotabId { get; set; }
            public long? RuleId { get; set; }
            public string RuleGeotabId { get; set; }
            public DateTime ActiveFrom { get; set; }
            public DateTime RecordLastChangedUtc { get; set; }
        }

        sealed class PendingRow
        {
            public string RuleGeotabId { get; set; }
            public DateTime ActiveFromDay { get; set; }
        }

        /// <summary>
        /// A connection to the scratch database with a transaction that is rolled back on disposal.
        /// </summary>
        sealed class Scratch : IAsyncDisposable
        {
            public DbConnection Connection { get; private init; }
            public DbTransaction Transaction { get; private init; }
            public DataAccessProviderType ProviderType { get; private init; }
            bool IsPostgreSql => ProviderType == DataAccessProviderType.PostgreSQL;

            public static async Task<Scratch> OpenAsync(string provider)
            {
                var connectionString = GcapDatabaseTestSupport.ConnectionStringOrSkip(provider);
                DbConnection connection = provider == "PostgreSQL" ? new NpgsqlConnection(connectionString) : new SqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                var scratch = new Scratch { Connection = connection, Transaction = transaction, ProviderType = GcapDatabaseTestSupport.ProviderType(provider) };
                // Pending rules another test left behind would be resolved too; inside this transaction only.
                await scratch.ExecuteAsync(@"DELETE FROM public.""ExceptionEvents2PendingRules"";", "DELETE FROM dbo.ExceptionEvents2PendingRules;");
                await scratch.ExecuteAsync(
                    @"INSERT INTO public.""Devices2"" (id, ""GeotabId"", ""DeviceType"", ""Name"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@Id, 'bRuleIdFill', 'GO9', 'Rule id fill test', 1, @Stamp);",
                    "INSERT INTO dbo.Devices2 (id, GeotabId, DeviceType, Name, EntityStatus, RecordLastChangedUtc) VALUES (@Id, N'bRuleIdFill', N'GO9', N'Rule id fill test', 1, @Stamp);",
                    new { Id = TestDeviceId, Stamp = StagedStamp });
                await scratch.InsertRuleAsync(KnownRule);
                return scratch;
            }

            public Task<int> ExecuteAsync(string postgreSql, string sqlServer, object parameters = null) =>
                Connection.ExecuteAsync(IsPostgreSql ? postgreSql : sqlServer, parameters, Transaction, CommandTimeoutSeconds);

            public async Task<List<T>> QueryAsync<T>(string postgreSql, string sqlServer, object parameters = null) =>
                (await Connection.QueryAsync<T>(IsPostgreSql ? postgreSql : sqlServer, parameters, Transaction, CommandTimeoutSeconds)).ToList();

            public Task InsertRuleAsync(string geotabId) => ExecuteAsync(
                @"INSERT INTO public.""Rules2"" (""GeotabId"", ""BaseType"", ""Name"", ""Version"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@GeotabId, 'Custom', @GeotabId, 1, 1, @Stamp);",
                "INSERT INTO dbo.Rules2 (GeotabId, BaseType, Name, Version, EntityStatus, RecordLastChangedUtc) VALUES (@GeotabId, N'Custom', @GeotabId, 1, 1, @Stamp);",
                new { GeotabId = geotabId, Stamp = StagedStamp });

            /// <summary>
            /// Writes a rule to Rules2 as RuleProcessor2 does after a Rule cache update: staged, then merged without the
            /// refresh's soft delete.
            /// </summary>
            public async Task MergeRuleAsync(string geotabId)
            {
                await ExecuteAsync(
                    @"INSERT INTO public.""stg_Rules2"" (""GeotabId"", ""BaseType"", ""Name"", ""Version"", ""EntityStatus"", ""RecordLastChangedUtc"") VALUES (@GeotabId, 'Custom', @GeotabId, 1, 1, @Stamp);",
                    "INSERT INTO dbo.stg_Rules2 (GeotabId, BaseType, Name, Version, EntityStatus, RecordLastChangedUtc) VALUES (@GeotabId, N'Custom', @GeotabId, 1, 1, @Stamp);",
                    new { GeotabId = geotabId, Stamp = StagedStamp });
                await ExecuteAsync(@"SELECT public.""spMerge_stg_Rules2""(false);", "EXEC dbo.spMerge_stg_Rules2 @SetEntityStatusDeletedForMissingRules = 0;");
            }

            public async Task<long> RuleIdAsync(string geotabId) =>
                (await QueryAsync<long>(@"SELECT id FROM public.""Rules2"" WHERE ""GeotabId"" = @GeotabId;", "SELECT id FROM dbo.Rules2 WHERE GeotabId = @GeotabId;", new { GeotabId = geotabId })).Single();

            /// <summary>
            /// Stages one exception event as ExceptionEventProcessor2 stages it (RuleGeotabId set, RuleId null).
            /// </summary>
            public Task StageAsync(Guid id, string geotabId, DateTime activeFrom, string ruleGeotabId, long version = 1, DateTime? stamp = null) => ExecuteAsync(
                @"INSERT INTO public.""stg_ExceptionEvents2"" (id, ""GeotabId"", ""ActiveFrom"", ""ActiveTo"", ""DeviceId"", ""DriverId"", ""RuleGeotabId"", ""RuleId"", ""State"", ""Version"", ""RecordLastChangedUtc"") VALUES (@Id, @GeotabId, @ActiveFrom, @ActiveFrom, @DeviceId, NULL, @RuleGeotabId, NULL, 0, @Version, @Stamp);",
                "INSERT INTO dbo.stg_ExceptionEvents2 (id, GeotabId, ActiveFrom, ActiveTo, DeviceId, DriverId, RuleGeotabId, RuleId, State, Version, RecordLastChangedUtc) VALUES (@Id, @GeotabId, @ActiveFrom, @ActiveFrom, @DeviceId, NULL, @RuleGeotabId, NULL, 0, @Version, @Stamp);",
                new { Id = id, GeotabId = geotabId, ActiveFrom = activeFrom, DeviceId = TestDeviceId, RuleGeotabId = ruleGeotabId, Version = version, Stamp = stamp ?? StagedStamp });

            public Task MergeEventsAsync() =>
                ExecuteAsync(@"SELECT public.""spMerge_stg_ExceptionEvents2""();", "EXEC dbo.spMerge_stg_ExceptionEvents2;");

            public Task<(long Count, GcapTimeRange? ActiveFromRange)> ResolveAsync(DateTime stamp) =>
                ExceptionEventRuleIdResolver.ResolveAsync(Connection, Transaction, ProviderType, stamp, CommandTimeoutSeconds, TestContext.Current.CancellationToken);

            public async Task<EventRow> EventAsync(string geotabId) => (await QueryAsync<EventRow>(
                @"SELECT ""GeotabId"", ""RuleId"", ""RuleGeotabId"", ""ActiveFrom"", ""RecordLastChangedUtc"" FROM public.""ExceptionEvents2"" WHERE ""DeviceId"" = @DeviceId AND ""GeotabId"" = @GeotabId;",
                "SELECT GeotabId, RuleId, RuleGeotabId, ActiveFrom, RecordLastChangedUtc FROM dbo.ExceptionEvents2 WHERE DeviceId = @DeviceId AND GeotabId = @GeotabId;",
                new { DeviceId = TestDeviceId, GeotabId = geotabId })).Single();

            /// <summary>
            /// The days the rule's pending rows wait on, oldest first (as timestamps: Npgsql reads a date as a DateOnly).
            /// </summary>
            public async Task<List<DateTime>> PendingAsync(string ruleGeotabId) => (await QueryAsync<PendingRow>(
                @"SELECT ""RuleGeotabId"", ""ActiveFromDay""::timestamp AS ""ActiveFromDay"" FROM public.""ExceptionEvents2PendingRules"" WHERE ""RuleGeotabId"" = @RuleGeotabId ORDER BY ""ActiveFromDay"";",
                "SELECT RuleGeotabId, ActiveFromDay FROM dbo.ExceptionEvents2PendingRules WHERE RuleGeotabId = @RuleGeotabId ORDER BY ActiveFromDay;",
                new { RuleGeotabId = ruleGeotabId })).Select(p => p.ActiveFromDay).ToList();

            public async ValueTask DisposeAsync()
            {
                await Transaction.RollbackAsync();
                await Transaction.DisposeAsync();
                await Connection.DisposeAsync();
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnEventMergedBeforeItsRule_GetsItsRuleId_AtTheNextBatchAfterTheRuleIsMerged(string provider)
        {
            const string newRule = "aRuleIdFillNew";
            await using var scratch = await Scratch.OpenAsync(provider);
            var earlyActiveFrom = new DateTime(2026, 10, 15, 8, 0, 0);
            var knownActiveFrom = new DateTime(2026, 10, 15, 9, 0, 0);

            // A batch with an event of a rule created after the Rule cache's last update, and one of a known rule.
            await scratch.StageAsync(Guid.NewGuid(), "aEventNewRule", earlyActiveFrom, newRule);
            await scratch.StageAsync(Guid.NewGuid(), "aEventKnownRule", knownActiveFrom, KnownRule);
            await scratch.MergeEventsAsync();
            var saved = await scratch.EventAsync("aEventNewRule");
            Assert.Null(saved.RuleId);
            Assert.Equal(newRule, saved.RuleGeotabId);
            Assert.Equal(await scratch.RuleIdAsync(KnownRule), (await scratch.EventAsync("aEventKnownRule")).RuleId);
            Assert.Equal(KnownRule, (await scratch.EventAsync("aEventKnownRule")).RuleGeotabId);
            Assert.Equal(new[] { earlyActiveFrom.Date }, await scratch.PendingAsync(newRule));
            Assert.Empty(await scratch.PendingAsync(KnownRule));

            // While the rule isn't in Rules2, nothing is filled in.
            Assert.Equal((0L, (GcapTimeRange?)null), await scratch.ResolveAsync(ResolveStamp));
            Assert.Null((await scratch.EventAsync("aEventNewRule")).RuleId);

            // RuleProcessor2 writes the rule; the next batch, of another rule's event at another time, fills it in.
            await scratch.MergeRuleAsync(newRule);
            await scratch.StageAsync(Guid.NewGuid(), "aEventKnownRule2", new DateTime(2026, 10, 27, 9, 0, 0), KnownRule);
            await scratch.MergeEventsAsync();
            var resolved = await scratch.ResolveAsync(ResolveStamp);

            Assert.Equal((1L, (GcapTimeRange?)new GcapTimeRange(earlyActiveFrom, earlyActiveFrom)), resolved);
            var filled = await scratch.EventAsync("aEventNewRule");
            Assert.Equal(await scratch.RuleIdAsync(newRule), filled.RuleId);
            Assert.Equal(ResolveStamp, filled.RecordLastChangedUtc);
            Assert.Equal(StagedStamp, (await scratch.EventAsync("aEventKnownRule")).RecordLastChangedUtc);
            Assert.Empty(await scratch.PendingAsync(newRule));
            Assert.Equal((0L, (GcapTimeRange?)null), await scratch.ResolveAsync(ResolveStamp));
        }

        [Fact]
        public async Task OnSqlServer_TheStampKeepsItsSeventhDigit()
        {
            const string newRule = "aRuleIdFillSeventh";
            await using var scratch = await Scratch.OpenAsync("SQLServer");
            await scratch.StageAsync(Guid.NewGuid(), "aEventSeventh", new DateTime(2026, 10, 15, 8, 0, 0), newRule);
            await scratch.MergeEventsAsync();
            await scratch.MergeRuleAsync(newRule);

            Assert.Equal(1L, (await scratch.ResolveAsync(SevenDigitStamp)).Count);
            Assert.Equal(SevenDigitStamp, (await scratch.EventAsync("aEventSeventh")).RecordLastChangedUtc);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task PendingDays_AreDoneNewestFirst_SevenPerCall_AndAFarOffDayHoldsUpNoOtherRule(string provider)
        {
            const string oldRule = "aRuleIdFillFarOff";
            const string newRule = "aRuleIdFillNear";
            await using var scratch = await Scratch.OpenAsync(provider);
            // Nine days of one rule, 35 days apart, the first nearly a year before the last; one day of another rule
            // between the two newest. All ten are pending once both rules are in Rules2.
            var first = new DateTime(2025, 12, 1, 8, 0, 0);
            var oldRuleDays = Enumerable.Range(0, 9).Select(k => first.AddDays(35 * k)).ToList();
            var newRuleDay = oldRuleDays[^1].AddDays(-1);
            foreach (var day in oldRuleDays)
            {
                await scratch.StageAsync(Guid.NewGuid(), $"aEventFarOff{day:yyyyMMdd}", day, oldRule);
            }
            await scratch.StageAsync(Guid.NewGuid(), "aEventNear", newRuleDay, newRule);
            await scratch.MergeEventsAsync();
            Assert.Equal(oldRuleDays.Select(d => d.Date), await scratch.PendingAsync(oldRule));
            await scratch.MergeRuleAsync(oldRule);
            await scratch.MergeRuleAsync(newRule);

            // The first call does the seven newest days, the other rule's among them; the second, the three oldest.
            var firstCall = await scratch.ResolveAsync(ResolveStamp);
            Assert.Equal((7L, (GcapTimeRange?)new GcapTimeRange(oldRuleDays[3], oldRuleDays[8])), firstCall);
            Assert.NotNull((await scratch.EventAsync("aEventNear")).RuleId);
            Assert.Equal(oldRuleDays.Take(3).Select(d => d.Date), await scratch.PendingAsync(oldRule));
            var secondCall = await scratch.ResolveAsync(ResolveStamp);
            Assert.Equal((3L, (GcapTimeRange?)new GcapTimeRange(oldRuleDays[0], oldRuleDays[2])), secondCall);
            Assert.Empty(await scratch.PendingAsync(oldRule));
            Assert.Empty(await scratch.PendingAsync(newRule));
            Assert.Equal((0L, (GcapTimeRange?)null), await scratch.ResolveAsync(ResolveStamp));
        }

        [Fact]
        public async Task OnSqlServer_AnEventOnTheLastDayDatetime2Holds_IsFilledIn_AndItsPendingDayRemoved()
        {
            const string newRule = "aRuleIdFillLastDay";
            await using var scratch = await Scratch.OpenAsync("SQLServer");
            await scratch.InsertRuleAsync(newRule);
            // Literals: datetime2(7)'s largest value, which a DateTime parameter would send as datetime.
            await scratch.ExecuteAsync(null,
                @"INSERT INTO dbo.ExceptionEvents2 (id, GeotabId, ActiveFrom, ActiveTo, DeviceId, DriverId, RuleId, RuleGeotabId, State, Version, RecordLastChangedUtc)
                  VALUES (NEWID(), N'aEventLastDay', CAST('9999-12-31T23:59:59.9999999' AS datetime2(7)), CAST('9999-12-31T23:59:59.9999999' AS datetime2(7)), @DeviceId, NULL, NULL, @Rule, 0, 1, @Stamp);
                  INSERT INTO dbo.ExceptionEvents2PendingRules (RuleGeotabId, ActiveFromDay, RecordLastChangedUtc) VALUES (@Rule, '9999-12-31', @Stamp);",
                new { DeviceId = TestDeviceId, Rule = newRule, Stamp = StagedStamp });

            Assert.Equal(1L, (await scratch.ResolveAsync(ResolveStamp)).Count);
            Assert.Equal(await scratch.RuleIdAsync(newRule), (await scratch.EventAsync("aEventLastDay")).RuleId);
            Assert.Empty(await scratch.PendingAsync(newRule));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task MoreRowsThanOneCallAllows_AreDoneOverTwoCalls(string provider)
        {
            const string newRule = "aRuleIdFillMany";
            const int rows = MaxRowsPerCall + 1;
            await using var scratch = await Scratch.OpenAsync(provider);
            // One a second from 2026-10-20 00:00:01, all within one day of the first.
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""stg_ExceptionEvents2"" (id, ""GeotabId"", ""ActiveFrom"", ""ActiveTo"", ""DeviceId"", ""DriverId"", ""RuleGeotabId"", ""RuleId"", ""State"", ""Version"", ""RecordLastChangedUtc"")
                  SELECT gen_random_uuid(), 'aEventMany' || g, TIMESTAMP '2026-10-20 00:00:00' + g * INTERVAL '1 second', NULL, @DeviceId, NULL, @RuleGeotabId, NULL, 0, 1, @Stamp
                  FROM generate_series(1, @Rows) AS g;",
                @"WITH n AS (SELECT TOP (@Rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
                  INSERT INTO dbo.stg_ExceptionEvents2 (id, GeotabId, ActiveFrom, ActiveTo, DeviceId, DriverId, RuleGeotabId, RuleId, State, Version, RecordLastChangedUtc)
                  SELECT NEWID(), CONCAT(N'aEventMany', g), DATEADD(SECOND, g, CAST('2026-10-20' AS datetime2(7))), NULL, @DeviceId, NULL, @RuleGeotabId, NULL, 0, 1, @Stamp FROM n;",
                new { DeviceId = TestDeviceId, RuleGeotabId = newRule, Stamp = StagedStamp, Rows = rows });
            await scratch.MergeEventsAsync();
            await scratch.MergeRuleAsync(newRule);

            var firstCall = await scratch.ResolveAsync(ResolveStamp);
            Assert.Equal(MaxRowsPerCall, firstCall.Count);
            Assert.Single(await scratch.PendingAsync(newRule));
            var secondCall = await scratch.ResolveAsync(ResolveStamp);
            Assert.Equal(1L, secondCall.Count);
            Assert.Empty(await scratch.PendingAsync(newRule));
            var unresolved = await scratch.QueryAsync<int>(
                @"SELECT COUNT(*)::integer FROM public.""ExceptionEvents2"" WHERE ""DeviceId"" = @DeviceId AND ""RuleGeotabId"" = @RuleGeotabId AND ""RuleId"" IS NULL;",
                "SELECT COUNT(*) FROM dbo.ExceptionEvents2 WHERE DeviceId = @DeviceId AND RuleGeotabId = @RuleGeotabId AND RuleId IS NULL;",
                new { DeviceId = TestDeviceId, RuleGeotabId = newRule });
            Assert.Equal(0, unresolved.Single());
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheResolve_SetsOnlyTheNullRuleIdsOfThatRule(string provider)
        {
            const string newRule = "aRuleIdFillOnly";
            const string otherRule = "aRuleIdFillOther";
            await using var scratch = await Scratch.OpenAsync(provider);
            var resentId = Guid.NewGuid();
            await scratch.StageAsync(Guid.NewGuid(), "aEventOnlyWaiting", new DateTime(2026, 10, 15, 8, 0, 0), newRule);
            await scratch.StageAsync(resentId, "aEventOnlyResent", new DateTime(2026, 10, 15, 10, 0, 0), newRule);
            await scratch.StageAsync(Guid.NewGuid(), "aEventOnlyOtherRule", new DateTime(2026, 10, 15, 9, 0, 0), otherRule);
            await scratch.MergeEventsAsync();
            await scratch.MergeRuleAsync(newRule);

            // The feed sends one of them again: that merge resolves it, with its own stamp.
            var resentStamp = StagedStamp.AddMinutes(5);
            await scratch.StageAsync(resentId, "aEventOnlyResent", new DateTime(2026, 10, 15, 10, 0, 0), newRule, version: 2, stamp: resentStamp);
            await scratch.MergeEventsAsync();
            Assert.Equal(await scratch.RuleIdAsync(newRule), (await scratch.EventAsync("aEventOnlyResent")).RuleId);

            var resolved = await scratch.ResolveAsync(ResolveStamp);

            Assert.Equal(1L, resolved.Count);
            Assert.Equal(ResolveStamp, (await scratch.EventAsync("aEventOnlyWaiting")).RecordLastChangedUtc);
            Assert.Equal(resentStamp, (await scratch.EventAsync("aEventOnlyResent")).RecordLastChangedUtc);
            var other = await scratch.EventAsync("aEventOnlyOtherRule");
            Assert.Null(other.RuleId);
            Assert.Equal(StagedStamp, other.RecordLastChangedUtc);
            Assert.Single(await scratch.PendingAsync(otherRule));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnEventThatMovesWhileItsRuleIsAbsent_IsFilledInAtItsNewTime(string provider)
        {
            const string newRule = "aRuleIdFillMoved";
            await using var scratch = await Scratch.OpenAsync(provider);
            var id = Guid.NewGuid();
            var before = new DateTime(2026, 10, 15, 8, 0, 0);
            var after = before.AddDays(3);
            await scratch.StageAsync(id, "aEventMoved", before, newRule);
            await scratch.MergeEventsAsync();
            await scratch.StageAsync(id, "aEventMoved", after, newRule, version: 2, stamp: StagedStamp.AddMinutes(1));
            await scratch.MergeEventsAsync();
            // Both days stay pending; the old one has nothing left by the time it is done.
            Assert.Equal(new[] { before.Date, after.Date }, await scratch.PendingAsync(newRule));
            await scratch.MergeRuleAsync(newRule);

            Assert.Equal((1L, (GcapTimeRange?)new GcapTimeRange(after, after)), await scratch.ResolveAsync(ResolveStamp));
            Assert.Empty(await scratch.PendingAsync(newRule));
            var moved = await scratch.EventAsync("aEventMoved");
            Assert.Equal(after, moved.ActiveFrom);
            Assert.Equal(await scratch.RuleIdAsync(newRule), moved.RuleId);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARowSavedBeforeTheColumnExisted_GetsItsRuleGeotabId_WhenTheFeedSendsItAgain(string provider)
        {
            await using var scratch = await Scratch.OpenAsync(provider);
            var id = Guid.NewGuid();
            var activeFrom = new DateTime(2026, 10, 15, 8, 0, 0);
            // A row as an earlier version saved it: no RuleGeotabId.
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""ExceptionEvents2"" (id, ""GeotabId"", ""ActiveFrom"", ""ActiveTo"", ""DeviceId"", ""DriverId"", ""RuleId"", ""State"", ""Version"", ""RecordLastChangedUtc"") VALUES (@Id, 'aEventOld', @ActiveFrom, @ActiveFrom, @DeviceId, NULL, @RuleId, 0, 1, @Stamp);",
                "INSERT INTO dbo.ExceptionEvents2 (id, GeotabId, ActiveFrom, ActiveTo, DeviceId, DriverId, RuleId, State, Version, RecordLastChangedUtc) VALUES (@Id, N'aEventOld', @ActiveFrom, @ActiveFrom, @DeviceId, NULL, @RuleId, 0, 1, @Stamp);",
                new { Id = id, ActiveFrom = activeFrom, DeviceId = TestDeviceId, RuleId = await scratch.RuleIdAsync(KnownRule), Stamp = StagedStamp });

            var resentStamp = StagedStamp.AddMinutes(1);
            await scratch.StageAsync(id, "aEventOld", activeFrom, KnownRule, stamp: resentStamp);
            await scratch.MergeEventsAsync();
            var updated = await scratch.EventAsync("aEventOld");
            Assert.Equal(KnownRule, updated.RuleGeotabId);
            Assert.Equal(resentStamp, updated.RecordLastChangedUtc);

            // Sent again unchanged, it isn't written again.
            await scratch.StageAsync(id, "aEventOld", activeFrom, KnownRule, stamp: resentStamp.AddMinutes(1));
            await scratch.MergeEventsAsync();
            Assert.Equal(resentStamp, (await scratch.EventAsync("aEventOld")).RecordLastChangedUtc);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AnEventOfNoRule_ResolvesAtTheMerge_AndLeavesNothingPending(string provider)
        {
            await using var scratch = await Scratch.OpenAsync(provider);
            await scratch.StageAsync(Guid.NewGuid(), "aEventNoRule", new DateTime(2026, 10, 15, 8, 0, 0), "NoRuleId");
            await scratch.MergeEventsAsync();
            Assert.Equal(-1L, (await scratch.EventAsync("aEventNoRule")).RuleId);
            Assert.Empty(await scratch.PendingAsync("NoRuleId"));
        }

        [Fact]
        public async Task OnPostgreSql_EventsAtTheEndsOfTimestamp_AreFilledIn_AndTheirPendingDaysRemoved()
        {
            const string newRule = "aRuleIdFillEnds";
            await using var scratch = await Scratch.OpenAsync("PostgreSQL");
            await scratch.InsertRuleAsync(newRule);
            // Literals: '-infinity' and 'infinity' are days of one value each, and 294276-12-31 is the last day a timestamp
            // holds, so none of the three has a next day to bound it.
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""ExceptionEvents2"" (id, ""GeotabId"", ""ActiveFrom"", ""ActiveTo"", ""DeviceId"", ""DriverId"", ""RuleId"", ""RuleGeotabId"", ""State"", ""Version"", ""RecordLastChangedUtc"")
                  SELECT gen_random_uuid(), 'aEventEnds' || v.n, v.t, v.t, @DeviceId, NULL, NULL, @Rule, 0, 1, @Stamp
                  FROM (VALUES (1, TIMESTAMP '-infinity'), (2, TIMESTAMP 'infinity'), (3, TIMESTAMP '294276-12-31 23:59:59.999999')) AS v(n, t);
                  INSERT INTO public.""ExceptionEvents2PendingRules"" (""RuleGeotabId"", ""ActiveFromDay"", ""RecordLastChangedUtc"")
                  SELECT @Rule, d, @Stamp FROM (VALUES (DATE '-infinity'), (DATE 'infinity'), (DATE '294276-12-31')) AS v(d);", null,
                new { DeviceId = TestDeviceId, Rule = newRule, Stamp = StagedStamp });

            Assert.Equal(3L, (await scratch.ResolveAsync(ResolveStamp)).Count);
            var unresolved = await scratch.QueryAsync<int>(
                @"SELECT COUNT(*)::integer FROM public.""ExceptionEvents2"" WHERE ""DeviceId"" = @DeviceId AND ""RuleGeotabId"" = @Rule AND ""RuleId"" IS NULL;", null,
                new { DeviceId = TestDeviceId, Rule = newRule });
            Assert.Equal(0, unresolved.Single());
            Assert.Empty(await scratch.PendingAsync(newRule));
        }

        /// <summary>
        /// The ExceptionEvents2 partitions and partition indexes, other than <paramref name="exceptOid"/> and its indexes,
        /// that this session holds a lock on; the parent and its indexes too, when <paramref name="exceptOid"/> is 0.
        /// </summary>
        static async Task<List<string>> LockedExceptionEventRelationsAsync(Scratch scratch, long exceptOid) => await scratch.QueryAsync<string>(@"
            WITH parts AS (
                SELECT inhrelid AS oid FROM pg_inherits WHERE inhparent = 'public.""ExceptionEvents2""'::regclass
                UNION ALL SELECT 'public.""ExceptionEvents2""'::regclass::oid WHERE @ExceptOid = 0),
            rels AS (
                SELECT oid FROM parts WHERE oid::bigint <> @ExceptOid
                UNION ALL SELECT i.indexrelid FROM pg_index AS i JOIN parts ON parts.oid = i.indrelid WHERE parts.oid::bigint <> @ExceptOid)
            SELECT DISTINCT c.relname::text FROM pg_locks AS l JOIN pg_class AS c ON c.oid = l.relation JOIN rels ON rels.oid = l.relation
            WHERE l.pid = pg_backend_pid() AND l.locktype = 'relation' ORDER BY 1;", "", new { ExceptOid = exceptOid });

        [Fact]
        public async Task OnPostgreSql_ResolvingNothing_LocksNoExceptionEvents2Relation_EvenFromTheSixthCall()
        {
            await using var scratch = await Scratch.OpenAsync("PostgreSQL");
            await scratch.ExecuteAsync("SET LOCAL plan_cache_mode = force_generic_plan;", null);
            await scratch.ExecuteAsync(@"INSERT INTO public.""ExceptionEvents2PendingRules"" (""RuleGeotabId"", ""ActiveFromDay"", ""RecordLastChangedUtc"") VALUES ('aRuleIdFillNever', @Day, @Stamp);", null,
                new { Day = new DateTime(2026, 11, 10), Stamp = StagedStamp });

            for (var call = 0; call < 7; call++)
            {
                Assert.Equal(0L, (await scratch.ResolveAsync(ResolveStamp)).Count);
            }

            Assert.Empty(await LockedExceptionEventRelationsAsync(scratch, 0));
        }

        [Fact]
        public async Task OnPostgreSql_ResolvingADay_LocksNoOtherPartition()
        {
            const string newRule = "aRuleIdFillLocks";
            await using var scratch = await Scratch.OpenAsync("PostgreSQL");
            await scratch.InsertRuleAsync(newRule);
            var id = Guid.NewGuid();
            var activeFrom = new DateTime(2026, 11, 10, 8, 0, 0);
            await scratch.ExecuteAsync(
                @"INSERT INTO public.""ExceptionEvents2"" (id, ""GeotabId"", ""ActiveFrom"", ""ActiveTo"", ""DeviceId"", ""DriverId"", ""RuleId"", ""RuleGeotabId"", ""State"", ""Version"", ""RecordLastChangedUtc"") VALUES (@Id, 'aEventLocks', @ActiveFrom, @ActiveFrom, @DeviceId, NULL, NULL, @Rule, 0, 1, @Stamp);
                  INSERT INTO public.""ExceptionEvents2PendingRules"" (""RuleGeotabId"", ""ActiveFromDay"", ""RecordLastChangedUtc"") VALUES (@Rule, @Day, @Stamp);", null,
                new { Id = id, ActiveFrom = activeFrom, Day = activeFrom.Date, DeviceId = TestDeviceId, Rule = newRule, Stamp = StagedStamp });
            // Literals rather than parameters, so that this query is planned with them and touches the one partition only.
            var partition = (await scratch.QueryAsync<long>($@"SELECT tableoid::bigint FROM public.""ExceptionEvents2"" WHERE ""ActiveFrom"" = '{activeFrom:yyyy-MM-dd HH:mm:ss}' AND id = '{id}';", null)).Single();
            var otherPartitions = (await scratch.QueryAsync<long>(@"SELECT COUNT(*) FROM pg_inherits WHERE inhparent = 'public.""ExceptionEvents2""'::regclass AND inhrelid::bigint <> @Partition;", null, new { Partition = partition })).Single();
            Assert.True(otherPartitions > 0, "The scratch database's ExceptionEvents2 has one partition only, so this test can't tell a pruned update from one that isn't.");
            Assert.Empty(await LockedExceptionEventRelationsAsync(scratch, partition));
            await scratch.ExecuteAsync("SET LOCAL plan_cache_mode = force_generic_plan;", null);

            Assert.Equal(1L, (await scratch.ResolveAsync(ResolveStamp)).Count);

            Assert.Empty(await LockedExceptionEventRelationsAsync(scratch, partition));
        }
    }
}
