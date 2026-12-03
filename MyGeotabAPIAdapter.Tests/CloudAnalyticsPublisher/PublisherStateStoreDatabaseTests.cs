using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The contract on a real <c>gcap</c>, as the publisher's role on PostgreSQL and as the test login on SQL Server, with
    /// what only a database can show: date-times unmoved by the session's time zone, and SQL Server's seventh digit kept.
    /// Opt-in: skipped without the engine's connection string. Each test removes its rows and puts the instance row back.
    /// </summary>
    [Collection(nameof(GcapDatabaseTestCollection))]
    public abstract class PublisherStateStoreDatabaseTests : PublisherStateContractTests, IAsyncDisposable
    {
        readonly string provider;
        DbConnection admin;
        PublisherStateStore state;
        ManifestStore manifest;
        InstanceSnapshot snapshot;

        protected PublisherStateStoreDatabaseTests(string provider)
        {
            this.provider = provider;
        }

        bool IsSqlServer => provider == "SQLServer";

        protected override IPublisherStateStore State => state;

        protected override IManifestStore Manifest => manifest;

        string Gcap(string table) => IsSqlServer ? $"[gcap].[{table}]" : $"gcap.\"{table}\"";

        string Column(string column) => IsSqlServer ? $"[{column}]" : $"\"{column}\"";

        string Now => IsSqlServer ? "SYSUTCDATETIME()" : "(clock_timestamp() AT TIME ZONE 'UTC')";

        protected override async Task PrepareAsync() => await PrepareAsync(null);

        async Task PrepareAsync(string postgreSqlTimeZone)
        {
            admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            var context = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: IsSqlServer ? null : "geotabpublisher_client", postgreSqlTimeZone: postgreSqlTimeZone, sqlServerUser: IsSqlServer ? "geotabpublisher_client" : null);
            state = new PublisherStateStore(context);
            manifest = new ManifestStore(context);
            snapshot = await admin.QuerySingleAsync<InstanceSnapshot>($"SELECT {Column("DestinationId")}, {Column("SourceName")}, {Column("ClearFingerprintUtc")}, {Column("PendingGeneration")}, {Column("PendingGenerationToken")}, {Column("PendingGenerationReason")}, {Column("ResetPending")}, {Column("LastResetUtc")}, {Column("LastReexportRequestId")}, {Column("LastAppliedLogNumber")} FROM {Gcap("PublisherInstance")} WHERE {Column("id")} = 1;");
            await CleanAsync();
            await admin.ExecuteAsync($"UPDATE {Gcap("PublisherInstance")} SET {Column("DestinationId")} = NULL, {Column("SourceName")} = NULL, {Column("ClearFingerprintUtc")} = NULL, {Column("PendingGeneration")} = NULL, {Column("PendingGenerationToken")} = NULL, {Column("PendingGenerationReason")} = NULL, {Column("ResetPending")} = {(IsSqlServer ? "0" : "false")}, {Column("LastAppliedLogNumber")} = NULL WHERE {Column("id")} = 1;");
        }

        async Task CleanAsync()
        {
            await admin.ExecuteAsync($"DELETE FROM {Gcap("PendingFile")}; DELETE FROM {Gcap("PendingCycle")};");
            foreach (var (table, column) in new[] { ("StreamProgress", "TableName"), ("ExportRun", "TableName"), ("PublishedTable", "TableName"), ("WriterStatus", "ServiceId"), ("BatchManifest", "TableName"), ("PurgeSummary", "TableName"), ("WriterGap", "TableName") })
            {
                await admin.ExecuteAsync($"DELETE FROM {Gcap(table)} WHERE {Column(column)} LIKE 'ContractTest%';");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (admin == null)
            {
                return;
            }
            await CleanAsync();
            var parameters = new DynamicParameters(new { snapshot.DestinationId, snapshot.SourceName, snapshot.PendingGeneration, snapshot.PendingGenerationToken, snapshot.PendingGenerationReason, snapshot.ResetPending, snapshot.LastReexportRequestId, snapshot.LastAppliedLogNumber })
                .AddDateTime("ClearFingerprintUtc", snapshot.ClearFingerprintUtc)
                .AddDateTime("LastResetUtc", snapshot.LastResetUtc);
            await admin.ExecuteAsync($"UPDATE {Gcap("PublisherInstance")} SET {Column("DestinationId")} = @DestinationId, {Column("SourceName")} = @SourceName, {Column("ClearFingerprintUtc")} = @ClearFingerprintUtc, {Column("PendingGeneration")} = @PendingGeneration, {Column("PendingGenerationToken")} = @PendingGenerationToken, {Column("PendingGenerationReason")} = @PendingGenerationReason, {Column("ResetPending")} = @ResetPending, {Column("LastResetUtc")} = @LastResetUtc, {Column("LastReexportRequestId")} = @LastReexportRequestId, {Column("LastAppliedLogNumber")} = @LastAppliedLogNumber WHERE {Column("id")} = 1;", parameters);
            await admin.DisposeAsync();
        }

        protected override async Task<long> AddManifestEntryAsync(ManifestEntry entry)
        {
            var parameters = new DynamicParameters(new { entry.TableName, entry.ServiceId, entry.EntryKind, entry.FeedVersion, entry.RecordCount, LocatorKind = (short)entry.LocatorKind, entry.Locator })
                .AddDateTime("StampMin", entry.StampMin)
                .AddDateTime("StampMax", entry.StampMax)
                .AddDateTime("BracketMin", entry.BracketMin)
                .AddDateTime("BracketMax", entry.BracketMax)
                .AddDateTime("KeyMin", entry.KeyMin)
                .AddDateTime("KeyMax", entry.KeyMax);
            var columns = $"{Column("TableName")}, {Column("ServiceId")}, {Column("EntryKind")}, {Column("FeedVersion")}, {Column("RecordCount")}, {Column("StampMin")}, {Column("StampMax")}, {Column("BracketMin")}, {Column("BracketMax")}, {Column("KeyMin")}, {Column("KeyMax")}, {Column("LocatorKind")}, {Column("Locator")}";
            var values = "@TableName, @ServiceId, @EntryKind, @FeedVersion, @RecordCount, @StampMin, @StampMax, @BracketMin, @BracketMax, @KeyMin, @KeyMax, @LocatorKind, @Locator";
            var text = IsSqlServer
                ? $"INSERT INTO {Gcap("BatchManifest")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("BatchManifest")} ({columns}) VALUES ({values}) RETURNING \"id\";";
            return await admin.ExecuteScalarAsync<long>(text, parameters);
        }

        protected override Task AddExportRunAsync(string tableName, int runNumber, short runState)
        {
            return admin.ExecuteAsync($"INSERT INTO {Gcap("ExportRun")} ({Column("TableName")}, {Column("RunNumber")}, {Column("Kind")}, {Column("Reason")}, {Column("Generation")}, {Column("PositionTag")}, {Column("NextChunkNumber")}, {Column("RecordsWritten")}, {Column("State")}, {Column("RegisteredUtc")}) VALUES (@TableName, @RunNumber, 2, 'first publish', 20261022091500, @RunNumber, 1, 0, @State, {Now});", new { TableName = tableName, RunNumber = runNumber, State = runState });
        }

        protected override Task<short> ReadExportRunStateAsync(string tableName, int runNumber)
        {
            return admin.ExecuteScalarAsync<short>($"SELECT {Column("State")} FROM {Gcap("ExportRun")} WHERE {Column("TableName")} = @TableName AND {Column("RunNumber")} = @RunNumber;", new { TableName = tableName, RunNumber = runNumber });
        }

        protected override Task SetPublishedTableAsync(string tableName, DateTime? skippedKeyMin, bool enabled = true, DateTime? enabledChangedUtc = null)
        {
            var parameters = new DynamicParameters(new { TableName = tableName, Enabled = enabled }).AddDateTime("SkippedKeyMin", skippedKeyMin).AddDateTime("EnabledChangedUtc", enabledChangedUtc);
            return admin.ExecuteAsync($"INSERT INTO {Gcap("PublishedTable")} ({Column("TableName")}, {Column("Enabled")}, {Column("EnabledChangedUtc")}, {Column("SkippedKeyMin")}, {Column("RecordLastChangedUtc")}) VALUES (@TableName, @Enabled, COALESCE(@EnabledChangedUtc, {Now}), @SkippedKeyMin, {Now});", parameters);
        }

        protected override async Task<DateTime?> ReadSkippedKeyMinAsync(string tableName)
        {
            return await admin.ExecuteScalarAsync<DateTime?>($"SELECT {Column("SkippedKeyMin")} FROM {Gcap("PublishedTable")} WHERE {Column("TableName")} = @TableName;", new { TableName = tableName });
        }

        protected override Task AddWriterStatusAsync(WriterStatusRow row)
        {
            var parameters = new DynamicParameters(new { row.ServiceId, row.MachineName, row.Enabled })
                .AddDateTime("LastTrackingUtc", row.LastTrackingUtc)
                .AddDateTime("HeartbeatUtc", row.HeartbeatUtc)
                .AddDateTime("StoppedUtc", row.StoppedUtc)
                .AddDateTime("StartedUtc", row.StartedUtc);
            return admin.ExecuteAsync($"INSERT INTO {Gcap("WriterStatus")} ({Column("ServiceId")}, {Column("MachineName")}, {Column("AdapterVersion")}, {Column("Enabled")}, {Column("StartedUtc")}, {Column("HeartbeatUtc")}, {Column("StoppedUtc")}, {Column("LastTrackingUtc")}, {Column("RecordLastChangedUtc")}) VALUES (@ServiceId, @MachineName, '5.3.0.0', @Enabled, @StartedUtc, @HeartbeatUtc, @StoppedUtc, @LastTrackingUtc, {Now});", parameters);
        }

        protected override Task SetResetPendingAsync(bool resetPending)
        {
            return admin.ExecuteAsync($"UPDATE {Gcap("PublisherInstance")} SET {Column("ResetPending")} = @ResetPending WHERE {Column("id")} = 1;", new { ResetPending = resetPending });
        }

        protected override async Task<DateTime?> ReadExportRunCompletedUtcAsync(string tableName, int runNumber)
        {
            var completed = await admin.ExecuteScalarAsync<DateTime?>($"SELECT {Column("CompletedUtc")} FROM {Gcap("ExportRun")} WHERE {Column("TableName")} = @TableName AND {Column("RunNumber")} = @RunNumber;", new { TableName = tableName, RunNumber = runNumber });
            return completed is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;
        }

        protected override Task<long> AddPurgeSummaryAsync(PurgeSummaryRow summary)
        {
            var parameters = new DynamicParameters(new { summary.TableName, summary.ServiceId, summary.FirstManifestId, summary.LastManifestId, summary.BatchCount, summary.RecordCountTotal, summary.KeyRanges })
                .AddDateTime("StampMin", summary.StampMin)
                .AddDateTime("StampMax", summary.StampMax)
                .AddDateTime("KeyMin", summary.KeyMin)
                .AddDateTime("KeyMax", summary.KeyMax);
            var columns = $"{Column("TableName")}, {Column("ServiceId")}, {Column("FirstManifestId")}, {Column("LastManifestId")}, {Column("BatchCount")}, {Column("RecordCountTotal")}, {Column("StampMin")}, {Column("StampMax")}, {Column("KeyMin")}, {Column("KeyMax")}, {Column("KeyRanges")}";
            const string values = "@TableName, @ServiceId, @FirstManifestId, @LastManifestId, @BatchCount, @RecordCountTotal, @StampMin, @StampMax, @KeyMin, @KeyMax, @KeyRanges";
            return admin.ExecuteScalarAsync<long>(IsSqlServer
                ? $"INSERT INTO {Gcap("PurgeSummary")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("PurgeSummary")} ({columns}) VALUES ({values}) RETURNING \"id\";", parameters);
        }

        protected override async Task<IReadOnlyList<(string Table, string Service, long FirstId)>> ReadPurgeSummariesAsync()
        {
            var rows = await admin.QueryAsync<(string, string, long)>($"SELECT {Column("TableName")}, {Column("ServiceId")}, {Column("FirstManifestId")} FROM {Gcap("PurgeSummary")} WHERE {Column("TableName")} LIKE 'ContractTest%' ORDER BY {Column("FirstManifestId")};");
            return rows.ToList();
        }

        protected override Task<long> AddWriterGapAsync(WriterGapRow row)
        {
            var parameters = new DynamicParameters(new { row.ServiceId, row.TableName, row.MachineName })
                .AddDateTime("AnnouncedUtc", row.AnnouncedUtc)
                .AddDateTime("UnannouncedUtc", row.UnannouncedUtc);
            var columns = $"{Column("ServiceId")}, {Column("TableName")}, {Column("MachineName")}, {Column("AnnouncedUtc")}, {Column("UnannouncedUtc")}";
            const string values = "@ServiceId, @TableName, @MachineName, @AnnouncedUtc, @UnannouncedUtc";
            return admin.ExecuteScalarAsync<long>(IsSqlServer
                ? $"INSERT INTO {Gcap("WriterGap")} ({columns}) OUTPUT INSERTED.[id] VALUES ({values});"
                : $"INSERT INTO {Gcap("WriterGap")} ({columns}) VALUES ({values}) RETURNING \"id\";", parameters);
        }

        [Fact]
        public async Task DateTimes_KeepTheirValue_WhateverTheSessionsTimeZone()
        {
            if (IsSqlServer)
            {
                Assert.Skip("A PostgreSQL session's time zone; SQL Server has none.");
            }
            await PrepareAsync("Asia/Kathmandu");
            var fingerprint = Utc(2026, 1, 5, 10, 30, 0, 123456);
            await State.RecordClearFingerprintAsync(fingerprint, Token);
            Assert.Equal(fingerprint, (await State.ReadInstanceAsync(Token)).ClearFingerprintUtc);
            // What the database stored is the value itself, not a value shifted by the session's +05:45.
            Assert.Equal(new DateTime(2026, 1, 5, 10, 30, 0).AddTicks(1234560), await admin.ExecuteScalarAsync<DateTime>("SELECT \"ClearFingerprintUtc\" FROM gcap.\"PublisherInstance\" WHERE \"id\" = 1;"));

            var id = await AddManifestEntryAsync(Entry(TableA, ServiceA));
            var entry = await Manifest.ReadEntryAsync(id, Token);
            Assert.Equal(Entry(TableA, ServiceA).StampMin, entry.StampMin);
            Assert.Equal(Entry(TableA, ServiceA).KeyMax, entry.KeyMax);
        }

        [Fact]
        public async Task ASummarysHoldOnRetirement_PassesToItsRepairs_WhenTheyAreRegistered()
        {
            await PrepareAsync();
            var summary = await AddPurgeSummaryAsync(TableA, ServiceA, 101, 140, Utc(2026, 9, 1));
            Assert.Equal([("purged batches awaiting repair", Utc(2026, 9, 1))], await RetirementHoldsAsync(TableA));
            var repairs = new[] { (Min: Utc(2026, 9, 1), Max: Utc(2026, 9, 1, 12)), (Min: Utc(2026, 9, 2), Max: Utc(2026, 9, 2)) }
                .Select((window, index) => new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.PurgeSummary, KeyMin: window.Min, KeyMax: window.Max), index + 1, 20261023093000, 140))
                .ToList();

            await State.RegisterRunsAsync(repairs, [summary], Token);

            Assert.Equal([("repair in progress", Utc(2026, 9, 1))], await RetirementHoldsAsync(TableA));
        }

        [Fact]
        public async Task AWriterGapsHoldOnRetirement_PassesToItsRepair_WhenItsRegistered_AndStaysOnceItEnds()
        {
            await PrepareAsync();
            var gap = await AddWriterGapAsync(new WriterGapRow(0, ServiceA, TableA, "ADAPTER-7", Utc(2026, 10, 1, 8), Utc(2026, 10, 1, 9)));
            Assert.Equal([("writer gap awaiting repair", DateTime.MinValue)], await RetirementHoldsAsync(TableA));
            var open = new NewExportRun(new RunRequest(TableA, RunKind.Repair, RunReasons.WriterGap, KeyMin: Utc(2026, 9, 1, 7, 45), StampMin: Utc(2026, 10, 1, 7, 45), GapDetail: "{}"), 1, 20261023093000, 0);

            await State.RegisterRunsAsync([open], new RunConsumption([], [gap], []), Token);
            Assert.Equal([("repair in progress", Utc(2026, 9, 1, 7, 45))], await RetirementHoldsAsync(TableA));

            await State.RegisterRunsAsync([], new RunConsumption([], [], [new RepairBoundsChange(TableA, 1, Utc(2026, 10, 1, 7, 45), Utc(2026, 9, 1, 7, 45), Utc(2026, 10, 1, 9, 15), Utc(2026, 10, 1, 9, 15), "{}")]), Token);
            Assert.Equal([("repair in progress", Utc(2026, 9, 1, 7, 45))], await RetirementHoldsAsync(TableA));
        }

        async Task<List<(string Reason, DateTime HoldFrom)>> RetirementHoldsAsync(string table)
        {
            var rows = await admin.QueryAsync<(string, DateTime)>($"SELECT {Column("Reason")}, {Column("HoldFrom")} FROM {Gcap("RetirementHold")} WHERE {Column("TableName")} = @Table;", new { Table = table });
            return rows.Select(row => (row.Item1, row.Item2)).OrderBy(row => row.Item1, StringComparer.Ordinal).ToList();
        }

        [Fact]
        public async Task OnSqlServer_TheSeventhDigitIsKept()
        {
            if (IsSqlServer == false)
            {
                Assert.Skip("PostgreSQL keeps microseconds.");
            }
            await PrepareAsync();
            var fingerprint = Utc(2026, 1, 5, 10, 30, 0).AddTicks(1234567);
            await State.RecordClearFingerprintAsync(fingerprint, Token);
            Assert.Equal(fingerprint.Ticks, (await State.ReadInstanceAsync(Token)).ClearFingerprintUtc.Value.Ticks);
        }

        sealed class InstanceSnapshot
        {
            public Guid? DestinationId { get; set; }
            public string SourceName { get; set; }
            public DateTime? ClearFingerprintUtc { get; set; }
            public long? PendingGeneration { get; set; }
            public string PendingGenerationToken { get; set; }
            public string PendingGenerationReason { get; set; }
            public bool ResetPending { get; set; }
            public DateTime? LastResetUtc { get; set; }
            public string LastReexportRequestId { get; set; }
            public long? LastAppliedLogNumber { get; set; }
        }
    }

    public sealed class PublisherStateStorePostgreSqlTests() : PublisherStateStoreDatabaseTests("PostgreSQL");

    public sealed class PublisherStateStoreSqlServerTests() : PublisherStateStoreDatabaseTests("SQLServer");
}
