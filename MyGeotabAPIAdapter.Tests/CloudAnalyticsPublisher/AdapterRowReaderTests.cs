using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The row reader's resumes and splits, driven by attempts that time out where a script says, against the plan's rows
    /// in memory; how a timeout is told from other failures; and the bounds and parameters of the SQL. The engines' side is
    /// in <see cref="AdapterRowReaderDatabaseTests"/>.
    /// </summary>
    public sealed class AdapterRowReaderTests
    {
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static (InMemoryAdapterTables Tables, IReadOnlyList<ReadStatement> Statements) Scenario()
        {
            var (rows, entries, _) = ReadPlanScenario.Build(device => device, 1000);
            var tables = new InMemoryAdapterTables();
            foreach (var row in rows)
            {
                tables.Add("LogRecords2", row);
            }
            return (tables, ReadPlanner.PlanInsertOnlyFeed(Table, GcapStreamCatalog.GetByTableName("LogRecords2"), entries).Statements);
        }

        static async Task<(List<long> Ids, RowReadSummary Summary)> ReadAsync(ReadStatement statement, Func<ReadStatement, int, Action<DbDataReader, OrderKey>, CancellationToken, Task<ReadAttempt>> attempts)
        {
            var ids = new List<long>();
            var summary = await AdapterRowReader.ReadStatementsAsync(statement, (row, _) => ids.Add(row.GetInt64(row.GetOrdinal("id"))), attempts, UuidOrder.PostgreSql, Token);
            return (ids, summary);
        }

        [Fact]
        public async Task TimeoutsAfterRowsAndBeforeAny_StillPassEveryRowOnce_InTheStatementsOrder()
        {
            var (tables, statements) = Scenario();
            var devices = statements[^1];
            Assert.Equal(ReadShape.DeviceRanges, devices.Shape);
            foreach (var statement in statements)
            {
                var attempted = new List<ReadStatement>();
                var (ids, summary) = await ReadAsync(statement, FakeAdapterRowReader.Attempts(tables, number => number switch { 1 => 2, 2 => 0, 3 => 1, _ => null }, attempted));
                Assert.Equal(tables.Read(statement).Select(row => (long)row["id"]), ids);
                Assert.Equal(ids.Count, summary.Rows);
                Assert.Equal(attempted.Count, summary.Attempts);
            }

            // The device ranges: device 3's two rows, then a timeout; the rest split, device 3's half now empty, device 4's
            // half timing out after its first row, then read on.
            var deviceAttempts = new List<ReadStatement>();
            var (deviceIds, deviceSummary) = await ReadAsync(devices, FakeAdapterRowReader.Attempts(tables, number => number switch { 1 => 2, 2 => 0, 4 => 1, _ => null }, deviceAttempts));
            Assert.Equal(tables.Read(devices).Select(row => (long)row["id"]), deviceIds);
            Assert.Equal(new RowReadSummary(4, 5, 2, 1), deviceSummary);
            Assert.Null(deviceAttempts[0].After);
            Assert.Equal(3L, deviceAttempts[1].After.Values[0]);
            Assert.Equal([3L], deviceAttempts[2].DeviceRanges.Select(range => range.DeviceId));
            Assert.Equal([4L, 4L], deviceAttempts[3].DeviceRanges.Select(range => range.DeviceId));
            Assert.Equal(4L, deviceAttempts[4].After.Values[0]);
        }

        [Fact]
        public async Task AStatementThatKeepsTimingOutBeforeAnyRow_IsSplitDownToAMinute_ThenFailsWithItsTimeout()
        {
            var (tables, _) = Scenario();
            var attempted = new List<ReadStatement>();
            var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(10, 0), At(10, 4)), null);
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() => ReadAsync(statement, FakeAdapterRowReader.Attempts(tables, _ => 0, attempted)));
            Assert.Equal("Attempt 3 timed out.", timeout.Message);
            Assert.Equal(
                [
                    KeyRange.Closed(At(10, 0), At(10, 4)),
                    new KeyRange(new KeyBound(At(10, 0), true), new KeyBound(At(10, 2), false)),
                    new KeyRange(new KeyBound(At(10, 0), true), new KeyBound(At(10, 1), false)),
                ],
                attempted.Select(attempt => attempt.Keys));
        }

        [Fact]
        public async Task ACancelledRead_StopsBeforeItsNextAttempt()
        {
            var (tables, statements) = Scenario();
            using var cancellation = new CancellationTokenSource();
            var attempted = new List<ReadStatement>();
            var attempts = FakeAdapterRowReader.Attempts(tables, _ => 1, attempted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AdapterRowReader.ReadStatementsAsync(statements[^1], (_, _) => cancellation.Cancel(), attempts, UuidOrder.PostgreSql, cancellation.Token));
            Assert.Single(attempted);
        }

        [Fact]
        public void AStatementTimeout_IsToldFromALockTimeout_AndFromTheOtherEnginesCodes()
        {
            var statementTimeout = new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled);
            var lockTimeout = new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);
            Assert.True(AdapterRowReader.IsStatementTimeout(statementTimeout, DataAccessProviderType.PostgreSQL));
            Assert.True(AdapterRowReader.IsStatementTimeout(new InvalidOperationException("wrapped", statementTimeout), DataAccessProviderType.PostgreSQL));
            Assert.True(AdapterRowReader.IsStatementTimeout(new NpgsqlException("Exception while reading from stream", new TimeoutException()), DataAccessProviderType.PostgreSQL));
            Assert.False(AdapterRowReader.IsStatementTimeout(lockTimeout, DataAccessProviderType.PostgreSQL));
            Assert.False(AdapterRowReader.IsStatementTimeout(new TimeoutException(), DataAccessProviderType.PostgreSQL));
            Assert.False(AdapterRowReader.IsStatementTimeout(statementTimeout, DataAccessProviderType.SQLServer));
        }

        [Fact]
        public void Bounds_BecomeInclusiveAtEachEnginesResolution()
        {
            var ten = At(10, 0);
            (long Resolution, DateTime Low, DateTime High)[] cases = [(1, ten.AddTicks(1), ten.AddTicks(-1)), (10, ten.AddTicks(10), ten.AddTicks(-10))];
            foreach (var (resolution, low, high) in cases)
            {
                Assert.Equal(low, AdapterReadSql.Lowest(new KeyBound(ten, false), resolution));
                Assert.Equal(high, AdapterReadSql.Highest(new KeyBound(ten, false), resolution));
                Assert.Equal(ten, AdapterReadSql.Lowest(new KeyBound(ten, true), resolution));
                Assert.Equal(ten, AdapterReadSql.Highest(new KeyBound(ten, true), resolution));
            }

            // A bound between microseconds, on PostgreSQL: the next and the previous whole microsecond.
            var between = ten.AddTicks(5);
            Assert.Equal(ten.AddTicks(10), AdapterReadSql.Lowest(new KeyBound(between, true), 10));
            Assert.Equal(ten.AddTicks(10), AdapterReadSql.Lowest(new KeyBound(between, false), 10));
            Assert.Equal(ten, AdapterReadSql.Highest(new KeyBound(between, true), 10));
            Assert.Equal(ten, AdapterReadSql.Highest(new KeyBound(between, false), 10));

            var window = AdapterReadSql.Build(ReadStatement.ForWindow(Table, new KeyRange(new KeyBound(ten, false), new KeyBound(At(11, 0), false)), null), DataAccessProviderType.SQLServer);
            Assert.Equal(ten.AddTicks(1), window.Parameters.Get<DateTime>("k0"));
            Assert.Equal(At(11, 0).AddTicks(-1), window.Parameters.Get<DateTime>("k1"));
            Assert.Equal(DateTimeKind.Unspecified, window.Parameters.Get<DateTime>("k1").Kind);
        }

        [Fact]
        public void DeviceRanges_GoAsOneParameter_WhateverTheirNumber_LessTheDevicesOutsideTheOrderBounds()
        {
            var ranges = Enumerable.Range(1, 5_000).Select(device => new DeviceKeyRange(device, KeyRange.Closed(At(1, 0), At(2, 0)))).ToList();
            var statement = ReadStatement.ForDeviceRanges(Table, ranges, new StampRange(Stamp, Stamp));
            foreach (var providerType in new[] { DataAccessProviderType.PostgreSQL, DataAccessProviderType.SQLServer })
            {
                var command = AdapterReadSql.Build(statement, providerType);
                Assert.Equal(providerType == DataAccessProviderType.PostgreSQL ? new[] { "k0", "k1", "ranges", "s0", "s1" } : new[] { "ranges", "s0", "s1" }, command.Parameters.ParameterNames.Order());
                Assert.Equal(5_000, command.Parameters.Get<string>("ranges").Split("\"d\":").Length - 1);
            }

            var bounded = statement with { After = new OrderKey([2_500L, At(1, 30), 7L]), Through = new OrderKey([2_600L, At(1, 30), 9L]) };
            var json = AdapterReadSql.Build(bounded, DataAccessProviderType.PostgreSQL).Parameters.Get<string>("ranges");
            Assert.StartsWith("[{\"d\":2500,\"f\":\"2026-10-22T01:00:00.000000\",\"t\":\"2026-10-22T02:00:00.000000\"}", json);
            Assert.EndsWith("{\"d\":2600,\"f\":\"2026-10-22T01:00:00.000000\",\"t\":\"2026-10-22T02:00:00.000000\"}]", json);
            Assert.Equal(101, json.Split("\"d\":").Length - 1);
            Assert.Contains("\"t\":\"2026-10-22T02:00:00.0000000\"", AdapterReadSql.Build(bounded, DataAccessProviderType.SQLServer).Parameters.Get<string>("ranges"));

            var open = ReadStatement.ForDeviceRanges(Table, [new DeviceKeyRange(1, new KeyRange(new KeyBound(At(1, 0), true), null))], null);
            Assert.Throws<ArgumentException>(() => AdapterReadSql.Build(open, DataAccessProviderType.SQLServer));
        }

        [Fact]
        public void OnPostgreSql_DeviceRanges_AreAlsoBoundedByTheWholeMonthsTheirJsonsKeysReach()
        {
            // Devices 1 and 4 fall outside the order bounds, so neither their ranges nor their keys count: their months,
            // September and December, stay outside the bounds. Device 2's ends fall between microseconds, so its JSON holds
            // them rounded inward; the bounds are the whole month of the keys written.
            DeviceKeyRange[] ranges =
            [
                new(1, KeyRange.Closed(Day.AddDays(-40), Day.AddDays(-39))),
                new(2, new KeyRange(new KeyBound(At(1, 0).AddTicks(5), true), new KeyBound(At(4, 0), false))),
                new(3, KeyRange.Closed(At(2, 0), At(3, 0))),
                new(4, KeyRange.Closed(At(5, 0), Day.AddDays(40))),
            ];
            var statement = ReadStatement.ForDeviceRanges(Table, ranges, new StampRange(Stamp, Stamp)) with { After = new OrderKey([2L, At(1, 30), 7L]), Through = new OrderKey([3L, At(2, 30), 9L]) };

            var command = AdapterReadSql.Build(statement, DataAccessProviderType.PostgreSQL);

            Assert.EndsWith(" AND x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1 ORDER BY x.\"DeviceId\", x.\"DateTime\", x.\"id\";", command.Text);
            Assert.Equal(new DateTime(2026, 10, 1), command.Parameters.Get<DateTime>("k0"));
            Assert.Equal(new DateTime(2026, 11, 1).AddTicks(-10), command.Parameters.Get<DateTime>("k1"));
            Assert.Equal("[{\"d\":2,\"f\":\"2026-10-22T01:00:00.000001\",\"t\":\"2026-10-22T03:59:59.999999\"},{\"d\":3,\"f\":\"2026-10-22T02:00:00.000000\",\"t\":\"2026-10-22T03:00:00.000000\"}]", command.Parameters.Get<string>("ranges"));

            // No device within the order bounds: no range, and no bound either.
            var none = AdapterReadSql.Build(statement with { After = new OrderKey([5L, At(1, 30), 7L]), Through = null }, DataAccessProviderType.PostgreSQL);
            Assert.Equal("[]", none.Parameters.Get<string>("ranges"));
            Assert.DoesNotContain("k0", none.Parameters.ParameterNames);
            Assert.DoesNotContain("@k0", none.Text);
        }

        [Theory]
        // Across a month's end: from the lowest key's month's first instant to the highest key's month's last microsecond.
        [InlineData("2026-09-30T23:00:00", "2026-10-01T01:00:00", "2026-11-15T00:00:00", "2026-11-15T01:00:00", false, "2026-09-01T00:00:00", "2026-11-30T23:59:59.999999")]
        // A month's first and last microsecond: that month alone.
        [InlineData("2026-10-01T00:00:00", "2026-10-01T00:00:00", "2026-10-31T23:59:59.999999", "2026-10-31T23:59:59.999999", false, "2026-10-01T00:00:00", "2026-10-31T23:59:59.999999")]
        // A microsecond either side of that month: the months before and after it too.
        [InlineData("2026-09-30T23:59:59.999999", "2026-09-30T23:59:59.999999", "2026-11-01T00:00:00", "2026-11-01T00:00:00", false, "2026-09-01T00:00:00", "2026-11-30T23:59:59.999999")]
        // Across a year's end.
        [InlineData("2025-12-31T23:59:59.999999", "2025-12-31T23:59:59.999999", "2026-01-01T00:00:00", "2026-01-01T00:00:00", false, "2025-12-01T00:00:00", "2026-01-31T23:59:59.999999")]
        // A range open at the next month's first instant: its JSON ends the microsecond before, so its month isn't reached.
        [InlineData("2026-10-05T00:00:00", "2026-10-06T00:00:00", "2026-10-20T00:00:00", "2026-11-01T00:00:00", true, "2026-10-01T00:00:00", "2026-10-31T23:59:59.999999")]
        // The last month a DateTime holds: its last microsecond, with no month after it.
        [InlineData("2026-10-05T00:00:00", "2026-10-06T00:00:00", "9999-12-01T00:00:00", "9999-12-31T00:00:00", false, "2026-10-01T00:00:00", "9999-12-31T23:59:59.999999")]
        public void OnPostgreSql_DeviceRanges_AreBoundedByWholeCalendarMonths(string firstFrom, string firstTo, string secondFrom, string secondTo, bool secondToIsOpen, string expectedLow, string expectedHigh)
        {
            static DateTime Utc(string value) => DateTime.SpecifyKind(DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), DateTimeKind.Utc);
            DeviceKeyRange[] ranges =
            [
                new(1, KeyRange.Closed(Utc(firstFrom), Utc(firstTo))),
                new(2, new KeyRange(new KeyBound(Utc(secondFrom), true), new KeyBound(Utc(secondTo), secondToIsOpen == false))),
            ];

            var command = AdapterReadSql.Build(ReadStatement.ForDeviceRanges(Table, ranges, new StampRange(Stamp, Stamp)), DataAccessProviderType.PostgreSQL);

            Assert.EndsWith(" AND x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1 ORDER BY x.\"DeviceId\", x.\"DateTime\", x.\"id\";", command.Text);
            Assert.Equal(Utc(expectedLow), command.Parameters.Get<DateTime>("k0"));
            Assert.Equal(Utc(expectedHigh), command.Parameters.Get<DateTime>("k1"));
        }

        [Fact]
        public void OnSqlServer_DeviceRanges_KeepTheirTextAsItWas()
        {
            var statement = ReadStatement.ForDeviceRanges(Table, [new DeviceKeyRange(1, KeyRange.Closed(At(1, 0), At(2, 0))), new DeviceKeyRange(2, KeyRange.Closed(At(3, 0), At(4, 0)))], new StampRange(Stamp, Stamp)) with { After = new OrderKey([1L, At(1, 30), 7L]) };

            var command = AdapterReadSql.Build(statement, DataAccessProviderType.SQLServer);

            Assert.Equal("SELECT x.[id], x.[GeotabId], x.[DateTime], x.[DeviceId], x.[Latitude], x.[Longitude], x.[Speed], x.[RecordCreationTimeUtc] FROM OPENJSON(@ranges) WITH ([d] bigint '$.d', [f] datetime2(7) '$.f', [t] datetime2(7) '$.t') AS r INNER LOOP JOIN [dbo].[LogRecords2] AS x WITH (FORCESEEK) ON x.[DeviceId] = r.[d] AND x.[DateTime] >= r.[f] AND x.[DateTime] <= r.[t] WHERE x.[RecordCreationTimeUtc] >= @s0 AND x.[RecordCreationTimeUtc] <= @s1 AND x.[DeviceId] >= @a0 AND (x.[DeviceId] > @a0 OR (x.[DeviceId] = @a0 AND (x.[DateTime] > @a1 OR (x.[DateTime] = @a1 AND x.[id] > @a2)))) ORDER BY x.[DeviceId], x.[DateTime], x.[id];", command.Text);
            Assert.Equal(["a0", "a1", "a2", "ranges", "s0", "s1"], command.Parameters.ParameterNames.Order());
        }
    }
}
