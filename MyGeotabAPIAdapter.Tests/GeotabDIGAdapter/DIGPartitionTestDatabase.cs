using Dapper;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static MyGeotabAPIAdapter.Tests.UnitOfWorkPartialCommitDatabaseTests;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Runs the Geotab DIG Adapter's partition database tests one at a time, and no other tests alongside them: they create,
    /// detach and drop partitions of every partitioned gda table, which locks them all, and some change NLog's global
    /// configuration to capture the service's log.
    /// </summary>
    [CollectionDefinition(nameof(DIGPartitionDatabaseTestCollection), DisableParallelization = true)]
    public class DIGPartitionDatabaseTestCollection
    {
    }

    /// <summary>
    /// What the Geotab DIG Adapter's partition database tests share: the opt-in connection strings, the refusal of a database
    /// an adapter has used, reads of the partition catalog, and a snapshot of the partitions and the DigPartitionInfo rows
    /// that a test which commits restores when it ends.
    /// <para>
    /// PostgreSQL keeps every lock a transaction takes until it ends, in a lock table that every database on the server
    /// shares (7,808 entries with the default settings). So no test transaction may take a large share of it: at most
    /// <see cref="MaxCreationsPerTransaction"/> partitions created (about five entries each) or
    /// <see cref="MaxDropsPerTransaction"/> dropped (about nine each), and both together at most
    /// <see cref="MaxEstimatedEntriesPerTransaction"/> entries, and no read through a partitioned parent with more
    /// than <see cref="MaxPartitionsReadThroughAParent"/> partitions, which locks every one of them. The helpers below
    /// enforce that before they act, and the cleanup commits after every <see cref="DropsPerCleanupTransaction"/>
    /// partitions.
    /// </para>
    /// </summary>
    static class DIGPartitionTestDatabase
    {
        internal const int CommandTimeoutSeconds = 300;

        /// <summary>The most partitions a test transaction may create.</summary>
        internal const int MaxCreationsPerTransaction = 250;

        /// <summary>The most partitions a test transaction may drop.</summary>
        internal const int MaxDropsPerTransaction = 200;

        /// <summary>
        /// The lock table entries a test transaction may take for the partitions it creates and drops together, estimated
        /// at <see cref="EntriesPerCreation"/> per partition created and <see cref="EntriesPerDrop"/> per partition dropped:
        /// about a quarter of the 7,808 the server has with the default settings.
        /// </summary>
        internal const int MaxEstimatedEntriesPerTransaction = 2000;

        const int EntriesPerCreation = 5;

        const int EntriesPerDrop = 9;

        /// <summary>The most partitions a partitioned parent may have for a test to read rows through it.</summary>
        internal const int MaxPartitionsReadThroughAParent = 250;

        /// <summary>How many partitions the cleanup drops, or creates, per committed transaction.</summary>
        internal const int DropsPerCleanupTransaction = 100;

        /// <summary>A failure table whose name sorts last among the partitioned tables, and whose rows are simple to write.</summary>
        internal const string VinFailTable = "Q_VinRecordsFail";

        /// <summary>A second failure table whose rows are simple to write.</summary>
        internal const string BinaryFailTable = "Q_BinaryRecordsFail";

        /// <summary>
        /// Every partition of the partitioned gda tables, DEFAULT ones included: its table, name, bounds, the start of its
        /// period (NULL for DEFAULT) and the transaction that created it (pg_class.xmin).
        /// </summary>
        const string PartitionsSql = @"
SELECT parent.relname AS ""TableName"",
       k.relname AS ""PartitionName"",
       pg_catalog.pg_get_expr(k.relpartbound, k.oid) AS ""Bounds"",
       substring(pg_catalog.pg_get_expr(k.relpartbound, k.oid) FROM 'FROM \(''([^'']+)''\)')::timestamp AS ""PeriodStart"",
       k.xmin::text AS ""CreatedBy""
FROM pg_catalog.pg_inherits i
JOIN pg_catalog.pg_partitioned_table pt ON pt.partrelid = i.inhparent
JOIN pg_catalog.pg_class parent ON parent.oid = i.inhparent
JOIN pg_catalog.pg_namespace n ON n.oid = parent.relnamespace
JOIN pg_catalog.pg_class k ON k.oid = i.inhrelid
WHERE n.nspname = 'gda'
ORDER BY 1, 2;";

        internal sealed record Partition(string TableName, string PartitionName, string Bounds, DateTime? PeriodStart, string CreatedBy)
        {
            public bool IsDefault => Bounds == "DEFAULT";
            public string Key => $"{TableName}|{PartitionName}|{Bounds}";
        }

        internal sealed record PartitionInfoRow(long id, DateTime InitialMinDateTimeUtc, string InitialPartitionInterval, DateTime RecordCreationTimeUtc);

        /// <summary>
        /// The partitions and the DigPartitionInfo rows a database had when a test started.
        /// </summary>
        internal sealed record Snapshot(List<Partition> Partitions, List<PartitionInfoRow> PartitionInfo)
        {
            public List<Partition> DatedPartitions => Partitions.Where(partition => partition.IsDefault == false).ToList();
        }

        internal static string ConnectionStringOrSkip(string provider)
        {
            var variable = provider == "PostgreSQL" ? "GEOTABDIGADAPTER_TEST_POSTGRESQL_CONNECTIONSTRING" : "GEOTABDIGADAPTER_TEST_SQLSERVER_CONNECTIONSTRING";
            var connectionString = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                Assert.Skip($"Set {variable} to the connection string of a scratch database holding the gda schema to run this test.");
            }
            return connectionString;
        }

        internal static async Task<NpgsqlConnection> OpenPostgreSqlAsync(string connectionString)
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            return connection;
        }

        /// <summary>
        /// Refuses a database the adapter has used - a service tracking row carries an AdapterVersion, which the adapter sets
        /// when it starts - or one whose partitioned tables hold any row, because these tests drop partitions. On PostgreSQL
        /// every partition is probed on its own, so that no statement locks every partition of a table at once.
        /// </summary>
        internal static async Task RefuseUsedDatabaseAsync(DbConnection connection, string provider)
        {
            var rowsWithAdapterVersion = await connection.ExecuteScalarAsync<long>(Sql(provider,
                @"SELECT COUNT(*) FROM gda.""OServiceTracking"" WHERE ""AdapterVersion"" IS NOT NULL;",
                "SELECT COUNT(*) FROM [gda].[OServiceTracking] WHERE AdapterVersion IS NOT NULL;"));
            Assert.True(rowsWithAdapterVersion == 0, $"{rowsWithAdapterVersion} service tracking row(s) carry an AdapterVersion, so the adapter has used the database. Point the tests at a scratch database.");

            var occupied = new List<string>();
            if (provider == "PostgreSQL")
            {
                foreach (var partition in await PartitionsAsync((NpgsqlConnection)connection))
                {
                    if (await connection.ExecuteScalarAsync<bool>($@"SELECT EXISTS (SELECT 1 FROM gda.""{partition.PartitionName}"");"))
                    {
                        occupied.Add(partition.PartitionName);
                    }
                }
            }
            else
            {
                var tables = await connection.QueryAsync<string>(@"
SELECT t.name
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id IN (0, 1)
JOIN sys.partition_schemes ps ON ps.data_space_id = i.data_space_id
WHERE s.name = 'gda' AND ps.name = 'DateTimePartitionScheme_GeotabDigAdapter';");
                foreach (var table in tables)
                {
                    if (await connection.ExecuteScalarAsync<int>($"SELECT CASE WHEN EXISTS (SELECT 1 FROM [gda].[{table}]) THEN 1 ELSE 0 END;") == 1)
                    {
                        occupied.Add(table);
                    }
                }
            }
            Assert.True(occupied.Count == 0, $"These partitioned gda tables or partitions hold rows, and these tests drop partitions: {string.Join(", ", occupied)}. Point the tests at a scratch database whose failure tables are empty.");
        }

        internal static async Task<List<Partition>> PartitionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction = null)
        {
            return (await connection.QueryAsync<Partition>(PartitionsSql, transaction: transaction, commandTimeout: CommandTimeoutSeconds)).ToList();
        }

        internal static async Task<List<Partition>> DatedPartitionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction = null)
        {
            return (await PartitionsAsync(connection, transaction)).Where(partition => partition.IsDefault == false).ToList();
        }

        /// <summary>
        /// The partitioned gda tables, each with its DEFAULT partition, in name order.
        /// </summary>
        internal static async Task<List<string>> PartitionedTablesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction = null)
        {
            return (await PartitionsAsync(connection, transaction)).Where(partition => partition.IsDefault).Select(partition => partition.TableName).OrderBy(name => name, StringComparer.Ordinal).ToList();
        }

        internal static async Task<List<PartitionInfoRow>> PartitionInfoAsync(DbConnection connection, string provider, DbTransaction transaction = null)
        {
            return (await connection.QueryAsync<PartitionInfoRow>(Sql(provider,
                @"SELECT ""id"", ""InitialMinDateTimeUtc"", ""InitialPartitionInterval"", ""RecordCreationTimeUtc"" FROM gda.""DigPartitionInfo"" ORDER BY ""id"";",
                "SELECT [id], [InitialMinDateTimeUtc], [InitialPartitionInterval], [RecordCreationTimeUtc] FROM [gda].[DigPartitionInfo] ORDER BY [id];"), transaction: transaction)).ToList();
        }

        internal static async Task<Snapshot> CaptureAsync(NpgsqlConnection connection)
        {
            return new Snapshot(await PartitionsAsync(connection), await PartitionInfoAsync(connection, "PostgreSQL"));
        }

        /// <summary>
        /// Detaches and drops the given dated partitions, committed, <see cref="DropsPerCleanupTransaction"/> per
        /// transaction. Refuses one that holds a row: these tests never drop data.
        /// </summary>
        internal static async Task DropPartitionsCommittedAsync(NpgsqlConnection connection, IEnumerable<Partition> partitions)
        {
            foreach (var chunk in partitions.Where(partition => partition.IsDefault == false).Chunk(DropsPerCleanupTransaction))
            {
                await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                await DropPartitionsAsync(connection, transaction, chunk);
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }
        }

        /// <summary>
        /// Detaches and drops the given dated partitions in the caller's transaction, which must allow for them (see
        /// <see cref="TransactionBudget"/>). Refuses one that holds a row.
        /// </summary>
        internal static async Task DropPartitionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<Partition> partitions)
        {
            foreach (var partition in partitions)
            {
                Assert.False(partition.IsDefault, $"A DEFAULT partition ({partition.PartitionName}) is never dropped.");
                var holdsRows = await connection.ExecuteScalarAsync<bool>($@"SELECT EXISTS (SELECT 1 FROM gda.""{partition.PartitionName}"");", transaction: transaction);
                Assert.False(holdsRows, $"Partition gda.{partition.PartitionName} holds rows; these tests never drop data.");
                await connection.ExecuteAsync($@"ALTER TABLE gda.""{partition.TableName}"" DETACH PARTITION gda.""{partition.PartitionName}""; DROP TABLE gda.""{partition.PartitionName}"";",
                    transaction: transaction, commandTimeout: CommandTimeoutSeconds);
            }
        }

        /// <summary>
        /// Brings the database back to <paramref name="snapshot"/>, committed: drops each dated partition it did not have,
        /// creates again each one it had and has lost (with its bounds, owned as its table is), and puts the DigPartitionInfo
        /// rows back as they were. Each step commits after every <see cref="DropsPerCleanupTransaction"/> partitions.
        /// </summary>
        internal static async Task RestoreAsync(NpgsqlConnection connection, Snapshot snapshot)
        {
            var expected = snapshot.Partitions.Select(partition => partition.Key).ToHashSet();
            var current = await PartitionsAsync(connection);
            await DropPartitionsCommittedAsync(connection, current.Where(partition => expected.Contains(partition.Key) == false));

            var present = (await PartitionsAsync(connection)).Select(partition => partition.Key).ToHashSet();
            foreach (var chunk in snapshot.DatedPartitions.Where(partition => present.Contains(partition.Key) == false).Chunk(DropsPerCleanupTransaction))
            {
                await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
                foreach (var partition in chunk)
                {
                    await connection.ExecuteAsync($@"
CREATE TABLE gda.""{partition.PartitionName}"" PARTITION OF gda.""{partition.TableName}"" {partition.Bounds};
DO $$ BEGIN
    EXECUTE format('ALTER TABLE gda.%I OWNER TO %I', '{partition.PartitionName}',
                   (SELECT pg_catalog.pg_get_userbyid(c.relowner) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = 'gda' AND c.relname = '{partition.TableName}'));
END $$;", transaction: transaction, commandTimeout: CommandTimeoutSeconds);
                }
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
            {
                var ids = snapshot.PartitionInfo.Select(row => row.id).ToArray();
                await connection.ExecuteAsync(@"DELETE FROM gda.""DigPartitionInfo"" WHERE NOT (""id"" = ANY(@Ids));", new { Ids = ids }, transaction);
                var remaining = (await PartitionInfoAsync(connection, "PostgreSQL", transaction)).Select(row => row.id).ToHashSet();
                foreach (var row in snapshot.PartitionInfo.Where(row => remaining.Contains(row.id) == false))
                {
                    await connection.ExecuteAsync(@"
INSERT INTO gda.""DigPartitionInfo"" (""id"", ""InitialMinDateTimeUtc"", ""InitialPartitionInterval"", ""RecordCreationTimeUtc"")
OVERRIDING SYSTEM VALUE VALUES (@id, @InitialMinDateTimeUtc, @InitialPartitionInterval, @RecordCreationTimeUtc);", row, transaction);
                }
                await transaction.CommitAsync(TestContext.Current.CancellationToken);
            }

            var restored = await CaptureAsync(connection);
            Assert.Equal(expected, restored.Partitions.Select(partition => partition.Key).ToHashSet());
            Assert.Equal(snapshot.PartitionInfo, restored.PartitionInfo);
        }

        /// <summary>
        /// Counts what a test transaction is about to create or drop, and fails the test BEFORE it would pass the ceilings
        /// above. A test reserves what a step can do at most, then does it.
        /// </summary>
        internal sealed class TransactionBudget
        {
            int creations;
            int drops;

            public void Reserve(int creationsToAdd, int dropsToAdd, string step)
            {
                creations += creationsToAdd;
                drops += dropsToAdd;
                // Creations and drops share one transaction's locks, so they are counted together too: about five
                // lock table entries per partition created and nine per partition dropped.
                var estimatedEntries = EntriesPerCreation * creations + EntriesPerDrop * drops;
                Assert.True(creations <= MaxCreationsPerTransaction && drops <= MaxDropsPerTransaction && estimatedEntries <= MaxEstimatedEntriesPerTransaction,
                    $"{step} would take this test's transaction to {creations} partitions created and {drops} dropped, about {estimatedEntries} lock table entries, above the ceilings of {MaxCreationsPerTransaction} created, {MaxDropsPerTransaction} dropped and {MaxEstimatedEntriesPerTransaction} entries together that keep a test to a small share of the lock table every database on the server shares.");
            }
        }

        /// <summary>
        /// Skips the test if a partitioned table has more than <see cref="MaxPartitionsReadThroughAParent"/> partitions, so
        /// that a read through its parent stays a small share of the lock table.
        /// </summary>
        internal static async Task SkipIfTooManyPartitionsToReadThroughAParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction = null)
        {
            var mostInATable = (await PartitionsAsync(connection, transaction)).GroupBy(partition => partition.TableName).Select(group => group.Count()).DefaultIfEmpty(0).Max();
            if (mostInATable > MaxPartitionsReadThroughAParent)
            {
                Assert.Skip($"A partitioned table here has {mostInATable} partitions, more than {MaxPartitionsReadThroughAParent}; this test reads rows through a partitioned parent, which locks every partition. Use a scratch database with fewer partitions.");
            }
        }

        /// <summary>
        /// Writes one failure record into <paramref name="table"/> (<see cref="VinFailTable"/> or
        /// <see cref="BinaryFailTable"/>), dated <paramref name="recordCreationTimeUtc"/>, and returns its id.
        /// </summary>
        internal static async Task<long> InsertFailRecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, DateTime recordCreationTimeUtc)
        {
            var created = DateTime.SpecifyKind(recordCreationTimeUtc, DateTimeKind.Unspecified);
            var sql = table switch
            {
                VinFailTable => @"INSERT INTO gda.""Q_VinRecordsFail"" (""OriginalQueueId"", ""ThirdPartyId"", ""DateTime"", ""VehicleIdentificationNumber"", ""OriginalRecordLastChangedUtc"", ""FailureReason"", ""RecordCreationTimeUtc"")
                                  VALUES (1, 'partition-test', @Created, '1HGCM82633A004352', @Created, 'partition test', @Created) RETURNING ""id"";",
                BinaryFailTable => @"INSERT INTO gda.""Q_BinaryRecordsFail"" (""OriginalQueueId"", ""ThirdPartyId"", ""DateTime"", ""Data"", ""OriginalRecordLastChangedUtc"", ""FailureReason"", ""RecordCreationTimeUtc"")
                                     VALUES (1, 'partition-test', @Created, '\x00'::bytea, @Created, 'partition test', @Created) RETURNING ""id"";",
                _ => throw new ArgumentOutOfRangeException(nameof(table))
            };
            return await connection.ExecuteScalarAsync<long>(sql, new { Created = created }, transaction);
        }

        /// <summary>
        /// The partition holding the failure record <paramref name="id"/> of <paramref name="table"/>, read through the
        /// parent (call <see cref="SkipIfTooManyPartitionsToReadThroughAParentAsync"/> first), or null if there is none.
        /// </summary>
        internal static async Task<string> HomeOfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, long id)
        {
            return await connection.ExecuteScalarAsync<string>($@"SELECT c.relname FROM gda.""{table}"" r JOIN pg_catalog.pg_class c ON c.oid = r.tableoid WHERE r.""id"" = @Id;", new { Id = id }, transaction);
        }
    }
}
