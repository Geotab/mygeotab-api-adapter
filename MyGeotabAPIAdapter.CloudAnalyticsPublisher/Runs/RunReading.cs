using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// A run's chunk as built: its name, its local copy, its number, and what to read to build it again.
    /// </summary>
    public sealed record RunChunk(string FileName, BuiltFile Built, int ChunkNumber, RunReadBounds Bounds);

    /// <summary>
    /// Reads exports, snapshots and repairs into chunk files, and builds a chunk again from its bounds. Pages and chunks
    /// follow the engine's paging key for the table.
    /// </summary>
    public sealed class RunChunkWriter
    {
        /// <summary>
        /// The most rows a run's page reads.
        /// </summary>
        public const int PageSize = 10_000;

        readonly IAdapterRowReader reader;
        readonly IParquetTableWriterFactory writers;
        readonly RowSizeEstimates estimates;
        readonly DataAccessProviderType providerType;

        /// <summary>
        /// Initializes a new instance of the <see cref="RunChunkWriter"/> class.
        /// </summary>
        public RunChunkWriter(IAdapterRowReader reader, IParquetTableWriterFactory writers, RowSizeEstimates estimates, DataAccessProviderType providerType)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(writers);
            ArgumentNullException.ThrowIfNull(estimates);
            if (providerType != DataAccessProviderType.PostgreSQL && providerType != DataAccessProviderType.SQLServer)
            {
                throw new NotSupportedException($"The '{providerType}' DataAccessProviderType is not supported.");
            }
            this.reader = reader;
            this.writers = writers;
            this.estimates = estimates;
            this.providerType = providerType;
        }

        /// <summary>
        /// The key a table's runs page by on this engine.
        /// </summary>
        public IReadOnlyList<string> PagingKey(TableDeclaration table)
        {
            ArgumentNullException.ThrowIfNull(table);
            return providerType == DataAccessProviderType.SQLServer ? table.SqlServerPagingKey : table.PostgreSqlPagingKey;
        }

        /// <summary>
        /// Starts a cycle's reading of <paramref name="run"/>, from where it stands.
        /// </summary>
        /// <param name="settings">What the chunks carry, where they go, and the table's target size.</param>
        /// <param name="table">The run's table.</param>
        /// <param name="run">The run, as the cycle read it.</param>
        /// <param name="boundaries">The table's partition boundaries, ascending, which only an export reads.</param>
        /// <param name="startedUtc">The publisher's clock as the cycle starts the reading: a registered snapshot's first read
        /// records it as its table's last snapshot start.</param>
        public RunReading Start(StreamFileSettings settings, TableDeclaration table, ExportRunRow run, IReadOnlyList<DateTime> boundaries, DateTime? startedUtc = null)
        {
            return new RunReading(this, settings, table, run, boundaries, startedUtc);
        }

        /// <summary>
        /// Reads a chunk's bounds again into a new local copy, under the name its bounds and number give, every row tagged
        /// <paramref name="tag"/>. The copy is made even if the rows are gone, so the caller can compare.
        /// </summary>
        public async Task<RunChunk> RebuildAsync(StreamFileSettings settings, TableDeclaration table, RunReadBounds bounds, int chunkNumber, long tag, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(bounds);
            bounds.Validate();
            if (bounds.OrderColumns.SequenceEqual(PagingKey(table), StringComparer.Ordinal) == false)
            {
                throw new InvalidDataException($"A chunk of {table.TableName}'s run {bounds.RunNumber} was read in the order ({string.Join(", ", bounds.OrderColumns)}), and this release reads the table in ({string.Join(", ", PagingKey(table))}).");
            }
            using var writer = Open(settings, table, bounds.Kind, bounds.RunNumber, bounds.PeriodStart, chunkNumber, tag, out var fileName);
            await reader.ReadAsync(bounds.Statement(table), (row, _) => writer.Append(row, tag), cancellationToken);
            return Close(writer, table, fileName, chunkNumber, bounds);
        }

        internal Task<RowReadSummary> ReadAsync(ReadStatement statement, Action<System.Data.Common.DbDataReader, OrderKey> onRow, CancellationToken cancellationToken) => reader.ReadAsync(statement, onRow, cancellationToken);

        internal IParquetTableWriter Open(StreamFileSettings settings, TableDeclaration table, OutputKind kind, int run, DateTime? periodStart, int chunkNumber, long tag, out string fileName)
        {
            fileName = kind switch
            {
                OutputKind.Export => OutputNames.ExportFile(table.TableName, settings.Generation, settings.GenerationToken, run, ExportPeriods.NameDate(periodStart ?? throw new ArgumentException("An export's chunk names its period.")), chunkNumber),
                OutputKind.Snapshot => OutputNames.SnapshotFile(table.TableName, settings.Generation, settings.GenerationToken, run, chunkNumber),
                OutputKind.Repair => OutputNames.RepairFile(table.TableName, settings.Generation, settings.GenerationToken, run, chunkNumber),
                _ => throw new ArgumentException($"A {kind.ToOutputName()} run isn't read in chunks here."),
            };
            var identity = new OutputFileIdentity(settings.PublisherVersion, settings.AdapterDatabaseVersion, settings.SourceEngine, settings.SourceName, settings.Generation, settings.GenerationToken, kind, tag, tag, run);
            return writers.Create(Path.Combine(settings.LocalDirectory, fileName), table, identity);
        }

        internal RunChunk Close(IParquetTableWriter writer, TableDeclaration table, string fileName, int chunkNumber, RunReadBounds bounds)
        {
            var estimatedBytes = writer.EstimatedBytes;
            var built = writer.Close();
            estimates.Record(table.TableName, estimatedBytes, built.RowCount);
            return new RunChunk(fileName, built, chunkNumber, bounds);
        }
    }

    /// <summary>
    /// One cycle's reading of a run, page by page as the cycle's budget allows, into chunk files cut at the table's target
    /// size and at each period's end, numbered on from the run's next chunk. A period ends at a page that returns fewer
    /// rows than it asked for: an export or a repair then moves to the next period, its resume point cleared, since SQL
    /// Server pages some tables by id, which starts again in each period; after its last period, or a snapshot after its
    /// table, the run is done. A repair reads its periods (<see cref="RepairPeriods"/>) within its stamps. Every row
    /// carries the run's tag. <see cref="Close"/> closes the open chunk and gives the run's progress as the cycle's effects
    /// record it.
    /// </summary>
    public sealed class RunReading : IDisposable
    {
        readonly RunChunkWriter writer;
        readonly StreamFileSettings settings;
        readonly TableDeclaration table;
        readonly ExportRunRow run;
        readonly IReadOnlyList<DateTime> boundaries;
        readonly IReadOnlyList<string> pagingKey;
        readonly DateTime? snapshotStartedUtc;
        readonly StampRange? stamps;
        readonly List<RunChunk> chunks = [];

        ExportPeriod? period;
        OrderKey? after;
        OrderKey? chunkAfter;
        OrderKey? lastKey;
        IParquetTableWriter? open;
        string openName = string.Empty;
        DateTime? nextPeriodStart;
        int nextChunk;
        long rows;
        bool done;
        bool closed;

        internal RunReading(RunChunkWriter writer, StreamFileSettings settings, TableDeclaration table, ExportRunRow run, IReadOnlyList<DateTime> boundaries, DateTime? startedUtc = null)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(run);
            ArgumentNullException.ThrowIfNull(boundaries);
            if (string.Equals(run.TableName, table.TableName, StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"Run {run.RunNumber} is {run.TableName}'s, not {table.TableName}'s.", nameof(run));
            }
            if (run.State != RunState.Registered && run.State != RunState.Running)
            {
                throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} is {run.State.ToString().ToLowerInvariant()}.", nameof(run));
            }
            switch (run.Kind)
            {
                case RunKind.Export when table.PartitionKey != null && run.NextPeriodStart != null:
                    period = ExportPeriods.Current(boundaries, run.NextPeriodStart.Value, run.CutoffFrom);
                    break;
                case RunKind.Snapshot when table.PartitionKey == null:
                    break;
                // A writer gap's repair reads once its gap has ended, at the tag fixed as it starts (WriterGapTags).
                case RunKind.Repair when string.Equals(run.Reason, RunReasons.WriterGap, StringComparison.Ordinal) && run.PositionTag <= 0:
                    throw new ArgumentException($"Writer-gap repair {run.RunNumber} of {run.TableName} has no tag yet; it's fixed as the repair starts reading.", nameof(run));
                case RunKind.Repair when string.Equals(run.Reason, RunReasons.PurgeSummary, StringComparison.Ordinal) || string.Equals(run.Reason, RunReasons.WriterGap, StringComparison.Ordinal):
                    if (run.StampMin is not DateTime stampMin || run.StampMax is not DateTime stampMax || stampMax < stampMin)
                    {
                        throw new ArgumentException($"Repair {run.RunNumber} of {run.TableName} has no stamps to read within.", nameof(run));
                    }
                    stamps = new StampRange(stampMin, stampMax);
                    period = RepairPeriods.At(table, run, run.NextPeriodStart);
                    if ((period == null) != (table.PartitionKey == null))
                    {
                        throw new ArgumentException($"{table.TableName} is declared {(table.PartitionKey == null ? "without" : "with")} a partition key, which its class, {table.TableClass}, contradicts.", nameof(table));
                    }
                    break;
                default:
                    throw new ArgumentException($"Run {run.RunNumber} of {run.TableName} is a {run.Kind.ToString().ToLowerInvariant()} ({run.Reason}), which isn't read in pages of its {(table.PartitionKey == null ? "whole table" : "periods")} here.", nameof(run));
            }
            this.writer = writer;
            this.settings = settings;
            this.table = table;
            this.run = run;
            this.boundaries = boundaries;
            pagingKey = writer.PagingKey(table);
            snapshotStartedUtc = run.Kind == RunKind.Snapshot && run.State == RunState.Registered ? startedUtc : null;
            nextPeriodStart = run.NextPeriodStart;
            nextChunk = run.NextChunkNumber;
            after = run.ResumeAfter == null ? null : RunResumePoint.Parse(run.ResumeAfter).AfterIn(pagingKey);
            chunkAfter = after;
        }

        /// <summary>
        /// The run, as the cycle read it.
        /// </summary>
        public ExportRunRow Run => run;

        /// <summary>
        /// Whether the run was read to its end.
        /// </summary>
        public bool IsDone => done;

        /// <summary>
        /// The start of the period an export or a repair reads now, once it has passed its first; null for a snapshot, and
        /// for a repair in its first period.
        /// </summary>
        public DateTime? NextPeriodStart => nextPeriodStart;

        /// <summary>
        /// The rows read so far this cycle.
        /// </summary>
        public long RowsRead => rows;

        /// <summary>
        /// The chunks closed so far.
        /// </summary>
        public IReadOnlyList<RunChunk> Chunks => chunks;

        /// <summary>
        /// The open chunk's estimated size, for the cycle's caps.
        /// </summary>
        public long OpenChunkEstimatedBytes => open?.EstimatedBytes ?? 0;

        /// <summary>
        /// Reads one page of up to <paramref name="limit"/> rows.
        /// </summary>
        /// <returns>The rows read: fewer than asked means the period, or the table, came to its end.</returns>
        public async Task<long> ReadPageAsync(int limit, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
            if (done || closed)
            {
                throw new InvalidOperationException($"Run {run.RunNumber} of {run.TableName} has nothing more to read this cycle.");
            }
            var statement = ReadStatement.ForPage(table, pagingKey, period?.Keys, after, limit, stamps);
            long read = 0;
            await writer.ReadAsync(statement, (row, key) =>
            {
                open ??= writer.Open(settings, table, run.Kind.ToOutputKind(), run.RunNumber, period?.Start, nextChunk, run.PositionTag, out openName);
                open.Append(row, run.PositionTag);
                read++;
                lastKey = key;
                if (open.EstimatedBytes >= settings.TargetBytes)
                {
                    CloseChunk();
                }
            }, cancellationToken);
            rows += read;
            if (read > 0)
            {
                after = lastKey;
            }
            if (read < limit)
            {
                EndPeriod();
            }
            return read;
        }

        /// <summary>
        /// Closes the open chunk and gives the run's progress: done, or running with its resume point after the last key
        /// read; its next chunk and period; its rows, this cycle's added; and its tag, whose fingerprint the caller adds.
        /// </summary>
        public RunEffect Close()
        {
            if (closed == false)
            {
                CloseChunk();
                closed = true;
            }
            var resumeAfter = done || after == null ? null : new RunResumePoint(pagingKey, after).ToJson();
            return new RunEffect(run.TableName, run.RunNumber, done ? RunState.Done : RunState.Running, resumeAfter, nextChunk, nextPeriodStart, checked(run.RecordsWritten + rows), run.PositionTag, null, snapshotStartedUtc);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            open?.Dispose();
            open = null;
        }

        // The period, or the table, has no more rows: the chunk ends here, and an export or a repair moves to its next
        // period.
        void EndPeriod()
        {
            CloseChunk();
            if (period?.End is DateTime end)
            {
                // Each period ends above its start, so the run moves on; one that didn't would read the same period forever.
                if (end <= period.Start)
                {
                    throw new InvalidOperationException($"Run {run.RunNumber} of {run.TableName} has a period from {ExportPeriods.Describe(period.Start)} that ends at {ExportPeriods.Describe(end)}, not after it.");
                }
                nextPeriodStart = end;
                period = run.Kind == RunKind.Repair ? RepairPeriods.At(table, run, end) : ExportPeriods.Current(boundaries, end, run.CutoffFrom);
                after = null;
                chunkAfter = null;
                lastKey = null;
            }
            else
            {
                done = true;
            }
        }

        void CloseChunk()
        {
            if (open == null)
            {
                return;
            }
            // A repair's chunk names no period: its bounds keep the period's keys, and its stamps.
            var bounds = new RunReadBounds(table.TableName, run.RunNumber, run.Kind.ToOutputKind(), run.Kind == RunKind.Repair ? null : period?.Start, period?.Keys, pagingKey, chunkAfter, lastKey!, stamps);
            var chunk = writer.Close(open, table, openName, nextChunk, bounds);
            open.Dispose();
            open = null;
            chunks.Add(chunk);
            nextChunk++;
            chunkAfter = lastKey;
        }
    }
}
