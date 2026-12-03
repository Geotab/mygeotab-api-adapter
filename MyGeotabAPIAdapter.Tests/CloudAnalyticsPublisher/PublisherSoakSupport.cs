using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The soak's parts: <c>gcap</c>'s sizes as each engine reports them, the rule that decides whether they level off,
    /// and the publisher's cycle and stopper as the soak runs them through the publisher's own loop.
    /// </summary>
    static class PublisherSoakSupport
    {
        /// <summary>The steady-state traffic <c>gcap</c> is sized for: the manifest rows the adapter writes a day.</summary>
        public const int SteadyStateManifestRowsPerDay = 45_000;

        /// <summary>The days the rule extrapolates a size's growth over, of steady-state traffic and of time.</summary>
        public const int ExtrapolatedDays = 90;

        /// <summary>The manifest rows <see cref="ExtrapolatedDays"/> days of steady-state traffic write.</summary>
        public const double ExtrapolatedManifestRows = (double)ExtrapolatedDays * SteadyStateManifestRowsPerDay;

        /// <summary>The minutes in <see cref="ExtrapolatedDays"/> days.</summary>
        public const double ExtrapolatedMinutes = ExtrapolatedDays * 1440.0;

        /// <summary>The share of a size's median that its extrapolated growth must stay under.</summary>
        public const double GrowthLimit = 0.10;

        /// <summary>
        /// On PostgreSQL, the net change within the window that can't be told from levelling off: 64 KB. It allocates in
        /// 8 KB pages, and a vacuum adds a table's free space and visibility maps a few pages at a time, so a small
        /// table's size steps, and one step in a short window extrapolates to a large growth that isn't there.
        /// </summary>
        public const long PostgreSqlResolutionBytes = 64 * 1024;

        /// <summary>
        /// On SQL Server: 72 KB. It allocates a 64 KB extent at a time, and the first allocation of an index's pages takes
        /// an allocation map page with its extent.
        /// </summary>
        public const long SqlServerResolutionBytes = 72 * 1024;

        /// <summary>The net change that can't be told from levelling off on <paramref name="provider"/>.</summary>
        public static long ResolutionBytes(string provider) => provider == "SQLServer" ? SqlServerResolutionBytes : PostgreSqlResolutionBytes;

        /// <summary>
        /// The fewest samples a third of the window must hold for its verdicts to count: with fewer, a size that swings
        /// can't be told from one that grows. An hour's window holds 8; a run needs 42 minutes or more.
        /// </summary>
        public const int MinimumThirdSamples = 6;

        /// <summary>
        /// One table's or index's size: a table's name, or an index's as table.index. Its kind is <c>table</c> or
        /// <c>index</c> for the space allocated, and <c>table used</c> or <c>index used</c> for the space its rows and
        /// entries take, which free space left by an earlier disturbance can't hide growth in.
        /// </summary>
        public sealed record RelationSize(string Relation, string Kind, long Bytes);

        /// <summary>One sample in the rule's window: its minute, the manifest rows written by then, and every size.</summary>
        public sealed record WindowSample(double Minute, long ManifestIssued, IReadOnlyList<RelationSize> Sizes);

        /// <summary>
        /// One size's verdict over the rule's window: its median; its net change (<see cref="NetChange"/>); that change per
        /// manifest row and per minute between the same thirds; the growth each makes over <see cref="ExtrapolatedDays"/>
        /// days, of steady-state traffic and of time; its swing (<see cref="Swing"/>) and the threshold its net change
        /// must pass to count, the larger of the engine's step and its swing; whether it levels off; whether the window
        /// was long enough for the verdict to count (<see cref="MinimumThirdSamples"/>); and its own floor, the threshold
        /// per minute and per manifest row between the thirds, with what each makes over <see cref="ExtrapolatedDays"/>
        /// days: slower growth passes unseen.
        /// </summary>
        public sealed record SizeVerdict(string Relation, string Kind, int Points, double MedianBytes, double NetChangeBytes, double BytesPerManifestRow, double BytesPerMinute, double ProjectedByTrafficBytes, double ProjectedByTimeBytes, double SwingBytes, double ThresholdBytes, bool Passes, bool Judged, double FloorBytesPerMinute, double FloorBytesPerManifestRow, double FloorOverTimeBytes, double FloorOverTrafficBytes);

        /// <summary>
        /// The rule's floor for a size that doesn't swing, the slowest growth it can tell from levelling off over a window:
        /// a net change of the engine's resolution (<see cref="ResolutionBytes"/>) between its first and last thirds, per
        /// manifest row and per minute, and what each makes over <see cref="ExtrapolatedDays"/> days. Slower growth passes
        /// unseen; a size that swings has a higher floor, in its verdict.
        /// </summary>
        public sealed record DetectionLimit(double ManifestRowsBetweenThirds, double MinutesBetweenThirds, double BytesPerManifestRow, double BytesPerMinute, double OverTrafficBytes, double OverTimeBytes);

        // A table's size takes its TOAST, free space and visibility maps with it; an index's is its own.
        const string PostgreSqlSizes = """
            SELECT CASE WHEN c.relkind = 'i' THEN t.relname || '.' || c.relname ELSE c.relname END::text,
                CASE WHEN c.relkind = 'i' THEN 'index' ELSE 'table' END,
                CASE WHEN c.relkind = 'i' THEN pg_relation_size(c.oid) ELSE pg_table_size(c.oid) END
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_index x ON x.indexrelid = c.oid
            LEFT JOIN pg_class t ON t.oid = x.indrelid
            WHERE n.nspname = 'gcap' AND c.relkind IN ('r', 'i');
            """;

        // The pages reserved, in-row, LOB and row-overflow: a heap or clustered index is its table.
        const string SqlServerSizes = """
            SELECT CASE WHEN i.index_id <= 1 THEN o.name ELSE o.name + N'.' + i.name END,
                CASE WHEN i.index_id <= 1 THEN 'table' ELSE 'index' END,
                SUM(ps.reserved_page_count) * 8192
            FROM sys.dm_db_partition_stats ps
            JOIN sys.objects o ON o.object_id = ps.object_id
            JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
            WHERE o.schema_id = SCHEMA_ID(N'gcap') AND o.type = 'U'
            GROUP BY o.name, i.name, i.index_id;
            """;

        // The space a table's live and dead rows take in its main fork and its TOAST, which is its pages less their free
        // space; an index's, its meta and internal pages and its leaf pages as full as they are. gcap's indexes are all
        // B-trees.
        const string PostgreSqlUsed = """
            SELECT c.relname::text, 'table used',
                ((s.table_len - s.free_space)
                 + CASE WHEN c.reltoastrelid <> 0 THEN (SELECT t.table_len - t.free_space FROM public.pgstattuple(c.reltoastrelid::regclass) t) ELSE 0 END)::bigint
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            CROSS JOIN LATERAL public.pgstattuple(c.oid::regclass) s
            WHERE n.nspname = 'gcap' AND c.relkind = 'r'
            UNION ALL
            SELECT (t.relname || '.' || c.relname)::text, 'index used',
                ((1 + i.internal_pages + i.leaf_pages * CASE WHEN i.avg_leaf_density = 'NaN' THEN 0 ELSE i.avg_leaf_density / 100 END) * 8192)::bigint
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_index x ON x.indexrelid = c.oid
            JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_am a ON a.oid = c.relam
            CROSS JOIN LATERAL public.pgstatindex(c.oid::regclass) i
            WHERE n.nspname = 'gcap' AND c.relkind = 'i' AND a.amname = 'btree';
            """;

        // Each page as full as it is, at every level, in-row, LOB and row-overflow, read from gcap's objects alone.
        const string SqlServerUsed = """
            SELECT CASE WHEN i.index_id <= 1 THEN o.name ELSE o.name + N'.' + i.name END,
                CASE WHEN i.index_id <= 1 THEN 'table used' ELSE 'index used' END,
                CAST(SUM(s.page_count * 8192.0 * s.avg_page_space_used_in_percent / 100) AS bigint)
            FROM sys.objects o
            JOIN sys.indexes i ON i.object_id = o.object_id
            CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), o.object_id, i.index_id, NULL, 'DETAILED') s
            WHERE o.schema_id = SCHEMA_ID(N'gcap') AND o.type = 'U'
            GROUP BY o.name, i.name, i.index_id;
            """;

        /// <summary>
        /// Every <c>gcap</c> table's and index's size, in bytes: the space allocated, and the space used.
        /// </summary>
        public static async Task<List<RelationSize>> ReadSizesAsync(DbConnection connection, string provider)
        {
            var sqlServer = provider == "SQLServer";
            var allocated = await connection.QueryAsync<(string, string, long)>(sqlServer ? SqlServerSizes : PostgreSqlSizes);
            var used = await connection.QueryAsync<(string, string, long)>(sqlServer ? SqlServerUsed : PostgreSqlUsed);
            return allocated.Concat(used).Select(row => new RelationSize(row.Item1, row.Item2, row.Item3))
                .OrderBy(size => size.Relation, StringComparer.Ordinal).ThenBy(size => size.Kind, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Each relation's free space in <paramref name="sample"/>: what it has allocated less what it uses, which growth
        /// can fill without its allocated size moving. On PostgreSQL a table's also counts its free space and visibility
        /// maps and its TOAST index, which rows can't fill; it is reported, not judged.
        /// </summary>
        public static List<RelationSize> FreeSpace(WindowSample sample)
        {
            var used = sample.Sizes.Where(size => size.Kind.EndsWith(" used", StringComparison.Ordinal)).ToDictionary(size => (size.Relation, size.Kind[..^5]), size => size.Bytes);
            return sample.Sizes.Where(size => used.ContainsKey((size.Relation, size.Kind)))
                .Select(size => new RelationSize(size.Relation, size.Kind, Math.Max(0, size.Bytes - used[(size.Relation, size.Kind)])))
                .OrderBy(size => size.Relation, StringComparer.Ordinal).ThenBy(size => size.Kind, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// PostgreSQL's dead row versions in each <c>gcap</c> table, counted in its pages by pgstattuple, as the space used
        /// is: the statistics views lag behind a cycle's deletes. Empty on SQL Server.
        /// </summary>
        public static async Task<Dictionary<string, long>> ReadDeadRowsAsync(DbConnection connection, string provider)
        {
            if (provider == "SQLServer")
            {
                return [];
            }
            var rows = await connection.QueryAsync<(string, long)>("""
                SELECT c.relname::text, s.dead_tuple_count
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                CROSS JOIN LATERAL public.pgstattuple(c.oid::regclass) s
                WHERE n.nspname = 'gcap' AND c.relkind = 'r';
                """);
            return rows.ToDictionary(row => row.Item1, row => row.Item2, StringComparer.Ordinal);
        }

        /// <summary>
        /// Each size's verdict over the window's samples. Its net change (<see cref="NetChange"/>) is its level over the
        /// window's last third less its level over the first, and its rates are that change over the minutes and over the
        /// manifest rows between the same thirds; with no rows written between them, time alone decides. Its growth over
        /// <see cref="ExtrapolatedDays"/> days is the larger of its rate per manifest row times
        /// <see cref="ExtrapolatedManifestRows"/> and its rate per minute times <see cref="ExtrapolatedMinutes"/>, since a
        /// size may grow with the traffic, with the cycles or with time. It levels off if its net change is at most its
        /// threshold, the larger of <paramref name="resolutionBytes"/> and its own swing (<see cref="Swing"/>), or if that
        /// growth stays under <see cref="GrowthLimit"/> of its median. So a size that holds or shrinks passes, a size that
        /// swings by a cycle's rows passes unless it rises by more than its swing, and one that grows from nothing by more
        /// than the threshold fails. The verdict counts only if each third holds <see cref="MinimumThirdSamples"/> or
        /// more. The blind spots: a change in the last sample alone, or present from the second, doesn't move a third's
        /// level; a late step counts only in part; and a size that swings hides growth slower than its swing over the
        /// minutes between the thirds.
        /// </summary>
        public static List<SizeVerdict> Verdicts(IReadOnlyList<WindowSample> samples, long resolutionBytes)
        {
            return samples
                .SelectMany(sample => sample.Sizes.Select(size => (sample.Minute, sample.ManifestIssued, size)))
                .GroupBy(point => (point.size.Relation, point.size.Kind))
                .Select(points =>
                {
                    var series = points.OrderBy(point => point.Minute).ToList();
                    var bytes = series.Select(point => (double)point.size.Bytes).ToList();
                    var minutes = series.Select(point => point.Minute).ToList();
                    var median = Median(bytes);
                    var netChange = NetChange(bytes);
                    var minutesApart = NetChange(minutes);
                    var rowsApart = NetChange(series.Select(point => (double)point.ManifestIssued).ToList());
                    var perMinute = minutesApart > 0 ? netChange / minutesApart : 0;
                    var perRow = rowsApart > 0 ? netChange / rowsApart : 0;
                    var byTraffic = perRow * ExtrapolatedManifestRows;
                    var byTime = perMinute * ExtrapolatedMinutes;
                    var swing = Swing(bytes, minutes);
                    var threshold = Math.Max(resolutionBytes, swing);
                    var passes = netChange <= threshold || Math.Max(byTraffic, byTime) < GrowthLimit * median;
                    var floorPerMinute = minutesApart > 0 ? threshold / minutesApart : double.PositiveInfinity;
                    var floorPerRow = rowsApart > 0 ? threshold / rowsApart : double.PositiveInfinity;
                    return new SizeVerdict(points.Key.Relation, points.Key.Kind, series.Count, median, netChange, perRow, perMinute, byTraffic, byTime, swing, threshold, passes,
                        Third(series.Count) >= MinimumThirdSamples, floorPerMinute, floorPerRow, floorPerMinute * ExtrapolatedMinutes, floorPerRow * ExtrapolatedManifestRows);
                })
                .OrderBy(verdict => verdict.Relation, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// The window's detection limit (<see cref="DetectionLimit"/>), from the manifest rows and minutes between its
        /// first and last thirds.
        /// </summary>
        public static DetectionLimit Limit(IReadOnlyList<WindowSample> samples, long resolutionBytes)
        {
            var ordered = samples.OrderBy(sample => sample.Minute).ToList();
            var rows = NetChange(ordered.Select(sample => (double)sample.ManifestIssued).ToList());
            var minutes = NetChange(ordered.Select(sample => sample.Minute).ToList());
            var perRow = rows > 0 ? resolutionBytes / rows : double.PositiveInfinity;
            var perMinute = minutes > 0 ? resolutionBytes / minutes : double.PositiveInfinity;
            return new DetectionLimit(rows, minutes, perRow, perMinute, perRow * ExtrapolatedManifestRows, perMinute * ExtrapolatedMinutes);
        }

        /// <summary>
        /// The samples in a third of a window of <paramref name="count"/>: the first and last thirds hold this many.
        /// </summary>
        public static int Third(int count) => Math.Max(1, count / 3);

        /// <summary>
        /// The level of the last third of <paramref name="values"/>, in order, less that of the first third, each its
        /// trimmed mean (<see cref="TrimmedMean"/>): a stray sample doesn't move it, and a size that swings between two
        /// levels reads near its average rather than at either.
        /// </summary>
        public static double NetChange(IReadOnlyList<double> values)
        {
            if (values.Count < 2)
            {
                return 0;
            }
            var third = Third(values.Count);
            return TrimmedMean(values.Skip(values.Count - third)) - TrimmedMean(values.Take(third));
        }

        /// <summary>
        /// The mean of <paramref name="values"/> without its one highest and one lowest value when there are 3 or more; the
        /// plain mean otherwise; 0 when there are none.
        /// </summary>
        public static double TrimmedMean(IEnumerable<double> values)
        {
            var sorted = values.Order().ToList();
            var kept = sorted.Count >= 3 ? sorted.Skip(1).Take(sorted.Count - 2).ToList() : sorted;
            return kept.Count == 0 ? 0 : kept.Average();
        }

        /// <summary>
        /// How far a size swings about its own trend within a third of the window: in each of the three thirds (the first,
        /// the last and the samples between), the range of its distances from the least-squares line through that third's
        /// samples, 0 for a third of fewer than 3; and of the three ranges, the median, so a step or a stray in one third
        /// doesn't count. A steady trend swings 0; a size churned by the cycles swings by about a cycle's rows.
        /// </summary>
        public static double Swing(IReadOnlyList<double> bytes, IReadOnlyList<double> minutes)
        {
            var third = Third(bytes.Count);
            var parts = new[] { (0, third), (third, bytes.Count - 2 * third), (bytes.Count - third, third) };
            var ranges = parts.Where(part => part.Item2 > 0)
                .Select(part => ResidualRange(bytes.Skip(part.Item1).Take(part.Item2).ToList(), minutes.Skip(part.Item1).Take(part.Item2).ToList()))
                .ToList();
            return Median(ranges);
        }

        // The range of the distances of the points from their least-squares line; 0 for fewer than 3 points.
        static double ResidualRange(IReadOnlyList<double> bytes, IReadOnlyList<double> minutes)
        {
            if (bytes.Count < 3)
            {
                return 0;
            }
            var meanMinute = minutes.Average();
            var meanBytes = bytes.Average();
            var spread = minutes.Sum(minute => (minute - meanMinute) * (minute - meanMinute));
            var slope = spread > 0 ? minutes.Zip(bytes, (minute, size) => (minute - meanMinute) * (size - meanBytes)).Sum() / spread : 0;
            var residuals = minutes.Zip(bytes, (minute, size) => size - (meanBytes + slope * (minute - meanMinute))).ToList();
            return residuals.Max() - residuals.Min();
        }

        /// <summary>The median of <paramref name="values"/>; 0 when there are none.</summary>
        public static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            if (sorted.Length == 0)
            {
                return 0;
            }
            var middle = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        }
    }

    /// <summary>
    /// The publisher's cycle as the soak runs it through the publisher's own loop: each cycle recorded, and every one held
    /// from <see cref="HoldAsync"/> on, so the soak stops the publisher between two cycles, after the last one has deleted
    /// the manifest rows it consumed.
    /// </summary>
    sealed class SoakCycle : IPublishCycle
    {
        readonly IPublishCycle inner;
        readonly Action<DateTime, TimeSpan, string, Exception> record;
        readonly object gate = new();
        bool holding;
        Task running = Task.CompletedTask;
        TaskCompletionSource<bool> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Initializes a new instance of the <see cref="SoakCycle"/> class.
        /// </summary>
        /// <param name="inner">The publisher's cycle.</param>
        /// <param name="record">Records each cycle's start, time, outcome and failure.</param>
        public SoakCycle(IPublishCycle inner, Action<DateTime, TimeSpan, string, Exception> record)
        {
            this.inner = inner;
            this.record = record;
        }

        public async Task<CycleOutcome> RunAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource done = null;
            lock (gate)
            {
                if (holding == false)
                {
                    done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    running = done.Task;
                }
            }
            if (done == null)
            {
                // Held: only the loop's stop ends the wait, and the loop takes that for its shutdown.
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new OperationCanceledException(cancellationToken);
            }
            var start = DateTime.UtcNow;
            var clock = Stopwatch.StartNew();
            var committed = false;
            try
            {
                var outcome = await inner.RunAsync(cancellationToken);
                committed = true;
                record(start, clock.Elapsed, outcome.ToString(), null);
                return outcome;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                record(start, clock.Elapsed, "Cancelled", null);
                throw;
            }
            catch (Exception exception)
            {
                record(start, clock.Elapsed, "Failed", exception);
                throw;
            }
            finally
            {
                done.SetResult();
                TaskCompletionSource<bool> end;
                lock (gate)
                {
                    end = ended;
                    ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                end.SetResult(committed);
            }
        }

        /// <summary>
        /// Completes when the next cycle to end has ended, the one running, if any: true if it committed, its consumed
        /// manifest rows deleted; false if it failed or was cancelled, its rows left in place.
        /// </summary>
        public Task<bool> NextEndAsync()
        {
            lock (gate)
            {
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: a cycle's own end, set by RunAsync.
                return ended.Task;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            }
        }

        /// <summary>
        /// Holds every cycle from now on, and returns when the one running, if any, has finished.
        /// </summary>
        public Task HoldAsync()
        {
            lock (gate)
            {
                holding = true;
#pragma warning disable VSTHRD003 // Avoid awaiting foreign Tasks: the running cycle's own completion, set by RunAsync.
                return running;
#pragma warning restore VSTHRD003 // Avoid awaiting foreign Tasks
            }
        }
    }

    /// <summary>
    /// The soak's stopper: it records a refused start or a stop at once, which fails the soak.
    /// </summary>
    sealed class SoakStopper : IPublisherStopper
    {
        readonly CancellationTokenSource stopTokenSource = new();
        readonly List<string> stops = [];

        public CancellationToken StopToken => stopTokenSource.Token;

        public int ExitCode
        {
            get
            {
                lock (stops)
                {
                    return stops.Count == 0 ? 0 : 1;
                }
            }
        }

        /// <summary>Each refusal or stop, with its reason.</summary>
        public IReadOnlyList<string> Stops
        {
            get
            {
                lock (stops)
                {
                    return stops.ToList();
                }
            }
        }

        public void RefuseStart(string reason, Exception exception = null)
        {
            lock (stops)
            {
                stops.Add($"refused its start: {reason}");
            }
        }

        public void StopAtOnce(string reason, Exception exception = null)
        {
            lock (stops)
            {
                stops.Add($"stopped at once: {reason}");
            }
        }
    }
}
