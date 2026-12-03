using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// Measures the publisher's statements on a volume database. Each is timed through the publisher's own reader; its
    /// candidate rows are counted, the rows in its key ranges whatever their stamps; and for a sample its actual plan is
    /// captured, with the rows the plan itself examined, on connections the timings don't use while it runs (on
    /// PostgreSQL a pool of their own; on SQL Server one pool, whose reset returns a capture's SET options to their
    /// defaults). Results go to JSON lines files named by the run's tag, and each captured plan to a file of its own in
    /// that run's plans folder, in the results directory.
    /// </summary>
    sealed partial class VolumeMeasurer : IAsyncDisposable
    {
        readonly string provider;
        readonly string results;
        readonly string tag;
        readonly string plans;
        readonly DbConnection admin;
        readonly AdapterRowReader timing;
        readonly AdapterRowReader capture;
        readonly MeasuringContext captureContext;
        readonly AdapterRowReader generic;
        readonly MeasuringContext genericContext;
        readonly SourceStateReader source;
        readonly Dictionary<string, int> partitions = new(StringComparer.Ordinal);
        readonly HashSet<(string Table, ReadShape Shape)> shapesSeen = [];
        StreamWriter statements;
        StreamWriter groups;

        VolumeMeasurer(string provider, string results, string tag, DbConnection admin, AdapterRowReader timing, AdapterRowReader capture, MeasuringContext captureContext, AdapterRowReader generic, MeasuringContext genericContext, ManifestStore manifest, SourceStateReader source)
        {
            this.provider = provider;
            this.results = results;
            this.tag = tag;
            plans = Path.Combine(results, $"plans-{tag}");
            this.admin = admin;
            this.timing = timing;
            this.capture = capture;
            this.captureContext = captureContext;
            this.generic = generic;
            this.genericContext = genericContext;
            this.source = source;
            Manifest = manifest;
        }

        /// <summary>The manifest, read as the publisher reads it.</summary>
        public ManifestStore Manifest { get; }

        /// <summary>The admin connection the measurer counts and inspects with.</summary>
        public DbConnection Admin => admin;

        /// <summary>
        /// A statement's measurement. Candidates are counted apart from the statement; a captured plan adds the rows it
        /// examined and returned, its hash on SQL Server, and its file. The keys are the statement's range on the partition
        /// key, where it has one.
        /// </summary>
        public sealed record StatementResult(string Scenario, string Episode, string Table, int Group, int Index, string Shape, long Rows, long Candidates, double Milliseconds, int Attempts, int Resumes, int Splits, int? PartitionsRead, int? PartitionsSkipped, long? KeyLookups, long? LogicalReads, double? PlanMilliseconds, string PlanFile,
            long? PlanExamined, long? PlanReturned, string PlanHash, DateTime? KeysFrom, DateTime? KeysTo);

        /// <summary>
        /// A group's measurement: its entries, the rows they hold and return, its statements and their totals. A location
        /// page's counts are booked to its first group, their candidates apart from its reads'.
        /// </summary>
        public sealed record GroupResult(string Scenario, string Episode, string Table, int Group, int Entries, long Published, long Returned, int CountStatements, int ReadStatements, int HourSlices, long Candidates, double CountMilliseconds, double ReadMilliseconds, string LocatorKinds, int Kind4Windows, long CountCandidates)
        {
            /// <summary>Rows the reads examined per row published.</summary>
            public double Amplification => Published == 0 ? 0 : Candidates / (double)Published;
        }

        /// <summary>
        /// A measurer on the scratch database for <paramref name="provider"/>, writing to <paramref name="results"/> under
        /// the run's <paramref name="tag"/>.
        /// </summary>
        public static async Task<VolumeMeasurer> CreateAsync(string provider, string results, string tag)
        {
            var admin = await GcapDatabaseTestSupport.OpenGcapDatabaseOrSkipAsync(provider);
            if (provider == "SQLServer")
            {
                // Plans come from SET STATISTICS XML; an earlier version of these measurements kept each statement's last
                // actual plan for the database, at a cost to every statement, which this undoes.
                await admin.ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION SET LAST_QUERY_PLAN_STATS = OFF;");
            }
            var role = provider == "SQLServer" ? null : "geotabpublisher_client";
            // The timed reads run as the publisher on both engines; on SQL Server the plans are captured as the
            // administrator, since SET STATISTICS XML needs SHOWPLAN, a right the publisher hasn't.
            var timingContext = await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: role, sqlServerUser: provider == "SQLServer" ? "geotabpublisher_client" : null);
            var captureContext = new MeasuringContext(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: role, postgreSqlOptions: PlanCapture.PostgreSqlOptions)) { SqlServerStatistics = provider == "SQLServer" };
            var timingGate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(timingContext));
            timingGate.Open();
            var captureGate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(captureContext));
            captureGate.Open();
            // On PostgreSQL, a third pool whose sessions plan every statement generically: the plan a prepared statement
            // would run, so the pruning it would do as it runs.
            MeasuringContext genericContext = null;
            AdapterRowReader generic = null;
            if (provider != "SQLServer")
            {
                genericContext = new MeasuringContext(await GcapDatabaseTestSupport.CreateContextOrSkipAsync(provider, postgreSqlRole: role, postgreSqlOptions: PlanCapture.PostgreSqlOptions + " " + PlanCapture.GenericPlanOption));
                var genericGate = new ReadGate(TimeProvider.System, new PublisherReadConnectionCloser(genericContext));
                genericGate.Open();
                generic = new AdapterRowReader(genericContext, genericGate, AdapterReadLimits.Default);
            }
            return new VolumeMeasurer(provider, results, tag, admin,
                new AdapterRowReader(timingContext, timingGate, AdapterReadLimits.Default),
                new AdapterRowReader(captureContext, captureGate, AdapterReadLimits.Default),
                captureContext, generic, genericContext, new ManifestStore(timingContext), new SourceStateReader(timingContext, timingGate));
        }

        /// <summary>
        /// Clears this database's plans from SQL Server's plan cache, so the statements after compile on their own first
        /// parameters; on PostgreSQL, where the publisher's statements aren't prepared and so keep no plan, nothing.
        /// </summary>
        public async Task ClearPlanCacheAsync()
        {
            if (provider == "SQLServer")
            {
                await admin.ExecuteAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");
            }
        }

        /// <summary>
        /// The first period an export of <paramref name="table"/> would read, built as the export builds it: from the
        /// table's lowest key, floored to the day, to the first partition boundary above it.
        /// </summary>
        public async Task<ExportPeriod> FirstExportPeriodAsync(TableDeclaration table, CancellationToken token)
        {
            var boundaries = await source.ReadPartitionBoundariesAsync(table.TableName, token);
            var lowest = await source.ReadLowestKeyAsync(table, token);
            var today = await source.ReadDatabaseUtcNowAsync(token);
            return ExportPeriods.Current(boundaries, ExportPeriods.FirstPeriodStart(boundaries, null, lowest, today.Date), null);
        }

        /// <summary>
        /// Times <paramref name="statement"/>, counts its candidates, and, if <paramref name="capturePlan"/>, captures its
        /// plan; records and returns the result.
        /// </summary>
        public async Task<StatementResult> MeasureReadAsync(string scenario, string episode, int group, int index, ReadStatement statement, bool capturePlan, CancellationToken token)
        {
            long rows = 0;
            var clock = Stopwatch.StartNew();
            var summary = await timing.ReadAsync(statement, (_, _) => rows++, token);
            clock.Stop();
            var candidates = statement.Shape == ReadShape.Paged ? rows : await CandidatesAsync(statement.Table, statement, token);
            var plan = capturePlan ? await CaptureAsync($"{scenario}-{episode}-{statement.Table.TableName}-{group}-{index}", statement.Table.TableName, AdapterReadSql.Build(statement, ProviderType), () => capture.ReadAsync(statement, (_, _) => { }, token), token) : default;
            var result = new StatementResult(scenario, episode, statement.Table.TableName, group, index, statement.Shape.ToString(), rows, candidates, clock.Elapsed.TotalMilliseconds, summary.Attempts, summary.Resumes, summary.Splits, plan.Read, plan.Skipped, plan.KeyLookups, plan.LogicalReads, plan.Milliseconds, plan.File,
                plan.Examined, plan.Returned, plan.PlanHash, statement.Keys?.From?.Value, statement.Keys?.To?.Value);
            await Statements.WriteLineAsync(JsonSerializer.Serialize(result));
            return result;
        }

        /// <summary>
        /// Times <paramref name="count"/>, counts its candidates and, if <paramref name="capturePlan"/>, captures its plan;
        /// records the result and returns it with the rows counted per stamp.
        /// </summary>
        public async Task<(StatementResult Result, IReadOnlyDictionary<DateTime, long> Counted)> MeasureCountAsync(string scenario, string episode, int group, int index, LocationCountStatement count, bool capturePlan, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            var counted = await timing.CountAsync(count, token);
            clock.Stop();
            var candidates = await ProcessedInWindowAsync(count.Table, count.Keys, token);
            var plan = capturePlan ? await CaptureAsync($"{scenario}-{episode}-{count.Table.TableName}-{group}-c{index}", count.Table.TableName, AdapterReadSql.BuildCount(count, ProviderType), () => capture.CountAsync(count, token), token) : default;
            var result = new StatementResult(scenario, episode, count.Table.TableName, group, index, "LocationCount", counted.Values.Sum(), candidates, clock.Elapsed.TotalMilliseconds, 1, 0, 0, plan.Read, plan.Skipped, plan.KeyLookups, plan.LogicalReads, plan.Milliseconds, plan.File,
                plan.Examined, plan.Returned, plan.PlanHash, count.Keys?.From?.Value, count.Keys?.To?.Value);
            await Statements.WriteLineAsync(JsonSerializer.Serialize(result));
            return (result, counted);
        }

        /// <summary>Times <paramref name="statement"/> through the timing reader alone: its milliseconds and rows.</summary>
        public async Task<(double Milliseconds, long Rows)> TimeReadAsync(ReadStatement statement, CancellationToken token)
        {
            long rows = 0;
            var clock = Stopwatch.StartNew();
            await timing.ReadAsync(statement, (_, _) => rows++, token);
            return (clock.Elapsed.TotalMilliseconds, rows);
        }

        /// <summary>Records a group's result.</summary>
        public Task RecordAsync(GroupResult group) => Groups.WriteLineAsync(JsonSerializer.Serialize(group));

        /// <summary>Whether <paramref name="statement"/> is the first of its table and shape asked about.</summary>
        public bool FirstOfItsShape(ReadStatement statement) => shapesSeen.Add((statement.Table.TableName, statement.Shape));

        DataAccessProviderType ProviderType => provider == "SQLServer" ? DataAccessProviderType.SQLServer : DataAccessProviderType.PostgreSQL;

        // The results files, opened at their first line, so a run that writes none leaves none.
        StreamWriter Statements => statements ??= Results("statements");

        StreamWriter Groups => groups ??= Results("groups");

        StreamWriter Results(string kind) => new(Path.Combine(results, $"volume-{provider}-{tag}-{kind}.jsonl")) { AutoFlush = true };

        // The rows in the statement's key ranges whatever their stamps: the statement itself without its stamp range,
        // counted; a location statement's are the processed rows in its window, which its index serves.
        async Task<long> CandidatesAsync(TableDeclaration table, ReadStatement statement, CancellationToken token)
        {
            if (statement.Shape == ReadShape.Location)
            {
                return await ProcessedInWindowAsync(table, statement.Keys, token);
            }
            var command = AdapterReadSql.Build(statement with { Stamps = null }, ProviderType);
            var order = command.Text.LastIndexOf(" ORDER BY ", StringComparison.Ordinal);
            var inner = (order < 0 ? command.Text : command.Text[..order]).TrimEnd(';', ' ');
            var count = provider == "SQLServer" ? "COUNT_BIG(*)" : "count(*)";
            return await admin.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT {count} FROM ({inner}) AS c;", command.Parameters, commandTimeout: 0, cancellationToken: token));
        }

        async Task<long> ProcessedInWindowAsync(TableDeclaration table, KeyRange keys, CancellationToken token)
        {
            var resolution = provider == "SQLServer" ? 1L : 10L;
            var key = AdapterTablesDatabaseSupport.Quote(provider, table.PartitionKey);
            var processed = provider == "SQLServer" ? "[LongLatProcessed] = 1" : "\"LongLatProcessed\" = true";
            var count = provider == "SQLServer" ? "COUNT_BIG(*)" : "count(*)";
            return await admin.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT {count} FROM {AdapterTablesDatabaseSupport.TableName(provider, table.TableName)} WHERE {processed} AND {key} >= @From AND {key} <= @To;",
                VolumeGenerator.WithTimes(null, ("From", AdapterReadSql.Lowest(keys.From.Value, resolution)), ("To", AdapterReadSql.Highest(keys.To.Value, resolution))), commandTimeout: 0, cancellationToken: token));
        }

        public async ValueTask DisposeAsync()
        {
            if (statements != null)
            {
                await statements.DisposeAsync();
            }
            if (groups != null)
            {
                await groups.DisposeAsync();
            }
            await admin.DisposeAsync();
        }
    }
}
