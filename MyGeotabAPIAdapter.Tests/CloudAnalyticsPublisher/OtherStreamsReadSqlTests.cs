using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The other streams' SQL: each list as one parameter, whatever its length, with its bounds at each engine's
    /// resolution; a reference read without a partition key; a location read and its count by exact stamps; and a count
    /// that times out, split by key, its pieces added up. The engines' side is in
    /// <see cref="OtherStreamsReadDatabaseTests"/>.
    /// </summary>
    public sealed class OtherStreamsReadSqlTests
    {
        static CancellationToken Token => TestContext.Current.CancellationToken;

        static KeyRange Microsecond(DateTime key) => new(new KeyBound(key, true), new KeyBound(key.AddMicroseconds(1), false));

        [Fact]
        public void AKeyList_GoesAsOneParameter_EachKeyAMicrosecondAtTheEnginesResolution()
        {
            var id = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");
            var keys = Enumerable.Range(0, 3_000).Select(index => new ListedKey(index == 0 ? id : Guid.NewGuid(), Microsecond(At(1, 0).AddSeconds(index)))).ToList();
            var statement = ReadStatement.ForKeyList(TableDeclarations.AuditLogs2, keys, new StampRange(Stamp, Stamp));

            var sqlServer = AdapterReadSql.Build(statement, DataAccessProviderType.SQLServer);
            Assert.Equal(["keys", "s0", "s1"], sqlServer.Parameters.ParameterNames.Order());
            Assert.StartsWith("[{\"i\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"f\":\"2026-10-22T01:00:00.0000000\",\"t\":\"2026-10-22T01:00:00.0000009\"}", sqlServer.Parameters.Get<string>("keys"));
            Assert.Contains("INNER LOOP JOIN [dbo].[AuditLogs2] AS x ON x.[id] = r.[i]", sqlServer.Text);
            Assert.EndsWith("ORDER BY x.[id], x.[DateTime];", sqlServer.Text);

            var postgreSql = AdapterReadSql.Build(statement, DataAccessProviderType.PostgreSQL);
            Assert.StartsWith("[{\"i\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"f\":\"2026-10-22T01:00:00.000000\",\"t\":\"2026-10-22T01:00:00.000000\"}", postgreSql.Parameters.Get<string>("keys"));
            Assert.EndsWith("ORDER BY x.\"id\", x.\"DateTime\";", postgreSql.Text);
        }

        [Fact]
        public void OnPostgreSql_AKeyList_IsAlsoBoundedByTheLowestAndHighestKeysItsJsonHolds()
        {
            // Listed out of key order, the last key's range the lowest; the first's end falls between microseconds.
            ListedKey[] keys =
            [
                new(new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), new KeyRange(new KeyBound(At(9, 0), true), new KeyBound(At(9, 0).AddTicks(15), true))),
                new(Guid.NewGuid(), Microsecond(At(5, 0))),
                new(Guid.NewGuid(), Microsecond(At(1, 0).AddTicks(-7))),
            ];
            var statement = ReadStatement.ForKeyList(TableDeclarations.AuditLogs2, keys, new StampRange(Stamp, Stamp));

            var command = AdapterReadSql.Build(statement, DataAccessProviderType.PostgreSQL);

            Assert.EndsWith(" AND x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1 ORDER BY x.\"id\", x.\"DateTime\";", command.Text);
            Assert.Equal(["k0", "k1", "keys", "s0", "s1"], command.Parameters.ParameterNames.Order());
            Assert.Equal(At(1, 0), command.Parameters.Get<DateTime>("k0"));
            Assert.Equal(At(9, 0).AddTicks(10), command.Parameters.Get<DateTime>("k1"));
            Assert.Contains("\"f\":\"2026-10-22T01:00:00.000000\"", command.Parameters.Get<string>("keys"));
            Assert.Contains("\"t\":\"2026-10-22T09:00:00.000001\"", command.Parameters.Get<string>("keys"));
        }

        [Fact]
        public void OnPostgreSql_AKeyListAcrossAMonthsEnd_KeepsTheExactBoundsOfItsKeys()
        {
            // Unlike device ranges, whose bounds are whole months, a key list's bounds are its lowest and highest keys.
            var low = new DateTime(2026, 9, 30, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_990);
            var high = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
            var statement = ReadStatement.ForKeyList(TableDeclarations.AuditLogs2, [new ListedKey(Guid.NewGuid(), Microsecond(high)), new ListedKey(Guid.NewGuid(), Microsecond(low))], new StampRange(Stamp, Stamp));

            var command = AdapterReadSql.Build(statement, DataAccessProviderType.PostgreSQL);

            Assert.EndsWith(" AND x.\"DateTime\" >= @k0 AND x.\"DateTime\" <= @k1 ORDER BY x.\"id\", x.\"DateTime\";", command.Text);
            Assert.Equal(low, command.Parameters.Get<DateTime>("k0"));
            Assert.Equal(high, command.Parameters.Get<DateTime>("k1"));
        }

        [Fact]
        public void OnSqlServer_AKeyList_KeepsItsTextAsItWas()
        {
            var statement = ReadStatement.ForKeyList(TableDeclarations.AuditLogs2, [new ListedKey(new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), KeyRange.Closed(At(1, 0), At(1, 0))), new ListedKey(new Guid("1f8fad5b-d9cb-469f-a165-70867728950e"), KeyRange.Closed(At(5, 0), At(5, 0)))], new StampRange(Stamp, Stamp));

            var command = AdapterReadSql.Build(statement, DataAccessProviderType.SQLServer);

            Assert.Equal("SELECT x.[id], x.[GeotabId], x.[Comment], x.[DateTime], x.[Name], x.[UserName], x.[Version], x.[RecordCreationTimeUtc] FROM OPENJSON(@keys) WITH ([i] uniqueidentifier '$.i', [f] datetime2(7) '$.f', [t] datetime2(7) '$.t') AS r INNER LOOP JOIN [dbo].[AuditLogs2] AS x ON x.[id] = r.[i] AND x.[DateTime] >= r.[f] AND x.[DateTime] <= r.[t] WHERE x.[RecordCreationTimeUtc] >= @s0 AND x.[RecordCreationTimeUtc] <= @s1 ORDER BY x.[id], x.[DateTime];", command.Text);
            Assert.Equal(["keys", "s0", "s1"], command.Parameters.ParameterNames.Order());
        }

        [Fact]
        public void AReferenceStatement_GoesAsOneParameterOfRanges_WithoutAPartitionKey()
        {
            var statement = ReadStatement.ForReference(TableDeclarations.Devices2, [new StampRange(Stamp.AddSeconds(-100), Stamp.AddSeconds(-90)), new StampRange(Stamp.AddTicks(5), Stamp.AddSeconds(6).AddTicks(5))]);

            var postgreSql = AdapterReadSql.Build(statement, DataAccessProviderType.PostgreSQL);
            Assert.Equal(["ranges"], postgreSql.Parameters.ParameterNames);
            Assert.Equal("[{\"f\":\"2026-10-22T11:58:20.000000\",\"t\":\"2026-10-22T11:58:30.000000\"},{\"f\":\"2026-10-22T12:00:00.000001\",\"t\":\"2026-10-22T12:00:06.000000\"}]", postgreSql.Parameters.Get<string>("ranges"));
            Assert.EndsWith("ORDER BY x.\"id\";", postgreSql.Text);

            var sqlServer = AdapterReadSql.Build(statement, DataAccessProviderType.SQLServer);
            Assert.Contains("\"f\":\"2026-10-22T12:00:00.0000005\",\"t\":\"2026-10-22T12:00:06.0000005\"", sqlServer.Parameters.Get<string>("ranges"));
            Assert.Contains("INNER LOOP JOIN [dbo].[Devices2] AS x ON x.[RecordLastChangedUtc] >= r.[f]", sqlServer.Text);
        }

        [Theory]
        [InlineData(DataAccessProviderType.PostgreSQL, "x.\"LongLatProcessed\" = true", "count(*)")]
        [InlineData(DataAccessProviderType.SQLServer, "x.[LongLatProcessed] = 1", "COUNT_BIG(*)")]
        public void ALocationStatementAndItsCount_TakeTheirStampsAsOneParameter_WhateverTheirNumber(DataAccessProviderType engine, string processed, string countRows)
        {
            var stamps = Enumerable.Range(0, 2_500).Select(index => Stamp.AddMilliseconds(index)).ToList();
            var keys = KeyRange.Closed(At(7, 0), At(7, 45));
            var table = TableDeclarations.StatusDataLocations2;

            var read = AdapterReadSql.Build(ReadStatement.ForLocation(table, keys, stamps), engine);
            Assert.Equal(["k0", "k1", "stamps"], read.Parameters.ParameterNames.Order());
            Assert.Contains(processed, read.Text);
            Assert.Equal(2_500, read.Parameters.Get<string>("stamps").Split("\"v\"").Length - 1);

            var count = AdapterReadSql.BuildCount(new LocationCountStatement(table, keys, stamps), engine);
            Assert.Equal(["k0", "k1", "stamps"], count.Parameters.ParameterNames.Order());
            Assert.Contains(processed, count.Text);
            Assert.StartsWith("SELECT x.", count.Text);
            Assert.Contains(countRows, count.Text);
            Assert.EndsWith("RecordLastChangedUtc" + (engine == DataAccessProviderType.SQLServer ? "];" : "\";"), count.Text);
        }

        [Fact]
        public async Task ACountThatTimesOut_IsSplitByKey_AndItsPiecesAddUp()
        {
            var table = TableDeclarations.StatusDataLocations2;
            var stamps = new[] { Stamp, Stamp.AddSeconds(1) };
            var tables = new InMemoryAdapterTables();
            for (var minute = 0; minute < 120; minute++)
            {
                tables.Add("StatusDataLocations2", new Dictionary<string, object> { ["id"] = (long)minute, ["DateTime"] = At(8, 0).AddMinutes(minute), ["RecordLastChangedUtc"] = stamps[minute % 2], ["LongLatProcessed"] = true });
            }
            var whole = new LocationCountStatement(table, KeyRange.Closed(At(8, 0), At(10, 0)), stamps);
            var attempted = new List<LocationCountStatement>();
            Task<CountAttempt> AttemptAsync(LocationCountStatement count, CancellationToken cancellationToken)
            {
                attempted.Add(count);
                var wide = count.Keys.To.Value.Value - count.Keys.From.Value.Value > TimeSpan.FromMinutes(31);
                return Task.FromResult(wide
                    ? new CountAttempt(null, ExceptionDispatchInfo.Capture(new TimeoutException("Too wide.")))
                    : new CountAttempt(tables.Count(count), null));
            }

            var totals = await AdapterRowReader.CountStatementsAsync(whole, AttemptAsync, Token);

            Assert.Equal(tables.Count(whole), totals);
            Assert.Equal(new Dictionary<DateTime, long> { [stamps[0]] = 60, [stamps[1]] = 60 }, totals);
            // The whole, its two halves, and their four quarters.
            Assert.Equal(7, attempted.Count);

            var narrow = new LocationCountStatement(table, KeyRange.Closed(At(8, 0), At(8, 1)), stamps);
            Task<CountAttempt> AlwaysTimesOutAsync(LocationCountStatement count, CancellationToken cancellationToken) => Task.FromResult(new CountAttempt(null, ExceptionDispatchInfo.Capture(new TimeoutException("Locked."))));
            Assert.Equal("Locked.", (await Assert.ThrowsAsync<TimeoutException>(() => AdapterRowReader.CountStatementsAsync(narrow, AlwaysTimesOutAsync, Token))).Message);
        }
    }
}
