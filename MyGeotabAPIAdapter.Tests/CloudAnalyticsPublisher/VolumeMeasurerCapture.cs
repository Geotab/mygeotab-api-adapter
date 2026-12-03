using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The measurer's plan capture, and the checks around a pass: autovacuum idle, the server's other activity, and each
    /// statement shape's generic plan on PostgreSQL.
    /// </summary>
    sealed partial class VolumeMeasurer
    {
        // What a capture found: the rows the plan examined and returned, the partitions read and skipped, key lookups,
        // logical reads (on PostgreSQL, buffers), the engine's own time for the statement, the plan's hash on SQL Server,
        // and the plan's file.
        readonly record struct Captured(long? Examined, long? Returned, int? Read, int? Skipped, long? KeyLookups, long? LogicalReads, double? Milliseconds, string PlanHash, string File);

        [GeneratedRegex(@"Table '(?<table>[^']+)'\. Scan count (?<scans>\d+), logical reads (?<reads>\d+)")]
        private static partial Regex StatisticsIo();

        // Runs the statement once more on the capture connections and reads what the engine says of it: on PostgreSQL
        // through the publisher's reader, whose sessions send auto_explain's plan; on SQL Server its command, the same text
        // and parameters, with SET STATISTICS XML on, whose plan comes as a result set after the rows, which the reader
        // never reads. SET STATISTICS XML doesn't key the plan cache, so the capture runs the plan the timing run cached; the
        // plan's RetrievedFromCache attribute shows it.
        async Task<Captured> CaptureAsync(string name, string table, AdapterReadCommand command, Func<Task> run, CancellationToken token)
        {
            var total = await PartitionsOfAsync(table);
            Directory.CreateDirectory(plans);
            captureContext.TakeMessages();
            if (provider == "SQLServer")
            {
                var before = await OperationalStatsAsync(table);
                var (planXml, returned) = await RunWithPlanAsync(command, token);
                var after = await OperationalStatsAsync(table);
                var messages = captureContext.TakeMessages();
                var logical = messages.SelectMany(message => StatisticsIo().Matches(message)).Where(match => match.Groups["table"].Value == table).Sum(match => long.Parse(match.Groups["reads"].Value, CultureInfo.InvariantCulture));
                long Delta(Func<(long Accesses, long Singletons), long> pick, (int Index, int Partition) key) => pick(after[key]) - (before.TryGetValue(key, out var was) ? pick(was) : 0);
                // An index's partitions whose counters moved; the table's reads are its widest index's.
                var read = after.Keys.Where(key => Delta(value => value.Accesses, key) > 0).GroupBy(key => key.Index).Select(index => index.Count()).DefaultIfEmpty(0).Max();
                var lookups = after.Keys.Where(key => key.Index == 1).Sum(key => Delta(value => value.Singletons, key));
                var plan = planXml == null ? null : PlanCapture.FromSqlServerPlan(planXml, table, total, returned);
                var file = Path.Combine(plans, $"{provider}-{name}.xml");
                await File.WriteAllTextAsync(file, plan?.Plan ?? "(no plan returned)", token);
                await File.WriteAllLinesAsync(Path.ChangeExtension(file, ".messages.txt"), messages, token);
                return new Captured(plan?.Examined, returned, read, Math.Max(0, total - read), lookups, logical > 0 ? logical : plan?.LogicalReads, plan?.Milliseconds, plan?.PlanHash, file);
            }
            await run();
            var notices = captureContext.TakeMessages();
            var summary = notices.Select(notice => PlanCapture.FromPostgreSqlNotice(notice, table, total)).LastOrDefault(found => found != null);
            var json = Path.Combine(plans, $"{provider}-{name}.json");
            await File.WriteAllTextAsync(json, summary?.Plan ?? string.Join("\n---\n", notices), token);
            return new Captured(summary?.Examined, summary?.Returned, summary?.PartitionsRead, summary?.PartitionsSkipped, null, summary?.LogicalReads, summary?.Milliseconds, null, json);
        }

        // SQL Server: the command run on a capture connection with its plan.
        async Task<(string Plan, long Rows)> RunWithPlanAsync(AdapterReadCommand command, CancellationToken token)
        {
            await using var connection = await captureContext.GetStandaloneSqlConnectionAsync();
            return await PlanCapture.RunOnSqlServerWithPlanAsync(connection, command, token);
        }

        async Task<int> PartitionsOfAsync(string table)
        {
            if (partitions.TryGetValue(table, out var known) == false)
            {
                known = await PlanCapture.PartitionCountAsync(admin, provider, table);
                partitions[table] = known;
            }
            return known;
        }

        // SQL Server's per index and partition counters for the table: range scans and singleton lookups.
        async Task<Dictionary<(int Index, int Partition), (long Accesses, long Singletons)>> OperationalStatsAsync(string table)
        {
            var rows = await admin.QueryAsync<(int Index, int Partition, long Scans, long Singletons)>(
                "SELECT index_id, partition_number, range_scan_count, singleton_lookup_count FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID(@Table), NULL, NULL);",
                new { Table = $"[dbo].[{table}]" });
            return rows.ToDictionary(row => (row.Index, row.Partition), row => (row.Scans + row.Singletons, row.Singletons));
        }

        /// <summary>
        /// On PostgreSQL, <paramref name="statement"/> run through the publisher's reader on its generic plan, the plan a
        /// prepared statement would run with, and so the pruning it would do as it runs: recorded as scenario V5 with the
        /// partitions it ran in, its plan written to a file, whose path is returned. Null on SQL Server.
        /// </summary>
        public async Task<string> GenericPlanAsync(string name, ReadStatement statement, CancellationToken token)
        {
            if (generic == null)
            {
                return null;
            }
            var table = statement.Table.TableName;
            var total = await PartitionsOfAsync(table);
            Directory.CreateDirectory(plans);
            genericContext.TakeMessages();
            long rows = 0;
            var clock = Stopwatch.StartNew();
            var read = await generic.ReadAsync(statement, (_, _) => rows++, token);
            clock.Stop();
            var candidates = statement.Shape == ReadShape.Paged ? rows : await CandidatesAsync(statement.Table, statement, token);
            var notices = genericContext.TakeMessages();
            var summary = notices.Select(notice => PlanCapture.FromPostgreSqlNotice(notice, table, total)).LastOrDefault(found => found != null);
            var file = Path.Combine(plans, $"{provider}-{name}-generic.json");
            await File.WriteAllTextAsync(file, summary?.Plan ?? string.Join("\n---\n", notices), token);
            await Statements.WriteLineAsync(JsonSerializer.Serialize(new StatementResult("V5", name, table, 0, 0, statement.Shape.ToString(), rows, candidates, clock.Elapsed.TotalMilliseconds, read.Attempts, read.Resumes, read.Splits,
                summary?.PartitionsRead, summary?.PartitionsSkipped, null, summary?.LogicalReads, summary?.Milliseconds, file, summary?.Examined, summary?.Returned, null, statement.Keys?.From?.Value, statement.Keys?.To?.Value)));
            return file;
        }

        /// <summary>
        /// Waits, up to half an hour, until no autovacuum worker runs on the database, so a pass times the reads alone.
        /// </summary>
        public async Task WaitForAutovacuumAsync(Action<string> note, CancellationToken token)
        {
            if (provider == "SQLServer")
            {
                return;
            }
            var until = DateTime.UtcNow.AddMinutes(30);
            while (await admin.ExecuteScalarAsync<long>("SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'autovacuum worker' AND datname = current_database();") > 0 && DateTime.UtcNow < until)
            {
                note("autovacuum is running on the database; waiting");
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
        }

        /// <summary>How many requests run on the server's other databases now: the noise beside a pass.</summary>
        public Task<long> OtherActivityAsync() => admin.ExecuteScalarAsync<long>(provider == "SQLServer"
            ? "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id <> DB_ID() AND session_id > 50 AND session_id <> @@SPID;"
            : "SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND datname IS DISTINCT FROM current_database() AND pid <> pg_backend_pid();");
    }
}
