using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using MyGeotabAPIAdapter.Database;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The volume measurements' scenarios, each a set of manifest entries read as a cycle reads them.
    /// </summary>
    public sealed partial class VolumeMeasurementDatabaseTests
    {
        /// <summary>The streamed class A tables.</summary>
        static readonly TableDeclaration[] ClassA = [TableDeclarations.LogRecords2, TableDeclarations.StatusData2, TableDeclarations.FaultData2, TableDeclarations.BinaryData2, TableDeclarations.AuditLogs2];

        /// <summary>The location tables.</summary>
        static readonly TableDeclaration[] ClassL = [TableDeclarations.StatusDataLocations2, TableDeclarations.FaultDataLocations2];

        /// <summary>The minutes of steady state measured per class A table and episode.</summary>
        const int ClassAMinutes = 30;

        /// <summary>The minutes per location table and episode: each reads many hour slices.</summary>
        const int ClassLMinutes = 10;

        /// <summary>Plans are captured for every group whose number is a multiple of this.</summary>
        const int CaptureEvery = 10;

        // V1: the entries committed in each minute from from, a cycle's worth at the default cadence.
        static async Task SteadyStateAsync(VolumeMeasurer measurer, string episode, TableDeclaration table, DateTime from, int minutes, List<string> violations, Action<string> note, CancellationToken token)
        {
            var stream = GcapStreamCatalog.GetByTableName(table.TableName);
            var entries = await EntriesAsync(measurer, stream, from, from.AddMinutes(minutes), token);
            var group = 0;
            foreach (var minute in entries.GroupBy(entry => entry.RecordCreationTimeUtc.Ticks / TimeSpan.TicksPerMinute).OrderBy(minute => minute.Key))
            {
                group = await MeasureCycleAsync(measurer, "V1", episode, table, stream, minute.ToList(), group, violations, token);
            }
            note($"V1 {episode} {table.TableName}: {entries.Count} entries, {group} groups");
        }

        // V2 and V3: the entries committed from from to to, read from the first in pages, as a publisher catching up does.
        static async Task BacklogAsync(VolumeMeasurer measurer, string scenario, string episode, TableDeclaration table, DateTime from, DateTime to, List<string> violations, Action<string> note, CancellationToken token)
        {
            var stream = GcapStreamCatalog.GetByTableName(table.TableName);
            var entries = await EntriesAsync(measurer, stream, from, to, token);
            var group = 0;
            foreach (var page in entries.Chunk(StreamGrouper.PageSize))
            {
                group = await MeasureCycleAsync(measurer, scenario, episode, table, stream, page, group, violations, token, captureAll: scenario == "V3");
            }
            note($"{scenario} {episode} {table.TableName}: {entries.Count} entries, {group} groups");
        }

        // A cycle's reading of a page: for a location stream the counts over the whole page first, as the settle rule
        // needs them, then each group's statements; for the rest, the groups. Returns the next group's number.
        static async Task<int> MeasureCycleAsync(VolumeMeasurer measurer, string scenario, string episode, TableDeclaration table, GcapStream stream, IReadOnlyList<ManifestEntry> page, int group, List<string> violations, CancellationToken token, bool captureAll = false)
        {
            var capture = captureAll || group % CaptureEvery == 0;
            var countStatements = 0;
            double countMilliseconds = 0;
            long countCandidates = 0;
            if (stream.TableClass == GcapTableClass.Location)
            {
                var counted = new Dictionary<DateTime, long>();
                var index = 0;
                foreach (var count in ReadPlanner.PlanLocationCounts(table, page))
                {
                    var (result, rows) = await measurer.MeasureCountAsync(scenario, episode, group, index++, count, capture, token);
                    countStatements++;
                    countMilliseconds += result.Milliseconds;
                    countCandidates += result.Candidates;
                    foreach (var (stamp, rowsCounted) in rows)
                    {
                        counted[stamp] = counted.GetValueOrDefault(stamp) + rowsCounted;
                    }
                }
                // Every intent the generator wrote is whole: exactly its rows carry its stamp.
                foreach (var intent in page.Where(intent => counted.GetValueOrDefault(intent.StampMin) != intent.RecordCount))
                {
                    violations.Add($"{table.TableName} intent {intent.Id}: {counted.GetValueOrDefault(intent.StampMin)} row(s) carry its stamp, not {intent.RecordCount}.");
                }
            }
            var first = true;
            foreach (var entryGroup in StreamGrouper.Group(page))
            {
                var statements = ReadPlanner.Plan(table, stream, entryGroup.Entries).Statements;
                long returned = 0;
                long candidates = 0;
                double milliseconds = 0;
                for (var index = 0; index < statements.Count; index++)
                {
                    var result = await measurer.MeasureReadAsync(scenario, episode, group, index, statements[index], capture, token);
                    returned += result.Rows;
                    candidates += result.Candidates;
                    milliseconds += result.Milliseconds;
                    if (scenario == "V1" && measurer.FirstOfItsShape(statements[index]))
                    {
                        await measurer.GenericPlanAsync($"V5-{table.TableName}-{statements[index].Shape}", statements[index], token);
                    }
                }
                if (returned != entryGroup.RecordCount)
                {
                    violations.Add($"{scenario} {episode} {table.TableName} group {group}: {returned} row(s) returned for {entryGroup.RecordCount} published.");
                }
                var kinds = string.Join(",", entryGroup.Entries.GroupBy(entry => entry.LocatorKind).OrderBy(kind => kind.Key).Select(kind => $"{kind.Key}:{kind.Count()}"));
                var windows = entryGroup.Entries.Where(entry => entry.LocatorKind == GcapLocatorKind.MergedWindows && entry.Locator != null).Sum(entry => (entry.Locator.Length - 1) / 16);
                var slices = statements.Count(statement => statement.Shape is ReadShape.Window or ReadShape.Location);
                await measurer.RecordAsync(new VolumeMeasurer.GroupResult(scenario, episode, table.TableName, group, entryGroup.Entries.Count, entryGroup.RecordCount, returned,
                    first ? countStatements : 0, statements.Count, slices, candidates, first ? countMilliseconds : 0, milliseconds, kinds, windows, first ? countCandidates : 0));
                first = false;
                group++;
            }
            return group;
        }

        // V4: export pages of the table at the start, the middle and the end of its data, as an initial export reads them,
        // in its first period.
        static async Task ExportPagesAsync(VolumeMeasurer measurer, string provider, TableDeclaration table, DateTime start, DateTime t0, Action<string> note, CancellationToken token)
        {
            var pagingKey = provider == "SQLServer" ? table.SqlServerPagingKey : table.PostgreSqlPagingKey;
            var exportPeriod = await measurer.FirstExportPeriodAsync(table, token);
            var period = exportPeriod.Keys;
            note($"V4 {table.TableName}: the first period from {period.From?.Value:O} to {(period.To is KeyBound end ? end.Value.ToString("O", CultureInfo.InvariantCulture) : "no end")}");
            var points = new List<(string Name, OrderKey After)> { ("start", null) };
            foreach (var (name, fraction) in new[] { ("middle", 0.5), ("end", 0.99) })
            {
                points.Add((name, await PagingPointAsync(measurer, provider, table, start, t0, fraction)));
            }
            var index = 0;
            foreach (var (name, after) in points)
            {
                var result = await measurer.MeasureReadAsync("V4", name, 0, index++, ReadStatement.ForPage(table, pagingKey, period, after, RunReadingPageSize), capturePlan: true, token);
                note($"V4 {table.TableName} {name}: {result.Rows} rows in {result.Milliseconds:F0} ms");
            }
        }

        // The run reader's page size.
        const int RunReadingPageSize = 10_000;

        // The paging key's values at a fraction of the table's span: by id for a key of the id alone, by time for one of
        // (DateTime, id).
        static async Task<OrderKey> PagingPointAsync(VolumeMeasurer measurer, string provider, TableDeclaration table, DateTime start, DateTime t0, double fraction)
        {
            var name = AdapterTablesDatabaseSupport.TableName(provider, table.TableName);
            var pagingKey = provider == "SQLServer" ? table.SqlServerPagingKey : table.PostgreSqlPagingKey;
            var sqlServer = provider == "SQLServer";
            if (pagingKey.SequenceEqual(["id"]))
            {
                // The generated rows' ids, below those the adapter's side writes.
                var (low, high) = await measurer.Admin.QuerySingleAsync<(long, long)>($"SELECT MIN({Q(provider, "id")}), MAX({Q(provider, "id")}) FROM {name} WHERE {Q(provider, "id")} < @AdapterSide;", new { AdapterSide = AdapterSideFirstLogRecordId }, commandTimeout: 0);
                var id = await measurer.Admin.ExecuteScalarAsync<long>(sqlServer
                    ? $"SELECT TOP (1) [id] FROM {name} WHERE [id] >= @Id ORDER BY [id];"
                    : $"SELECT \"id\" FROM {name} WHERE \"id\" >= @Id ORDER BY \"id\" LIMIT 1;", new { Id = low + (long)((high - low) * fraction) }, commandTimeout: 0);
                return new OrderKey([id]);
            }
            Assert.Equal(["DateTime", "id"], pagingKey);
            var at = start + TimeSpan.FromTicks((long)((t0 - start).Ticks * fraction));
            var (dateTime, rowId) = await measurer.Admin.QuerySingleAsync<(DateTime, long)>(sqlServer
                ? $"SELECT TOP (1) [DateTime], [id] FROM {name} WHERE [DateTime] >= @At ORDER BY [DateTime], [id];"
                : $"SELECT \"DateTime\", \"id\" FROM {name} WHERE \"DateTime\" >= @At ORDER BY \"DateTime\", \"id\" LIMIT 1;", VolumeGenerator.WithTimes(null, ("At", at)), commandTimeout: 0);
            return new OrderKey([dateTime, rowId]);
        }

        static string Q(string provider, string name) => AdapterTablesDatabaseSupport.Quote(provider, name);

        // A stream's entries committed from from to to, read as the publisher reads its manifest, from the entry before.
        // Taking them up to to relies on a stream's stamps rising with its entries' ids, which every page read checks.
        static async Task<List<ManifestEntry>> EntriesAsync(VolumeMeasurer measurer, GcapStream stream, DateTime from, DateTime to, CancellationToken token)
        {
            var sql = measurer.Admin is Microsoft.Data.SqlClient.SqlConnection
                ? "SELECT MIN([id]) FROM [gcap].[BatchManifest] WHERE [TableName] = @Table AND [ServiceId] = @Service AND [RecordCreationTimeUtc] >= @From;"
                : "SELECT MIN(\"id\") FROM gcap.\"BatchManifest\" WHERE \"TableName\" = @Table AND \"ServiceId\" = @Service AND \"RecordCreationTimeUtc\" >= @From;";
            var firstId = await measurer.Admin.ExecuteScalarAsync<long?>(sql, VolumeGenerator.WithTimes(new { Table = stream.TableName, Service = stream.ServiceId }, ("From", from)));
            var entries = new List<ManifestEntry>();
            if (firstId is not long id)
            {
                return entries;
            }
            var previous = DateTime.MinValue;
            for (var cursor = id - 1; ;)
            {
                var page = await measurer.Manifest.ReadPageAsync(stream.TableName, stream.ServiceId, cursor, StreamGrouper.PageSize, token);
                foreach (var entry in page)
                {
                    Assert.True(entry.RecordCreationTimeUtc >= previous, $"{stream.TableName}'s manifest entry {entry.Id} is stamped {entry.RecordCreationTimeUtc:O}, before the entry ahead of it, at {previous:O}.");
                    previous = entry.RecordCreationTimeUtc;
                }
                entries.AddRange(page.TakeWhile(entry => entry.RecordCreationTimeUtc < to));
                if (page.Count < StreamGrouper.PageSize || page[^1].RecordCreationTimeUtc >= to)
                {
                    return entries;
                }
                cursor = page[^1].Id;
            }
        }
    }
}
