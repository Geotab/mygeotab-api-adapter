using Dapper;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.Models;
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
    /// Runs <see cref="GcapManifestWriter"/> against real databases: each class's entry is inserted and read back inside a
    /// transaction that is then rolled back, so a test leaves nothing behind. What it holds: the widened bounds survive the
    /// trip to the database exactly (a driver's default type for a <see cref="DateTime"/> would round or shift them), the
    /// locator bytes decode to what was written, and a refresh's bracket comes from the database's clock. On PostgreSQL the
    /// insert also runs as the adapter's role, geotabadapter_client, with only the rights gcap grants it, so the login
    /// must be able to SET ROLE to it (a superuser, or a member). Opt-in: see <see cref="GcapDatabaseTestSupport"/>.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class GcapManifestWriterDatabaseTests
    {
        const int CommandTimeoutSeconds = 30;

        static readonly DateTime T = new(2026, 10, 13, 12, 0, 0, DateTimeKind.Utc);
        static readonly DateTime SevenDigits = T.AddTicks(1_234_567);

        /// <summary>
        /// One entry of each class and locator kind, with bounds that carry digits to the seventh.
        /// </summary>
        static GcapManifestEntry[] EntriesOfEveryKind(DateTime refreshStartedDbUtc)
        {
            var logRecords = GcapStreamCatalog.GetByTableName("LogRecords2");
            var faultData = GcapStreamCatalog.GetByTableName("FaultData2");
            var binaryData = GcapStreamCatalog.GetByTableName("BinaryData2");
            var auditLogs = GcapStreamCatalog.GetByTableName("AuditLogs2");
            var deviceRows = new[] { (1L, SevenDigits), (2L, SevenDigits.AddHours(-5).AddTicks(3)) };
            // Older rows on one device more than the cap, two hours apart: merged windows, on a 100-microsecond key.
            var faultRows = Enumerable.Range(0, GcapLocatorChooser.MaxDeviceRanges + 2).Select(i => ((long)i, SevenDigits.AddHours(-2 * i).AddTicks(i))).ToArray();
            var binaryKeys = new[] { SevenDigits, SevenDigits.AddMinutes(-5) };
            var auditRows = new[] { (Guid.NewGuid(), SevenDigits), (Guid.NewGuid(), SevenDigits.AddDays(-1)) };

            return new[]
            {
                GcapManifestEntry.ForInsertOnlyFeed(logRecords, 101, deviceRows.Length, SevenDigits, SevenDigits.AddTicks(5), GcapLocatorChooser.ChooseForDeviceFeed(logRecords, deviceRows)),
                GcapManifestEntry.ForInsertOnlyFeed(faultData, 102, faultRows.Length, SevenDigits, SevenDigits, GcapLocatorChooser.ChooseForDeviceFeed(faultData, faultRows)),
                GcapManifestEntry.ForInsertOnlyFeed(binaryData, 106, binaryKeys.Length, SevenDigits, SevenDigits, GcapLocatorChooser.ChooseForWindowsOnly(binaryData, binaryKeys)),
                GcapManifestEntry.ForInsertOnlyFeed(auditLogs, 103, auditRows.Length, SevenDigits, SevenDigits, GcapLocatorChooser.ChooseForKeyList(auditLogs, auditRows)),
                GcapManifestEntry.ForLocationIntent(GcapStreamCatalog.GetByTableName("FaultDataLocations2"), 7, T.AddTicks(1_234_560), SevenDigits.AddDays(-2), SevenDigits),
                GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("DVIRDefects2"), 104, 3, SevenDigits, SevenDigits.AddMinutes(1), SevenDigits.AddDays(-30), SevenDigits.AddDays(-29)),
                GcapManifestEntry.ForReference(GcapStreamCatalog.GetByTableName("Devices2"), 4, SevenDigits, SevenDigits, refreshStartedDbUtc),
                GcapManifestEntry.ForReference(GcapStreamCatalog.GetByTableName("Users2"), 2, SevenDigits, SevenDigits, null),
            };
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task InsertBatchEntry_ForEveryKind_ReadsBackExactlyWhatWasWritten(string provider)
        {
            await InsertAndReadBackAsync(provider, refreshStarted =>
            {
                var entries = EntriesOfEveryKind(refreshStarted);
                Assert.Equal(Enum.GetValues<GcapLocatorKind>(), entries.Select(entry => entry.Locator.Kind).Distinct().OrderBy(kind => kind));
                return entries;
            });
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task InsertBatchEntry_AtTheEndsOfTheDateTimeRange_ReadsBackExactlyWhatWasWritten(string provider)
        {
            // Year 1 is the retirement hold's far past, and a key just short of DateTime.MaxValue ceilings to it. Npgsql
            // writes the two as -infinity and infinity, and reads them back the same.
            await InsertAndReadBackAsync(provider, _ => new[]
            {
                GcapManifestEntry.ForPartitionedUpsert(GcapStreamCatalog.GetByTableName("ShipmentLogs2"), 105, 1, DateTime.MinValue, SevenDigits, DateTime.MinValue, DateTime.MaxValue.AddTicks(-1)),
            });
        }

        /// <summary>
        /// Inserts the entries inside a transaction, reads their rows back, rolls the transaction back, and asserts that
        /// each row holds exactly what its entry wrote.
        /// </summary>
        static async Task InsertAndReadBackAsync(string provider, Func<DateTime, GcapManifestEntry[]> buildEntries)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var providerType = GcapDatabaseTestSupport.ProviderType(provider);
            await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var writer = new GcapManifestWriter();
            if (providerType == DataAccessProviderType.PostgreSQL)
            {
                // A server installed with a local TimeZone: a UTC DateTime that Npgsql sent as timestamptz would be shifted
                // by this offset on its way into a timestamp column. The writer's typed parameters must not be.
                await connection.ExecuteAsync("SET LOCAL TIME ZONE 'Asia/Kathmandu';", transaction: transaction);
            }

            var lastIdBefore = await LastManifestIdAsync(connection, transaction, providerType);
            var refreshStarted = await writer.ReadDatabaseUtcNowAsync(connection, transaction, providerType, CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            var entries = buildEntries(refreshStarted);
            foreach (var entry in entries)
            {
                await writer.InsertBatchEntryAsync(connection, transaction, providerType, entry, CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            }
            var insertsEnded = await writer.ReadDatabaseUtcNowAsync(connection, transaction, providerType, CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            var rows = await ManifestRowsAfterAsync(connection, transaction, providerType, lastIdBefore);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);

            Assert.Equal(entries.Length, rows.Count);
            for (var i = 0; i < entries.Length; i++)
            {
                AssertRowMatchesEntry(entries[i], rows[i], refreshStarted, insertsEnded);
            }
        }

        [Fact]
        public async Task InsertBatchEntry_OnPostgreSqlAsTheAdaptersRole_NeedsOnlyItsGrants()
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync("PostgreSQL");
            await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var writer = new GcapManifestWriter();
            await connection.ExecuteAsync("SET LOCAL ROLE geotabadapter_client;", transaction: transaction);
            Assert.Equal("geotabadapter_client", await connection.ExecuteScalarAsync<string>("SELECT current_user;", transaction: transaction));

            var refreshStarted = await writer.ReadDatabaseUtcNowAsync(connection, transaction, DataAccessProviderType.PostgreSQL, CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            foreach (var entry in EntriesOfEveryKind(refreshStarted))
            {
                await writer.InsertBatchEntryAsync(connection, transaction, DataAccessProviderType.PostgreSQL, entry, CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            }

            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ReadDatabaseUtcNow_ReturnsTheDatabasesClockInUtcAsUnspecified(string provider)
        {
            await using var connection = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var writer = new GcapManifestWriter();

            var before = DateTime.UtcNow;
            var databaseUtcNow = await writer.ReadDatabaseUtcNowAsync(connection, null, GcapDatabaseTestSupport.ProviderType(provider), CommandTimeoutSeconds, TestContext.Current.CancellationToken);
            var after = DateTime.UtcNow;

            // The scratch databases run on this machine, so the clocks agree to well within a minute.
            Assert.Equal(DateTimeKind.Unspecified, databaseUtcNow.Kind);
            Assert.InRange(databaseUtcNow, before.AddMinutes(-1), after.AddMinutes(1));
        }

        static void AssertRowMatchesEntry(GcapManifestEntry entry, DbGcapBatchManifest row, DateTime refreshStarted, DateTime insertsEnded)
        {
            var table = entry.Stream.TableName;
            Assert.Equal(table, row.TableName);
            Assert.Equal(entry.Stream.ServiceId, row.ServiceId);
            Assert.Equal(entry.EntryKind, row.EntryKind);
            Assert.Equal(entry.FeedVersion, row.FeedVersion);
            Assert.Equal(entry.RecordCount, row.RecordCount);
            AssertSameTicks(entry.StampMin, row.StampMin, $"{table}.StampMin");
            AssertSameTicks(entry.StampMax, row.StampMax, $"{table}.StampMax");
            AssertSameTicks(entry.KeyMin, row.KeyMin, $"{table}.KeyMin");
            AssertSameTicks(entry.KeyMax, row.KeyMax, $"{table}.KeyMax");
            AssertSameTicks(entry.BracketMin, row.BracketMin, $"{table}.BracketMin");
            Assert.Equal((short)entry.Locator.Kind, row.LocatorKind);
            Assert.Equal(entry.LocatorBytes, row.Locator);

            var decoded = GcapLocatorCodec.Decode((GcapLocatorKind)row.LocatorKind, row.Locator);
            Assert.Equal(entry.Locator.DeviceRanges, decoded.DeviceRanges);
            Assert.Equal(entry.Locator.Keys, decoded.Keys);
            Assert.Equal(entry.Locator.Windows, decoded.Windows);

            if (entry.BracketMin == null)
            {
                Assert.Null(row.BracketMax);
            }
            else
            {
                Assert.NotNull(row.BracketMax);
                Assert.InRange(row.BracketMax.Value, refreshStarted + GcapManifestEntry.BracketMargin, insertsEnded + GcapManifestEntry.BracketMargin);
            }
            Assert.InRange(row.RecordCreationTimeUtc, refreshStarted, insertsEnded);
        }

        static void AssertSameTicks(DateTime? expected, DateTime? actual, string what)
        {
            Assert.True(expected?.Ticks == actual?.Ticks, $"{what}: wrote {expected:O}, read back {actual:O}.");
        }

        static async Task<long> LastManifestIdAsync(DbConnection connection, DbTransaction transaction, DataAccessProviderType providerType)
        {
            var table = GcapDatabaseObjectNames.Qualify(GcapDatabaseObjectNames.BatchManifestTableName, providerType);
            return await connection.ExecuteScalarAsync<long>($"SELECT COALESCE(MAX({Quote("id", providerType)}), 0) FROM {table};", transaction: transaction);
        }

        static async Task<List<DbGcapBatchManifest>> ManifestRowsAfterAsync(DbConnection connection, DbTransaction transaction, DataAccessProviderType providerType, long lastIdBefore)
        {
            var table = GcapDatabaseObjectNames.Qualify(GcapDatabaseObjectNames.BatchManifestTableName, providerType);
            var id = Quote("id", providerType);
            var rows = await connection.QueryAsync<DbGcapBatchManifest>($"SELECT * FROM {table} WHERE {id} > @LastIdBefore ORDER BY {id};", new { LastIdBefore = lastIdBefore }, transaction);
            return rows.ToList();
        }

        static string Quote(string name, DataAccessProviderType providerType)
        {
            return providerType == DataAccessProviderType.PostgreSQL ? $"\"{name}\"" : $"[{name}]";
        }
    }
}
