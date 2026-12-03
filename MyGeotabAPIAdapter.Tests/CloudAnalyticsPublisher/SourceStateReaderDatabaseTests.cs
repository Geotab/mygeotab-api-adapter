using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The small reads of the adapter's tables, on both engines as the publisher's role where the engine allows: the clear
    /// fingerprint, the adapter database's version, the tracking rows, a table's lowest key and the database's clock; each
    /// read waits for a closed gate. Opt-in: skipped without the engine's connection string.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public class SourceStateReaderDatabaseTests
    {
        static CancellationToken Token => TestContext.Current.CancellationToken;

        static async Task<(SourceStateReader Reader, ReadGate Gate)> CreateAsync(string provider)
        {
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: provider == "SQLServer" ? null : "geotabpublisher_client", sqlServerUser: provider == "SQLServer" ? "geotabpublisher_client" : null);
            var gate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(context));
            gate.Open();
            return (new SourceStateReader(context, gate), gate);
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheClearFingerprint_IsTheOldestVersionRowsTime(string provider)
        {
            var (reader, _) = await CreateAsync(provider);
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var sqlServer = provider == "SQLServer";
            var table = sqlServer ? "[dbo].[MyGeotabVersionInfo2]" : "public.\"MyGeotabVersionInfo2\"";
            var column = sqlServer ? "[RecordCreationTimeUtc]" : "\"RecordCreationTimeUtc\"";
            var name = sqlServer ? "[DatabaseName]" : "\"DatabaseName\"";
            var existing = await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table};");
            if (existing != 0)
            {
                Assert.Skip("The scratch database holds version rows of its own.");
            }
            var insert = $"INSERT INTO {table} ({name}, {(sqlServer ? "[Server], [DatabaseVersion], [ApplicationBuild], [ApplicationBranch], [ApplicationCommit], [GoTalkVersion]" : "\"Server\", \"DatabaseVersion\", \"ApplicationBuild\", \"ApplicationBranch\", \"ApplicationCommit\", \"GoTalkVersion\"")}, {column}) VALUES (@Name, 'my.geotab.com', '1', '1', 'main', 'abc', '1', @Created);";
            try
            {
                Assert.Null(await reader.ReadClearFingerprintAsync(Token));
                await admin.ExecuteAsync(insert, new DynamicParameters(new { Name = "contract_test_b" }).AddDateTime("Created", new DateTime(2026, 2, 1, 8, 0, 0).AddTicks(10)));
                await admin.ExecuteAsync(insert, new DynamicParameters(new { Name = "contract_test_a" }).AddDateTime("Created", new DateTime(2026, 1, 5, 10, 30, 0).AddTicks(1234560)));
                var fingerprint = await reader.ReadClearFingerprintAsync(Token);
                Assert.Equal(new DateTime(2026, 1, 5, 10, 30, 0).AddTicks(1234560), fingerprint);
                Assert.Equal(DateTimeKind.Utc, fingerprint.Value.Kind);
            }
            finally
            {
                await admin.ExecuteAsync($"DELETE FROM {table} WHERE {name} LIKE 'contract_test_%';");
            }
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task TheVersionTrackingRowsAndClock_ReadAsTheDatabaseHasThem(string provider)
        {
            var (reader, _) = await CreateAsync(provider);
            Assert.Equal("5.3.0.0", await reader.ReadAdapterDatabaseVersionAsync(Token));
            var tracking = await reader.ReadTrackingRowsAsync(Token);
            Assert.All(tracking, row => Assert.False(string.IsNullOrEmpty(row.ServiceId)));
            Assert.All(tracking, row => Assert.Equal(DateTimeKind.Utc, row.RecordLastChangedUtc.Kind));
            var now = await reader.ReadDatabaseUtcNowAsync(Token);
            Assert.Equal(DateTimeKind.Utc, now.Kind);
            Assert.InRange(now, TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(-5), TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(5));
        }

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task ATablesLowestKey_IsItsLowestPartitionKey_OfProcessedRowsOnlyForALocationTable_AndNullWhenItsEmpty(string provider)
        {
            var (reader, _) = await CreateAsync(provider);
            await using var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            foreach (var table in new[] { "AuditLogs2", "StatusDataLocations2", "BinaryData2" })
            {
                if (await admin.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {AdapterTablesDatabaseSupport.TableName(provider, table)};") != 0)
                {
                    Assert.Skip($"The scratch database holds {table} rows of its own.");
                }
            }
            try
            {
                await OtherTablesDatabaseSupport.PrepareAsync(admin, provider);
                Assert.Null(await reader.ReadLowestKeyAsync(TableDeclarations.AuditLogs2, Token));
                foreach (var (number, key) in new[] { (1, Utc(2025, 3, 4, 5, 6, 7)), (2, Utc(2024, 11, 30, 23, 59, 58)) })
                {
                    await OtherTablesDatabaseSupport.InsertAsync(admin, provider, "AuditLogs2", new Dictionary<string, object> { ["id"] = new Guid($"00000000-0000-0000-0000-{number:D12}"), ["GeotabId"] = $"{OtherTablesDatabaseSupport.GeotabIdPrefix}-audit-{number}", ["DateTime"] = key, ["RecordCreationTimeUtc"] = ReadPlanScenario.Stamp });
                }
                // The lowest location isn't processed yet, so an export doesn't read it.
                await OtherTablesDatabaseSupport.InsertLocationAsync(admin, provider, OtherTablesDatabaseSupport.FirstLocationId + 1, Utc(2025, 1, 2, 3, 4, 5), ReadPlanScenario.Stamp, processed: false);
                await OtherTablesDatabaseSupport.InsertLocationAsync(admin, provider, OtherTablesDatabaseSupport.FirstLocationId + 2, Utc(2025, 2, 3, 4, 5, 6), ReadPlanScenario.Stamp, processed: true);
                await OtherTablesDatabaseSupport.InsertLocationAsync(admin, provider, OtherTablesDatabaseSupport.FirstLocationId + 3, Utc(2025, 5, 6, 7, 8, 9), ReadPlanScenario.Stamp, processed: true);

                var audit = await reader.ReadLowestKeyAsync(TableDeclarations.AuditLogs2, Token);
                Assert.Equal(Utc(2024, 11, 30, 23, 59, 58), audit);
                Assert.Equal(DateTimeKind.Utc, audit.Value.Kind);
                Assert.Equal(Utc(2025, 2, 3, 4, 5, 6), await reader.ReadLowestKeyAsync(TableDeclarations.StatusDataLocations2, Token));
                Assert.Null(await reader.ReadLowestKeyAsync(TableDeclarations.BinaryData2, Token));
            }
            finally
            {
                await OtherTablesDatabaseSupport.CleanUpAsync(admin, provider);
            }
        }

        static DateTime Utc(int year, int month, int day, int hour, int minute, int second) => new(year, month, day, hour, minute, second, DateTimeKind.Utc);

        [Theory]
        [InlineData("PostgreSQL")]
        [InlineData("SQLServer")]
        public async Task AReadWaitsWhileTheGateIsClosed(string provider)
        {
            var (reader, gate) = await CreateAsync(provider);
            gate.Close();
            var read = reader.ReadAdapterDatabaseVersionAsync(Token);
            await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Token);
            Assert.False(read.IsCompleted);
            Assert.Equal(0, gate.OpenReadCount);

            gate.Open();
            Assert.Equal("5.3.0.0", await read.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Token));
            Assert.Equal(0, gate.OpenReadCount);
        }
    }
}
