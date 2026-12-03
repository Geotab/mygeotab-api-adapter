using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// A run's reads against each engine.
    /// <list type="bullet">
    /// <item>Every partitioned table's boundaries, as the publisher reads them, are its partitions', one interval apart, the
    /// first partition holding the adapter's earliest date; SQL Server's publisher user sees what the admin sees, and
    /// PostgreSQL's read the same whatever the session's date style.</item>
    /// <item>A test's own table, partitioned weekly or daily with one boundary at a fraction of a second, a heap or
    /// clustered on SQL Server, reads back exactly.</item>
    /// <item>Each page of LogRecords2 and AuditLogs2, in the engine's paging key, from each resume point, to each end and
    /// under each limit, returns the fake's rows in the fake's order: rows at a boundary, a tick and a microsecond either
    /// side, ties on the key, before the first boundary and past the last; uuids that sort apart on the two engines.</item>
    /// <item>A run read from the database writes the chunks, and leaves the progress, of a run read from the fake.</item>
    /// <item>So does a purge summary's repair of LogRecords2, across a partition boundary, within its stamps: rows at the
    /// ends of its window and its stamps, a tick and a microsecond outside them. Each of its chunks built again from its
    /// bounds, and each of its slices' pages, whole, under limits and from each row, returns the fake's rows.</item>
    /// </list>
    /// Rows go in under test-only ids and are deleted afterwards; the test's table is dropped. Opt-in: see
    /// <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class RunReadingDatabaseTests
    {
        const string PublisherPrincipal = "geotabpublisher_client";
        const string TestTable = "GcapRunPeriodsTest";

        static CancellationToken Token => TestContext.Current.CancellationToken;

        static IEnumerable<TableDeclaration> Partitioned => TableDeclarations.All.Where(table => table.PartitionKey != null);

        static async Task<SourceStateReader> CreateSourceReaderAsync(string provider, string postgreSqlDateStyle = null)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "SQLServer" ? null : PublisherPrincipal, postgreSqlDateStyle: postgreSqlDateStyle, sqlServerUser: provider == "SQLServer" ? PublisherPrincipal : null);
            var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
            gate.Open();
            return new SourceStateReader(context, gate);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryPartitionedTablesBoundaries_AreItsPartitions_OneIntervalApart(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var reader = await CreateSourceReaderAsync(provider);
            var interval = await reader.ReadPartitionIntervalAsync(Token);
            Assert.NotNull(interval);
            var earliest = DbParameters.AsUtc(await admin.ExecuteScalarAsync<DateTime>(new CommandDefinition(provider == "PostgreSQL"
                ? "SELECT \"InitialMinDateTimeUTC\" FROM public.\"DBPartitionInfo2\" ORDER BY \"id\" DESC LIMIT 1;"
                : "SELECT TOP (1) [InitialMinDateTimeUTC] FROM [dbo].[DBPartitionInfo2] ORDER BY [id] DESC;", cancellationToken: Token)));
            foreach (var table in Partitioned)
            {
                var boundaries = await reader.ReadPartitionBoundariesAsync(table.TableName, Token);
                // From other catalog views: on PostgreSQL one more than the ranged partitions, the DEFAULT aside; on
                // SQL Server one fewer than the partitions.
                var expected = provider == "PostgreSQL"
                    ? await admin.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT (SELECT COUNT(*) FROM pg_partition_tree(to_regclass(@Name)) WHERE level = 1) - " +
                        "(SELECT CASE WHEN partdefid <> 0 THEN 1 ELSE 0 END FROM pg_catalog.pg_partitioned_table WHERE partrelid = to_regclass(@Name)) + 1;",
                        new { Name = $"public.\"{table.TableName}\"" }, cancellationToken: Token))
                    : await admin.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT pf.fanout - 1 FROM sys.indexes AS i INNER JOIN sys.partition_schemes AS ps ON ps.data_space_id = i.data_space_id " +
                        "INNER JOIN sys.partition_functions AS pf ON pf.function_id = ps.function_id WHERE i.[object_id] = OBJECT_ID(@Name) AND i.index_id IN (0, 1);",
                        new { Name = $"[dbo].[{table.TableName}]" }, cancellationToken: Token));
                Assert.True(expected >= 2, $"{table.TableName} has {expected} boundaries in the catalog.");
                Assert.Equal(expected, boundaries.Count);
                Assert.Equal(boundaries.Order(), boundaries);
                Assert.Equal(boundaries.Count, boundaries.Distinct().Count());
                Assert.All(boundaries, boundary => Assert.Equal(DateTimeKind.Utc, boundary.Kind));
                Assert.Empty(ExportPeriods.Irregular(boundaries, interval));
                Assert.InRange(earliest, boundaries[0], boundaries[1].AddTicks(-1));
            }
        }

        [Fact]
        public async Task OnSqlServer_ThePublishersUser_SeesTheBoundariesTheAdminDoes()
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            var reader = await CreateSourceReaderAsync("SQLServer");
            foreach (var table in Partitioned)
            {
                var asAdmin = await reader.ReadPartitionBoundariesAsync(table.TableName, Token);
                await admin.ExecuteAsync(new CommandDefinition($"EXECUTE AS USER = N'{PublisherPrincipal}';", cancellationToken: Token));
                List<DateTime> asPublisher;
                try
                {
                    var values = await admin.QueryAsync<DateTime>(new CommandDefinition(SourceStateReader.SqlServerPartitionBoundaries, new { TableName = $"[dbo].[{table.TableName}]" }, cancellationToken: Token));
                    asPublisher = values.Select(DbParameters.AsUtc).Distinct().Order().ToList();
                }
                finally
                {
                    await admin.ExecuteAsync(new CommandDefinition("REVERT;", cancellationToken: CancellationToken.None));
                }
                Assert.NotEmpty(asPublisher);
                Assert.Equal(asAdmin, asPublisher);
            }
        }

        [Theory]
        [InlineData("SQL,DMY")]
        [InlineData("Postgres,MDY")]
        [InlineData("German")]
        public async Task OnPostgreSql_TheBoundariesReadTheSame_WhateverTheSessionsDateStyle(string dateStyle)
        {
            var expected = await (await CreateSourceReaderAsync("PostgreSQL")).ReadPartitionBoundariesAsync("LogRecords2", Token);

            // The session has the style: the catalog gives it the bounds in another format than ISO's.
            var options = $"-c role={PublisherPrincipal} -c DateStyle={dateStyle}";
            await using (var session = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(GcapDatabaseTestSupport.ConnectionStringOrSkip("PostgreSQL")) { Options = options }.ConnectionString))
            {
                await session.OpenAsync(Token);
                var bound = await session.ExecuteScalarAsync<string>(new CommandDefinition(
                    "SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_catalog.pg_inherits AS i INNER JOIN pg_catalog.pg_class AS c ON c.oid = i.inhrelid " +
                    "WHERE i.inhparent = to_regclass('public.\"LogRecords2\"') AND pg_get_expr(c.relpartbound, c.oid) <> 'DEFAULT' LIMIT 1;", cancellationToken: Token));
                Assert.StartsWith("FOR VALUES FROM ('", bound);
                Assert.DoesNotMatch(@"^FOR VALUES FROM \('\d{4}-\d{2}-\d{2} ", bound);
            }

            var reader = await CreateSourceReaderAsync("PostgreSQL", dateStyle);
            Assert.Equal(expected, await reader.ReadPartitionBoundariesAsync("LogRecords2", Token));
        }

        [Theory]
        [InlineData("PostgreSQL", "weekly")]
        [InlineData("PostgreSQL", "daily")]
        [InlineData("SQLServer", "weekly")]
        [InlineData("SQLServer", "daily")]
        public async Task ATablePartitionedWeeklyOrDaily_ToAFractionOfASecond_ReadsBackExactly(string provider, string interval)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var step = interval == "weekly" ? TimeSpan.FromDays(7) : TimeSpan.FromDays(1);
            var regular = Enumerable.Range(0, 4).Select(index => new DateTime(2025, 1, 6, 0, 0, 0, DateTimeKind.Utc) + step * index).ToList();
            // PostgreSQL keeps microseconds; SQL Server's datetime2, ticks.
            var fraction = regular[^1].AddHours(12).AddTicks(provider == "PostgreSQL" ? 1_234_560 : 1_234_567);
            var expected = regular.Append(fraction).ToList();
            try
            {
                await DropTestTableAsync(admin, provider);
                // A heap on SQL Server when daily, its partition scheme on index 0; clustered when weekly, on index 1.
                foreach (var statement in CreateTestTable(provider, expected, clustered: interval == "weekly"))
                {
                    await admin.ExecuteAsync(new CommandDefinition(statement, cancellationToken: Token));
                }
                var reader = await CreateSourceReaderAsync(provider);
                var boundaries = await reader.ReadPartitionBoundariesAsync(TestTable, Token);
                Assert.Equal(expected.Select(boundary => boundary.Ticks), boundaries.Select(boundary => boundary.Ticks));
                Assert.All(boundaries, boundary => Assert.Equal(DateTimeKind.Utc, boundary.Kind));
                Assert.Equal([(regular[^1], fraction)], ExportPeriods.Irregular(boundaries, interval));
                Assert.Empty(await reader.ReadPartitionBoundariesAsync("Devices2", Token));
            }
            finally
            {
                await DropTestTableAsync(admin, provider);
            }
        }

        static string Literal(DateTime value, char separator) =>
            value.ToString($"yyyy-MM-dd'{separator}'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.');

        static IEnumerable<string> CreateTestTable(string provider, IReadOnlyList<DateTime> boundaries, bool clustered)
        {
            if (provider == "PostgreSQL")
            {
                yield return $"CREATE TABLE public.\"{TestTable}\" (\"DateTime\" timestamp without time zone NOT NULL, \"id\" bigint NOT NULL) PARTITION BY RANGE (\"DateTime\");";
                for (var index = 1; index < boundaries.Count; index++)
                {
                    yield return $"CREATE TABLE public.\"{TestTable}_{index}\" PARTITION OF public.\"{TestTable}\" FOR VALUES FROM ('{Literal(boundaries[index - 1], ' ')}') TO ('{Literal(boundaries[index], ' ')}');";
                }
                yield return $"CREATE TABLE public.\"{TestTable}_default\" PARTITION OF public.\"{TestTable}\" DEFAULT;";
                yield break;
            }
            yield return $"CREATE PARTITION FUNCTION [{TestTable}Function] (datetime2(7)) AS RANGE RIGHT FOR VALUES ({string.Join(", ", boundaries.Select(boundary => $"'{Literal(boundary, 'T')}'"))});";
            yield return $"CREATE PARTITION SCHEME [{TestTable}Scheme] AS PARTITION [{TestTable}Function] ALL TO ([PRIMARY]);";
            var key = clustered ? $", CONSTRAINT [PK_{TestTable}] PRIMARY KEY CLUSTERED ([DateTime], [id])" : string.Empty;
            yield return $"CREATE TABLE [dbo].[{TestTable}] ([DateTime] datetime2(7) NOT NULL, [id] bigint NOT NULL{key}) ON [{TestTable}Scheme]([DateTime]);";
        }

        static async Task DropTestTableAsync(DbConnection admin, string provider)
        {
            var text = provider == "PostgreSQL"
                ? $"DROP TABLE IF EXISTS public.\"{TestTable}\";"
                : $"IF OBJECT_ID(N'[dbo].[{TestTable}]') IS NOT NULL DROP TABLE [dbo].[{TestTable}]; " +
                  $"IF EXISTS (SELECT 1 FROM sys.partition_schemes WHERE [name] = N'{TestTable}Scheme') DROP PARTITION SCHEME [{TestTable}Scheme]; " +
                  $"IF EXISTS (SELECT 1 FROM sys.partition_functions WHERE [name] = N'{TestTable}Function') DROP PARTITION FUNCTION [{TestTable}Function];";
            await admin.ExecuteAsync(new CommandDefinition(text, cancellationToken: CancellationToken.None));
        }

        // Keys about a boundary in the middle and the next: a tick and a microsecond either side, at it twice, ties an
        // hour in; and before the first boundary and past the last.
        static IReadOnlyList<DateTime> Keys(IReadOnlyList<DateTime> boundaries)
        {
            var boundary = boundaries[boundaries.Count / 2];
            var next = boundaries[boundaries.Count / 2 + 1];
            return
            [
                boundaries[0].AddDays(-200),
                boundary.AddTicks(-10), boundary.AddTicks(-1), boundary, boundary, boundary.AddTicks(1), boundary.AddTicks(10),
                boundary.AddHours(1), boundary.AddHours(1), boundary.AddHours(1),
                next.AddTicks(-10), next,
                boundaries[^1].AddDays(400),
            ];
        }

        // Uuids whose first byte falls as their last six rise: PostgreSQL compares the bytes in order, SQL Server the
        // last six first, so the two engines page them in opposite orders.
        static Guid AuditId(int index) => Guid.Parse($"{200 - index:x2}000000-0000-4000-8000-{index + 1:x12}");

        static async Task<(InMemoryAdapterTables Tables, IReadOnlyList<DateTime> LogRecordBoundaries, IReadOnlyList<DateTime> AuditLogBoundaries)> SeedAsync(DbConnection admin, string provider)
        {
            await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            var reader = await CreateSourceReaderAsync(provider);
            var logRecordBoundaries = await reader.ReadPartitionBoundariesAsync("LogRecords2", Token);
            var auditLogBoundaries = await reader.ReadPartitionBoundariesAsync("AuditLogs2", Token);
            var keys = Keys(logRecordBoundaries);
            // Ids against the keys' order, so SQL Server's id paging reads another order than PostgreSQL's.
            await AdapterTablesDatabaseSupport.SeedAsync(admin, provider, keys.Select((key, index) => LogRecord(FirstRowId + index * 7 % keys.Count, Device(1 + index % DeviceCount), key, Stamp)));
            var auditKeys = Keys(auditLogBoundaries);
            for (var index = 0; index < auditKeys.Count; index++)
            {
                await OtherTablesDatabaseSupport.InsertAsync(admin, provider, "AuditLogs2", new Dictionary<string, object>
                {
                    ["id"] = AuditId(index),
                    ["GeotabId"] = $"{OtherTablesDatabaseSupport.GeotabIdPrefix}-run-{index}",
                    ["DateTime"] = auditKeys[index],
                    ["RecordCreationTimeUtc"] = Stamp,
                });
            }

            // Every row of the two tables as the engine stored them, so a page, which reads the period's every row, finds
            // the same rows on both sides.
            var stored = new InMemoryAdapterTables(UuidOrder.For(GcapDatabaseTestSupport.ProviderType(provider)));
            foreach (var declaration in new[] { TableDeclarations.LogRecords2, TableDeclarations.AuditLogs2 })
            {
                var select = $"SELECT {string.Join(", ", declaration.Columns.Select(column => Quote(provider, column.Name)))} FROM {TableName(provider, declaration.TableName)}";
                foreach (IDictionary<string, object> row in await admin.QueryAsync(new CommandDefinition(select, cancellationToken: Token)))
                {
                    stored.Add(declaration.TableName, row.ToDictionary(pair => pair.Key, pair => pair.Value is DateTime time ? DbParameters.AsUtc(time) : pair.Value));
                }
            }
            Assert.Equal(keys.Count, stored.Rows("LogRecords2").Count);
            Assert.Equal(auditKeys.Count, stored.Rows("AuditLogs2").Count);
            return (stored, logRecordBoundaries, auditLogBoundaries);
        }

        // Each period a row is in, from its start and from a tick past it, each read in its variants.
        static IEnumerable<ReadStatement> Pages(TableDeclaration table, IReadOnlyList<string> pagingKey, IReadOnlyList<DateTime> boundaries, InMemoryAdapterTables tables)
        {
            var keys = tables.Rows(table.TableName).Select(row => (DateTime)row[table.PartitionKey]).ToList();
            var starts = keys.Select(key => boundaries.LastOrDefault(boundary => boundary <= key, keys.Min().Date)).Distinct().Order().ToList();
            foreach (var start in starts)
            {
                foreach (var cutoff in new DateTime?[] { null, start.AddTicks(1) })
                {
                    foreach (var statement in Variants(ReadStatement.ForPage(table, pagingKey, ExportPeriods.Current(boundaries, start, cutoff).Keys, null, null), tables))
                    {
                        yield return statement;
                    }
                }
            }
        }

        // A period's page whole, under limits, from each row, and each slice between two rows, as a rebuild reads.
        static IEnumerable<ReadStatement> Variants(ReadStatement whole, InMemoryAdapterTables tables)
        {
            yield return whole;
            foreach (var limit in new[] { 1, 2, 3 })
            {
                yield return whole with { Limit = limit };
            }
            var orderKeys = tables.Read(whole).Select(row => InMemoryAdapterTables.OrderKeyOf(whole, row)).ToList();
            foreach (var after in orderKeys)
            {
                yield return whole with { After = after };
                yield return whole with { After = after, Limit = 2 };
            }
            for (var from = -1; from < orderKeys.Count; from++)
            {
                for (var to = from + 1; to < orderKeys.Count; to++)
                {
                    yield return whole with { After = from < 0 ? null : orderKeys[from], Through = orderKeys[to] };
                }
            }
        }

        static async Task AssertReadsTheFakesRowsAsync(AdapterRowReader reader, InMemoryAdapterTables tables, ReadStatement statement)
        {
            var expected = tables.Read(statement);
            var ids = new List<object>();
            var keys = new List<OrderKey>();
            var summary = await reader.ReadAsync(statement, (row, orderKey) =>
            {
                ids.Add(row.GetValue(row.GetOrdinal("id")));
                keys.Add(orderKey);
            }, Token);
            var expectedIds = expected.Select(row => row["id"]).ToList();
            Assert.True(expectedIds.SequenceEqual(ids), $"{statement.Table.TableName} {statement.Keys} after {statement.After} through {statement.Through} limit {statement.Limit}: expected [{string.Join(", ", expectedIds)}], read [{string.Join(", ", ids)}].");
            Assert.Equal(expected.Select(row => InMemoryAdapterTables.OrderKeyOf(statement, row)), keys);
            Assert.Equal(new RowReadSummary(ids.Count, 1, 0, 0), summary);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EachPage_InTheEnginesPagingKey_ReturnsTheFakesRowsInItsOrder(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                var (tables, logRecordBoundaries, auditLogBoundaries) = await SeedAsync(admin, provider);
                var engine = GcapDatabaseTestSupport.ProviderType(provider);
                var runs = new RunChunkWriter(new FakeAdapterRowReader(tables), new RecordingWriterFactory(100), new RowSizeEstimates(), engine);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var compared = 0;
                foreach (var (table, boundaries) in new[] { (TableDeclarations.LogRecords2, logRecordBoundaries), (TableDeclarations.AuditLogs2, auditLogBoundaries) })
                {
                    foreach (var statement in Pages(table, runs.PagingKey(table), boundaries, tables))
                    {
                        await AssertReadsTheFakesRowsAsync(reader, tables, statement);
                        compared++;
                    }
                }
                Assert.True(compared > 200, $"{compared} statements compared.");

                // The two engines page AuditLogs2's uuids in opposite orders, and the fake follows each.
                var auditPage = ReadStatement.ForPage(TableDeclarations.AuditLogs2, ["id"], ExportPeriods.Current(auditLogBoundaries, auditLogBoundaries[auditLogBoundaries.Count / 2], null).Keys, null, null);
                var paged = tables.Read(auditPage).Select(row => (Guid)row["id"]).ToList();
                Assert.True(paged.Count > 3);
                Assert.Equal(provider == "PostgreSQL" ? paged.OrderByDescending(id => id.ToString()[^12..]) : paged.OrderBy(id => id.ToString()[^12..]), paged);
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
            Assert.Equal(0, await OtherTablesDatabaseSupport.CountTestRowsAsync(admin, provider));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARunReadFromTheDatabase_WritesTheChunksOfARunReadFromTheFake(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                var (tables, boundaries, _) = await SeedAsync(admin, provider);
                var engine = GcapDatabaseTestSupport.ProviderType(provider);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var settings = new StreamFileSettings("5.3.0.0-test", "5.3.0.0", engine, "demo_fleet", 20261022091500, "3f9a1c0e7b2d", Path.Combine(Path.GetTempPath(), "gcap-run-reading-database-tests"), 250);
                var lowest = tables.Rows("LogRecords2").Min(row => (DateTime)row["DateTime"]);
                var run = new ExportRunRow("LogRecords2", 7, RunKind.Export, RunReasons.FirstStart, null, 20261022091500, 45, null, null, null, null, null,
                    ExportPeriods.FirstPeriodStart(boundaries, null, lowest, DateTime.UtcNow), null, 1, 0, RunState.Registered, DateTime.UtcNow, null);
                var fromDatabase = new RecordingWriterFactory(100);
                var fromFake = new RecordingWriterFactory(100);
                var effects = new List<RunEffect>();
                foreach (var runs in new[] { new RunChunkWriter(reader, fromDatabase, new RowSizeEstimates(), engine), new RunChunkWriter(new FakeAdapterRowReader(tables), fromFake, new RowSizeEstimates(), engine) })
                {
                    using var reading = runs.Start(settings, TableDeclarations.LogRecords2, run, boundaries);
                    for (var page = 0; reading.IsDone == false; page++)
                    {
                        Assert.True(page < 1_000, $"The run hasn't ended after {page} pages.");
                        await reading.ReadPageAsync(2, Token);
                    }
                    effects.Add(reading.Close());
                }

                Assert.Equal(effects[1], effects[0]);
                Assert.Equal((RunState.Done, (long)tables.Rows("LogRecords2").Count), (effects[0].State, effects[0].RecordsWritten));
                Assert.Equal(fromFake.Created.Select(writer => $"{Path.GetFileName(writer.Path)}: {string.Join(", ", writer.Rows)}"), fromDatabase.Created.Select(writer => $"{Path.GetFileName(writer.Path)}: {string.Join(", ", writer.Rows)}"));
                Assert.True(fromDatabase.Created.Count >= 4, $"{fromDatabase.Created.Count} chunks.");
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ARepairReadFromTheDatabase_WritesTheChunksOfARepairReadFromTheFake_EachSlicesPagesWithinItsStamps(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            try
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
                var boundaries = await (await CreateSourceReaderAsync(provider)).ReadPartitionBoundariesAsync("LogRecords2", Token);
                // A window from two hours before a partition boundary to an hour and a half after it, within ten minutes of
                // stamps: rows at the ends of each, a tick and a microsecond outside them, and ties on the key.
                var boundary = boundaries[boundaries.Count / 2];
                var keyMin = boundary.AddHours(-2);
                var keyMax = boundary.AddMinutes(90);
                var stamps = new StampRange(Stamp, Stamp.AddMinutes(10));
                var keysAndStamps = new (DateTime Key, DateTime Stamp)[]
                {
                    (keyMin, stamps.From), (keyMin, stamps.To), (keyMin.AddTicks(-1), Stamp), (keyMin.AddMicroseconds(-1), Stamp),
                    (keyMin.AddMinutes(10), stamps.To.AddMicroseconds(1)), (keyMin.AddMinutes(20), stamps.From.AddMicroseconds(-1)),
                    (keyMin.AddMinutes(30), stamps.To.AddTicks(1)), (keyMin.AddMinutes(40), stamps.From.AddTicks(-1)),
                    (keyMin.AddHours(1).AddMicroseconds(-1), Stamp), (keyMin.AddHours(1), Stamp), (keyMin.AddHours(1), Stamp),
                    (boundary.AddTicks(-1), Stamp), (boundary, Stamp), (boundary.AddMicroseconds(1), Stamp),
                    (keyMax, Stamp), (keyMax.AddTicks(1), Stamp), (keyMax.AddMicroseconds(1), Stamp),
                };
                // Ids against the keys' order, so SQL Server's id paging reads another order than PostgreSQL's.
                var tables = await AdapterTablesDatabaseSupport.SeedAsync(admin, provider, keysAndStamps.Select((row, index) => LogRecord(FirstRowId + index * 7 % keysAndStamps.Length, Device(1 + index % DeviceCount), row.Key, row.Stamp)));
                var engine = GcapDatabaseTestSupport.ProviderType(provider);
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var settings = new StreamFileSettings("5.3.0.0-test", "5.3.0.0", engine, "demo_fleet", 20261022091500, "3f9a1c0e7b2d", Path.Combine(Path.GetTempPath(), "gcap-run-reading-database-tests"), 250);
                var run = new ExportRunRow("LogRecords2", 9, RunKind.Repair, RunReasons.PurgeSummary, null, 20261022091500, 45, null, keyMin, keyMax, stamps.From, stamps.To, null, null, 1, 0, RunState.Registered, DateTime.UtcNow, null);
                var fromDatabase = new RecordingWriterFactory(100);
                var fromFake = new RecordingWriterFactory(100);
                var effects = new List<RunEffect>();
                var chunks = new List<RunChunk>();
                foreach (var runs in new[] { new RunChunkWriter(reader, fromDatabase, new RowSizeEstimates(), engine), new RunChunkWriter(new FakeAdapterRowReader(tables), fromFake, new RowSizeEstimates(), engine) })
                {
                    using var reading = runs.Start(settings, TableDeclarations.LogRecords2, run, []);
                    for (var page = 0; reading.IsDone == false; page++)
                    {
                        Assert.True(page < 1_000, $"The repair hasn't ended after {page} pages.");
                        await reading.ReadPageAsync(2, Token);
                    }
                    effects.Add(reading.Close());
                    chunks.AddRange(reading.Chunks);
                }

                Assert.Equal(effects[1], effects[0]);
                Assert.True(effects[0].RecordsWritten >= 9, $"{effects[0].RecordsWritten} rows.");
                Assert.Equal(fromFake.Created.Select(writer => $"{Path.GetFileName(writer.Path)}: {string.Join(", ", writer.Rows)}"), fromDatabase.Created.Select(writer => $"{Path.GetFileName(writer.Path)}: {string.Join(", ", writer.Rows)}"));
                Assert.True(fromDatabase.Created.Count >= 4, $"{fromDatabase.Created.Count} chunks.");

                // Each chunk built again from its bounds, and each slice's page in its variants, reads the fake's rows.
                var table = TableDeclarations.LogRecords2;
                var pagingKey = new RunChunkWriter(reader, fromDatabase, new RowSizeEstimates(), engine).PagingKey(table);
                var compared = 0;
                foreach (var chunk in chunks)
                {
                    await AssertReadsTheFakesRowsAsync(reader, tables, chunk.Bounds.Statement(table));
                    compared++;
                }
                for (var period = RepairPeriods.At(table, run, null); period != null; period = period.End is DateTime end ? RepairPeriods.At(table, run, end) : null)
                {
                    foreach (var statement in Variants(ReadStatement.ForPage(table, pagingKey, period.Keys, null, null, stamps), tables))
                    {
                        await AssertReadsTheFakesRowsAsync(reader, tables, statement);
                        compared++;
                    }
                }
                Assert.True(compared > 40, $"{compared} statements compared.");
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
            Assert.Equal(0, await OtherTablesDatabaseSupport.CountTestRowsAsync(admin, provider));
        }
    }
}
