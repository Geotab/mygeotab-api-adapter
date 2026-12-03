using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.AdapterTablesDatabaseSupport;
using static MyGeotabAPIAdapter.Tests.ReadPlanScenario;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The row reader against each engine.
    /// <list type="bullet">
    /// <item>Every statement of the read plan, with every resume point, every split and a slice bounded in the read
    /// order, returns the fake's rows in the fake's order. The fake holds the rows as the engine stored them, with rows a
    /// tick or a microsecond either side of the plan's bounds.</item>
    /// <item>A statement that times out before any row, held by a lock, is split; one too narrow to split fails with its
    /// timeout, a database error.</item>
    /// <item>A read the gate or the caller cancels fails as cancelled, not as a timeout, though PostgreSQL reports both
    /// with one code.</item>
    /// <item>The caller's own failure on a row passes through as it is, never taken for the database's.</item>
    /// <item>On PostgreSQL, a partition created after the publisher's grant, as the adapter's partition function creates
    /// one, is read through its parent.</item>
    /// <item>On SQL Server, a device-ranges statement seeks the table range by range, never scans it.</item>
    /// <item>On PostgreSQL, a device-ranges statement is planned on the partitions of the whole months its keys reach, and
    /// a key list on the partitions its keys reach, as a plain range over the same months or keys is, not on every
    /// partition.</item>
    /// </list>
    /// Rows go in under test-only devices and ids, committed so the reader's own connections see them, and are deleted
    /// afterwards. Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public sealed class AdapterRowReaderDatabaseTests
    {
        static readonly TableDeclaration Table = TableDeclarations.LogRecords2;

        static CancellationToken Token => TestContext.Current.CancellationToken;

        // Rows a tick or a microsecond either side of the plan's bounds, which only exact bounds read right: a slice's
        // exclusive end, a window's end, a device range's ends, and the stamp range's ends.
        static IEnumerable<Dictionary<string, object>> EdgeRows(long firstRowId)
        {
            var stamp = Stamp.AddSeconds(1);
            (int Device, DateTime Key, DateTime Stamp)[] edges =
            [
                (6, At(15, 0).AddTicks(-1), stamp),
                (6, At(15, 0).AddTicks(-10), stamp),
                (6, At(15, 0).AddTicks(1), stamp),
                (1, At(10, 30).AddTicks(1), stamp),
                (1, At(10, 30).AddTicks(10), stamp),
                (4, At(10, 0).AddTicks(-1), stamp),
                (4, At(10, 30).AddTicks(1), stamp),
                (4, At(10, 40).AddTicks(1), stamp),
                (3, Day.AddHours(-1).AddTicks(-1), stamp),
                (2, At(10, 20).AddTicks(3), Stamp.AddTicks(-1)),
                (2, At(10, 25).AddTicks(3), Stamp.AddSeconds(4).AddTicks(1)),
                (2, At(10, 26), Stamp.AddSeconds(4).AddTicks(-1)),
            ];
            var next = firstRowId;
            foreach (var (device, key, rowStamp) in edges)
            {
                yield return LogRecord(next++, Device(device), key, rowStamp);
            }
        }

        static IEnumerable<ReadStatement> SplitAll(ReadStatement statement) => StatementSplitter.Split(statement, UuidOrder.PostgreSql) is (ReadStatement first, ReadStatement second)
            ? SplitAll(first).Concat(SplitAll(second))
            : [statement];

        static string Describe(ReadStatement statement) =>
            $"{statement.Shape} keys {statement.Keys} ranges [{string.Join("; ", statement.DeviceRanges)}] after {statement.After} through {statement.Through}";

        static async Task AssertReadsTheFakesRowsAsync(AdapterRowReader reader, InMemoryAdapterTables tables, ReadStatement statement)
        {
            var expected = tables.Read(statement);
            var ids = new List<long>();
            var keys = new List<OrderKey>();
            var summary = await reader.ReadAsync(statement, (row, orderKey) =>
            {
                ids.Add(row.GetInt64(row.GetOrdinal("id")));
                keys.Add(orderKey);
            }, Token);
            var expectedIds = expected.Select(row => (long)row["id"]).ToList();
            Assert.True(expectedIds.SequenceEqual(ids), $"{Describe(statement)}: expected [{string.Join(", ", expectedIds)}], read [{string.Join(", ", ids)}].");
            Assert.Equal(expected.Select(row => InMemoryAdapterTables.OrderKeyOf(statement, row)), keys);
            Assert.Equal(new RowReadSummary(ids.Count, 1, 0, 0), summary);
        }

        static async Task<DbTransaction> LockLogRecordsAsync(DbConnection holder, string provider)
        {
            var transaction = await holder.BeginTransactionAsync(Token);
            var text = provider == "PostgreSQL"
                ? "LOCK TABLE public.\"LogRecords2\" IN ACCESS EXCLUSIVE MODE;"
                : "SELECT COUNT_BIG(*) FROM [dbo].[LogRecords2] WITH (TABLOCKX, HOLDLOCK);";
            await holder.ExecuteAsync(new CommandDefinition(text, transaction: transaction, cancellationToken: Token));
            return transaction;
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task EveryStatementOfAPlan_ResumedSplitOrSliced_ReturnsTheFakesRowsInItsOrder(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var (rows, entries, _) = ReadPlanScenario.Build(Device, FirstRowId);
            try
            {
                var tables = await SeedAsync(admin, provider, rows.Concat(EdgeRows(FirstRowId + rows.Count)));
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default);
                var compared = 0;
                foreach (var statement in ReadPlanner.PlanInsertOnlyFeed(Table, GcapStreamCatalog.GetByTableName("LogRecords2"), entries).Statements)
                {
                    var whole = tables.Read(statement);
                    var variants = new List<ReadStatement> { statement };
                    variants.AddRange(whole.Select(row => StatementSplitter.ResumeAfter(statement, InMemoryAdapterTables.OrderKeyOf(statement, row))));
                    variants.AddRange(SplitAll(statement));
                    if (whole.Count >= 3)
                    {
                        variants.Add(statement with { After = InMemoryAdapterTables.OrderKeyOf(statement, whole[0]), Through = InMemoryAdapterTables.OrderKeyOf(statement, whole[^2]) });
                    }
                    foreach (var variant in variants)
                    {
                        await AssertReadsTheFakesRowsAsync(reader, tables, variant);
                        compared++;
                    }
                }
                Assert.True(compared > 100, $"{compared} statements compared.");
            }
            finally
            {
                await CleanUpAsync(admin, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStatementTimingOutBeforeAnyRow_IsSplit_AndItsHalvesReturnItsRowsInItsOrder(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var (rows, _, _) = ReadPlanScenario.Build(Device, FirstRowId);
            try
            {
                var tables = await SeedAsync(admin, provider, rows);
                await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
                await using var held = await LockLogRecordsAsync(holder, provider);
                var (reader, _) = await CreateReaderAsync(provider, new AdapterReadLimits(2), async (attempt, cancellationToken) =>
                {
                    if (attempt == 2)
                    {
                        await held.RollbackAsync(cancellationToken);
                    }
                });
                var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(10, 0), At(11, 0)), new StampRange(Stamp, Stamp.AddSeconds(4)));
                var ids = new List<long>();
                var summary = await reader.ReadAsync(statement, (row, _) => ids.Add(row.GetInt64(row.GetOrdinal("id"))), Token);
                Assert.Equal(tables.Read(statement).Select(row => (long)row["id"]), ids);
                Assert.NotEmpty(ids);
                Assert.Equal(new RowReadSummary(ids.Count, 3, 0, 1), summary);
            }
            finally
            {
                await CleanUpAsync(admin, provider);
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AStatementTooNarrowToSplit_FailsWithItsTimeout_ADatabaseError(string provider)
        {
            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var held = await LockLogRecordsAsync(holder, provider);
            var attempts = 0;
            var (reader, _) = await CreateReaderAsync(provider, new AdapterReadLimits(1), (attempt, _) =>
            {
                attempts = attempt;
                return Task.CompletedTask;
            });
            var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(10, 0), At(10, 1)), null);
            var exception = await Assert.ThrowsAnyAsync<DbException>(() => reader.ReadAsync(statement, (_, _) => { }, Token));
            Assert.True(AdapterRowReader.IsStatementTimeout(exception, GcapDatabaseTestSupport.ProviderType(provider)), exception.ToString());
            Assert.Equal(PublisherErrorKind.Database, PublisherErrorClassifier.Classify(exception, CancellationToken.None));
            Assert.Equal(1, attempts);
        }

        [Theory]
        [InlineData("PostgreSQL", true)]
        [InlineData("PostgreSQL", false)]
        [InlineData("SQLServer", true)]
        [InlineData("SQLServer", false)]
        public async Task ACancelledRead_FailsAsCancelled_NotAsATimeout(string provider, bool byTheGate)
        {
            await using var holder = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            await using var held = await LockLogRecordsAsync(holder, provider);
            var attempts = 0;
            var (reader, gate) = await CreateReaderAsync(provider, new AdapterReadLimits(60), (attempt, _) =>
            {
                attempts = attempt;
                return Task.CompletedTask;
            });
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(10, 0), At(11, 0)), null);
            var stopwatch = Stopwatch.StartNew();
            var read = reader.ReadAsync(statement, (_, _) => { }, stopping.Token);
            await Task.Delay(TimeSpan.FromSeconds(2), Token);
            Assert.False(read.IsCompleted, "The read wasn't held by the lock.");
            if (byTheGate)
            {
                gate.Close();
            }
            else
            {
                await stopping.CancelAsync();
            }
            // A minute at most: a read retried after its cancellation waits for the closed gate, and must fail the test, not
            // hang it.
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the read this test started, and cancelled.
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromMinutes(1), Token));
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2 + ReadGate.CloseGraceSeconds), $"The read took {stopwatch.Elapsed} to end.");
            Assert.Equal(byTheGate ? PublisherErrorKind.Interrupted : PublisherErrorKind.Shutdown, PublisherErrorClassifier.Classify(exception, stopping.Token));
            Assert.Equal(1, attempts);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ACallersFailureOnARow_PassesThroughAsItIs(string provider)
        {
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var (rows, _, _) = ReadPlanScenario.Build(Device, FirstRowId);
            try
            {
                await SeedAsync(admin, provider, rows);
                var attempts = 0;
                var (reader, _) = await CreateReaderAsync(provider, AdapterReadLimits.Default, (attempt, _) =>
                {
                    attempts = attempt;
                    return Task.CompletedTask;
                });

                // On PostgreSQL, a failure the reader would take for its client's timeout if it came from the database.
                Exception failure = provider == "PostgreSQL" ? new NpgsqlException("The caller's own.", new TimeoutException()) : new TimeoutException("The caller's own.");
                var seen = 0;
                var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(At(10, 0), At(11, 0)), null);
                var thrown = await Assert.ThrowsAnyAsync<Exception>(() => reader.ReadAsync(statement, (_, _) =>
                {
                    if (++seen == 2)
                    {
                        throw failure;
                    }
                }, Token));
                Assert.Same(failure, thrown);
                Assert.Equal(1, attempts);
            }
            finally
            {
                await CleanUpAsync(admin, provider);
            }
        }

        [Fact]
        public async Task OnPostgreSql_APartitionCreatedAfterThePublishersGrant_IsReadThroughItsParent()
        {
            // As the adapter's partition function creates one: a partition of the parent, given the parent's owner and no
            // grant of its own. PostgreSQL checks a read through the parent against the parent's rights alone.
            const string partition = "public.\"LogRecords2_210001\"";
            var day = new DateTime(2100, 1, 15, 0, 0, 0, DateTimeKind.Utc);
            var stamp = day.AddHours(12);
            var rows = Enumerable.Range(0, 7).Select(step => LogRecord(FirstRowId + step, Device(1), day.AddHours(10).AddMinutes(5 * step), stamp)).ToList();
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("PostgreSQL");
            try
            {
                await admin.ExecuteAsync(new CommandDefinition(
                    $"DROP TABLE IF EXISTS {partition}; " +
                    $"CREATE TABLE {partition} PARTITION OF public.\"LogRecords2\" FOR VALUES FROM ('2100-01-01 00:00:00') TO ('2100-02-01 00:00:00'); " +
                    "DO $$ BEGIN EXECUTE format('ALTER TABLE public.\"LogRecords2_210001\" OWNER TO %I', " +
                    "(SELECT pg_get_userbyid(relowner) FROM pg_catalog.pg_class WHERE oid = 'public.\"LogRecords2\"'::regclass)); END $$;",
                    cancellationToken: Token));
                Assert.False(await admin.ExecuteScalarAsync<bool>(new CommandDefinition($"SELECT has_table_privilege('geotabpublisher_client', '{partition}', 'SELECT');", cancellationToken: Token)));
                await SeedAsync(admin, "PostgreSQL", rows);
                Assert.Equal(rows.Count, await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT count(*) FROM {partition};", cancellationToken: Token)));

                var (reader, _) = await CreateReaderAsync("PostgreSQL", AdapterReadLimits.Default);
                var statement = ReadStatement.ForWindow(Table, KeyRange.Closed(day.AddHours(10), day.AddHours(11)), new StampRange(stamp, stamp));
                var ids = new List<long>();
                await reader.ReadAsync(statement, (row, _) => ids.Add(row.GetInt64(row.GetOrdinal("id"))), Token);
                Assert.Equal(rows.Select(row => (long)row["id"]), ids.Order());
            }
            finally
            {
                await CleanUpAsync(admin, "PostgreSQL");
                await admin.ExecuteAsync(new CommandDefinition($"DROP TABLE IF EXISTS {partition};", cancellationToken: CancellationToken.None));
            }
        }

        // The partitions of tableName a statement's plan names, from EXPLAIN with the statement's own parameters.
        static async Task<SortedSet<string>> PlannedPartitionsAsync(DbConnection connection, AdapterReadCommand command, string tableName)
        {
            var plan = await connection.ExecuteScalarAsync<string>(new CommandDefinition("EXPLAIN (FORMAT JSON) " + command.Text, command.Parameters, cancellationToken: Token));
            var relations = new SortedSet<string>(StringComparer.Ordinal);
            void Visit(JsonElement node)
            {
                if (node.ValueKind == JsonValueKind.Object)
                {
                    if (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() is string name && (name == tableName || name.StartsWith(tableName + "_", StringComparison.Ordinal)))
                    {
                        relations.Add(name);
                    }
                    foreach (var property in node.EnumerateObject())
                    {
                        Visit(property.Value);
                    }
                }
                else if (node.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in node.EnumerateArray())
                    {
                        Visit(item);
                    }
                }
            }
            using var document = JsonDocument.Parse(plan);
            Visit(document.RootElement);
            return relations;
        }

        [Fact]
        public async Task OnPostgreSql_ADeviceRangesStatementAndAKeyList_ArePlannedOnThePartitionsOfTheMonthsOrKeysTheyReach()
        {
            // The keys sit inside the JSON parameter, where the planner can't see them: without a plain bound on the
            // partition key beside the join, the statement opens and locks every partition and every index. Device ranges
            // are bounded by the whole months their keys reach, here September and October, as device 1's range crosses
            // from one into the other; a key list by its keys.
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("PostgreSQL");
            var partitions = await PlanCapture.PartitionCountAsync(admin, "PostgreSQL", Table.TableName);
            Assert.SkipWhen(partitions < 6, $"{Table.TableName} has {partitions} partitions; the check needs six or more.");

            var october = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
            var devices = ReadStatement.ForDeviceRanges(Table, [new DeviceKeyRange(Device(1), KeyRange.Closed(october.AddHours(-1), october.AddHours(1))), new DeviceKeyRange(Device(2), KeyRange.Closed(At(5, 0), At(9, 0)))], new StampRange(Stamp, Stamp));
            var deviceMonths = ReadStatement.ForWindow(Table, new KeyRange(new KeyBound(october.AddMonths(-1), true), new KeyBound(october.AddMonths(1), false)), new StampRange(Stamp, Stamp));
            var planned = await PlannedPartitionsAsync(admin, AdapterReadSql.Build(devices, ConnectionInfo.DataAccessProviderType.PostgreSQL), Table.TableName);
            Assert.Equal(await PlannedPartitionsAsync(admin, AdapterReadSql.Build(deviceMonths, ConnectionInfo.DataAccessProviderType.PostgreSQL), Table.TableName), planned);
            Assert.InRange(planned.Count, 1, partitions - 1);

            var audit = TableDeclarations.AuditLogs2;
            var keys = ReadStatement.ForKeyList(audit, [new ListedKey(Guid.NewGuid(), KeyRange.Closed(At(3, 0), At(3, 0))), new ListedKey(Guid.NewGuid(), KeyRange.Closed(At(7, 0), At(7, 0)))], new StampRange(Stamp, Stamp));
            var keyWindow = ReadStatement.ForWindow(audit, KeyRange.Closed(At(3, 0), At(7, 0)), new StampRange(Stamp, Stamp));
            planned = await PlannedPartitionsAsync(admin, AdapterReadSql.Build(keys, ConnectionInfo.DataAccessProviderType.PostgreSQL), audit.TableName);
            Assert.Equal(await PlannedPartitionsAsync(admin, AdapterReadSql.Build(keyWindow, ConnectionInfo.DataAccessProviderType.PostgreSQL), audit.TableName), planned);
            Assert.InRange(planned.Count, 1, 2);
        }

        [Fact]
        public async Task OnSqlServer_ADeviceRangesStatement_SeeksTheTableRangeByRange()
        {
            // The (DeviceId, partition key) index doesn't cover a row, so without a hint the optimizer may judge a scan
            // cheaper than the lookups, and the loop join then runs that scan once per range: on a table of 600,000 rows, a
            // statement of 197 ranges read 118 million.
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("SQLServer");
            var (rows, entries, _) = ReadPlanScenario.Build(Device, FirstRowId);
            try
            {
                var tables = await SeedAsync(admin, "SQLServer", rows);
                var statement = ReadPlanner.PlanInsertOnlyFeed(Table, GcapStreamCatalog.GetByTableName("LogRecords2"), entries).Statements.First(statement => statement.Shape == ReadShape.DeviceRanges);
                var (plan, returned) = await PlanCapture.RunOnSqlServerWithPlanAsync(admin, AdapterReadSql.Build(statement, ConnectionInfo.DataAccessProviderType.SQLServer), Token);
                TestContext.Current.TestOutputHelper?.WriteLine(plan);

                // A seek on the device index, then lookups for the rest of each row: a seek on the partition alone would
                // read the partition per range.
                var accesses = PlanCapture.AccessesOf(plan, Table.TableName);
                Assert.Contains(accesses, access => access.PhysicalOp == "Index Seek" && access.Index.Contains("DeviceId", StringComparison.Ordinal));
                Assert.All(accesses, access => Assert.True(access.Lookup || (access.PhysicalOp == "Index Seek" && access.Index.Contains("DeviceId", StringComparison.Ordinal)), $"{access.PhysicalOp} on {access.Index}"));

                // And it read no more rows than the ranges hold, whatever their stamps.
                var summary = PlanCapture.FromSqlServerPlan(plan, Table.TableName, await PlanCapture.PartitionCountAsync(admin, "SQLServer", Table.TableName), returned);
                var inRanges = tables.Read(statement with { Stamps = null }).Count;
                Assert.InRange(summary.Examined, 1, inRanges);
            }
            finally
            {
                await CleanUpAsync(admin, "SQLServer");
            }
        }
    }
}
