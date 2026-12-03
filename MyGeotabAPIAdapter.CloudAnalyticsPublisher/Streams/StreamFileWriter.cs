using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using static MyGeotabAPIAdapter.Database.ConnectionInfo;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams
{
    /// <summary>
    /// What a cycle's stream files carry, where their local copies go, and the size a file is cut at.
    /// </summary>
    /// <param name="PublisherVersion">The publisher's version, in each file's footer.</param>
    /// <param name="AdapterDatabaseVersion">The adapter database's version, in each file's footer.</param>
    /// <param name="SourceEngine">The adapter database's engine.</param>
    /// <param name="SourceName">The MyGeotab database's name, each row's <c>_publisher_source</c>.</param>
    /// <param name="Generation">The generation.</param>
    /// <param name="GenerationToken">The generation's token.</param>
    /// <param name="LocalDirectory">The folder the local copies go in.</param>
    /// <param name="TargetBytes">The table's target file size, in bytes.</param>
    public sealed record StreamFileSettings(
        string PublisherVersion,
        string AdapterDatabaseVersion,
        DataAccessProviderType SourceEngine,
        string SourceName,
        long Generation,
        string GenerationToken,
        string LocalDirectory,
        long TargetBytes);

    /// <summary>
    /// A built stream file: its name, its local copy, the entries it covers, its part and its read bounds.
    /// </summary>
    public sealed record StreamFile(string FileName, BuiltFile Built, long FirstEntryId, long LastEntryId, int Part, StreamReadBounds Bounds);

    /// <summary>
    /// A group whose read returned fewer rows than its entries record.
    /// </summary>
    public sealed record GroupShortfall(string TableName, long FirstEntryId, long LastEntryId, long Expected, long Read);

    /// <summary>
    /// What a stream's groups became: the files, in order, and the groups that came up short. Every group is consumed,
    /// whether or not its rows made a file.
    /// </summary>
    public sealed record StreamFilesResult(IReadOnlyList<StreamFile> Files, IReadOnlyList<GroupShortfall> Shortfalls);

    /// <summary>
    /// What taking a group adds to a cycle, by the writer's plan for its groups: the files it opens, its estimated bytes,
    /// and the read bounds it adds to its file or files.
    /// </summary>
    public readonly record struct GroupCost(int Files, double Bytes, long ReadBoundsBytes);

    /// <summary>
    /// The uncompressed bytes a row of each table takes, as the writer estimates them, over the files built so far; before
    /// a table's first file, from its declared columns.
    /// </summary>
    public sealed class RowSizeEstimates
    {
        readonly ConcurrentDictionary<string, (long Bytes, long Rows)> measured = new(StringComparer.Ordinal);

        /// <summary>
        /// The bytes a row of <paramref name="table"/> takes.
        /// </summary>
        public double GetBytesPerRow(TableDeclaration table, string sourceName)
        {
            ArgumentNullException.ThrowIfNull(table);
            return measured.TryGetValue(table.TableName, out var sizes) && sizes.Rows > 0 ? (double)sizes.Bytes / sizes.Rows : GetDeclaredBytesPerRow(table, sourceName);
        }

        /// <summary>
        /// Adds a built file's rows and their estimated bytes.
        /// </summary>
        public void Record(string tableName, long bytes, long rows)
        {
            if (rows > 0)
            {
                measured.AddOrUpdate(tableName, (bytes, rows), (_, sizes) => (sizes.Bytes + bytes, sizes.Rows + rows));
            }
        }

        // The declared columns at a width per type, a string at 32 bytes, and the publisher's four columns.
        internal static long GetDeclaredBytesPerRow(TableDeclaration table, string sourceName) =>
            table.Columns.Sum(column => column.Type switch
            {
                ParquetType.Int64 or ParquetType.Double or ParquetType.Timestamp => 8L,
                ParquetType.Int32 or ParquetType.Float => 4L,
                ParquetType.Int16 => 2L,
                ParquetType.Boolean => 1L,
                ParquetType.Uuid => 16L,
                ParquetType.String => 32L,
                ParquetType.Bytes => 64L,
                _ => 8L,
            }) + 8 + 8 + OutputKind.Stream.ToOutputName().Length + Encoding.UTF8.GetByteCount(sourceName);
    }

    /// <summary>
    /// Writes a stream's groups into files, and rebuilds a file from its read bounds.
    /// <list type="bullet">
    /// <item>A file's groups are chosen before it's opened, since its name, positions and footer are fixed then:
    /// consecutive whole groups while the file's estimate, rows by the table's bytes per row, stays within the target, and
    /// its read bounds within <see cref="MaxReadBoundsBytes"/>. Its first group always joins.</item>
    /// <item>A file of one group that passes the target as it's written is cut into parts there, between rows: the read
    /// order is unique, so each part's bounds, after the previous part's last row through its own, name its rows. A file
    /// of several groups isn't cut, and overruns its target when the estimate was low.</item>
    /// <item>Every row carries its group's position. A file is opened at its first row, so groups without rows make no
    /// file; they're consumed all the same.</item>
    /// </list>
    /// </summary>
    public sealed class StreamFileWriter
    {
        /// <summary>
        /// The most read bounds a file takes, in bytes, so its pending file row stays small.
        /// </summary>
        public const long MaxReadBoundsBytes = 8L * 1024 * 1024;

        // The bounds' fields other than the groups, with room to spare.
        const long BoundsOverheadBytes = 1024;

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IAdapterRowReader reader;
        readonly IParquetTableWriterFactory writers;
        readonly RowSizeEstimates estimates;
        readonly long maxReadBoundsBytes;

        /// <summary>
        /// Initializes a new instance of the <see cref="StreamFileWriter"/> class.
        /// </summary>
        public StreamFileWriter(IAdapterRowReader reader, IParquetTableWriterFactory writers, RowSizeEstimates estimates)
            : this(reader, writers, estimates, MaxReadBoundsBytes)
        {
        }

        internal StreamFileWriter(IAdapterRowReader reader, IParquetTableWriterFactory writers, RowSizeEstimates estimates, long maxReadBoundsBytes)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(writers);
            ArgumentNullException.ThrowIfNull(estimates);
            this.reader = reader;
            this.writers = writers;
            this.estimates = estimates;
            this.maxReadBoundsBytes = maxReadBoundsBytes;
        }

        /// <summary>
        /// Writes <paramref name="groups"/>, consecutive groups of <paramref name="stream"/>, into files.
        /// </summary>
        public async Task<StreamFilesResult> WriteAsync(StreamFileSettings settings, TableDeclaration table, GcapStream stream, IReadOnlyList<EntryGroup> groups, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(groups);
            var files = new List<StreamFile>();
            var shortfalls = new List<GroupShortfall>();
            foreach (var planned in PlanFiles(settings, table, groups))
            {
                await WritePlannedFileAsync(settings, table, stream, planned, files, shortfalls, cancellationToken);
            }
            return new StreamFilesResult(files, shortfalls);
        }

        /// <summary>
        /// Reads a file's bounds again into a new local copy, under the same name: the same rows, however its statements
        /// are resumed or split this time. The copy is made even if the rows are gone, so the caller can compare.
        /// </summary>
        public async Task<StreamFile> RebuildAsync(StreamFileSettings settings, TableDeclaration table, GcapStream stream, StreamReadBounds bounds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(bounds);
            bounds.Validate();
            if (string.Equals(bounds.TableName, table.TableName, StringComparison.Ordinal) == false || string.Equals(bounds.TableName, stream.TableName, StringComparison.Ordinal) == false
                || string.Equals(bounds.ServiceId, stream.ServiceId, StringComparison.Ordinal) == false)
            {
                throw new ArgumentException($"The bounds are {bounds.TableName}'s by {bounds.ServiceId}, not {table.TableName}'s by {stream.ServiceId}.", nameof(bounds));
            }
            var first = bounds.Groups[0].FirstEntryId;
            var last = bounds.Groups[^1].LastEntryId;
            var part = bounds.Part?.Number ?? 1;
            using var writer = Open(settings, table, first, last, part, out var fileName);
            foreach (var group in bounds.Groups)
            {
                var statements = ReadPlanner.Plan(table, stream, group.Entries).Statements;
                for (var index = 0; index < statements.Count; index++)
                {
                    if (Slice(statements[index], index, bounds.Part) is ReadStatement statement)
                    {
                        await reader.ReadAsync(statement, (row, _) => writer.Append(row, group.Position), cancellationToken);
                    }
                }
            }
            return Close(writer, table, fileName, first, last, part, bounds);
        }

        /// <summary>
        /// The statement as a part's bounds slice it: null when the part has none of its rows.
        /// </summary>
        internal static ReadStatement? Slice(ReadStatement statement, int index, PartBounds? part)
        {
            if (part == null)
            {
                return statement;
            }
            if ((part.After is ReadPosition start && index < start.Statement) || index > part.Through.Statement)
            {
                return null;
            }
            if (part.After is ReadPosition after && index == after.Statement)
            {
                statement = StatementSplitter.ResumeAfter(statement, after.Key);
            }
            return index == part.Through.Statement ? statement with { Through = part.Through.Key } : statement;
        }

        /// <summary>
        /// What each of <paramref name="groups"/> adds to a cycle, in turn, as <see cref="WriteAsync"/> would place them:
        /// a group that joins the file before it adds its bytes and its bounds; one that opens a file adds that file, and a
        /// group over the target, cut into parts that each carry its bounds, adds every part. Groups without rows make no
        /// file, so the count is an upper bound.
        /// </summary>
        public IReadOnlyList<GroupCost> PlanCosts(StreamFileSettings settings, TableDeclaration table, IReadOnlyList<EntryGroup> groups)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(groups);
            var bytesPerRow = estimates.GetBytesPerRow(table, settings.SourceName);
            var costs = new List<GroupCost>(groups.Count);
            var open = false;
            double estimate = 0;
            long boundsBytes = 0;
            foreach (var group in groups)
            {
                var groupBytes = group.RecordCount * bytesPerRow;
                var groupBoundsBytes = StreamReadBounds.MeasureGroup(group);
                if (open && estimate + groupBytes <= settings.TargetBytes && boundsBytes + groupBoundsBytes <= maxReadBoundsBytes)
                {
                    costs.Add(new GroupCost(0, groupBytes, groupBoundsBytes));
                    estimate += groupBytes;
                    boundsBytes += groupBoundsBytes;
                    continue;
                }
                var parts = groupBytes > settings.TargetBytes ? (int)Math.Min(int.MaxValue, Math.Ceiling(groupBytes / settings.TargetBytes)) : 1;
                costs.Add(new GroupCost(parts, groupBytes, (long)parts * (BoundsOverheadBytes + groupBoundsBytes)));
                open = true;
                estimate = groupBytes;
                boundsBytes = BoundsOverheadBytes + groupBoundsBytes;
            }
            return costs;
        }

        /// <summary>
        /// The groups each file takes, chosen before any is opened.
        /// </summary>
        internal IReadOnlyList<IReadOnlyList<EntryGroup>> PlanFiles(StreamFileSettings settings, TableDeclaration table, IReadOnlyList<EntryGroup> groups)
        {
            var bytesPerRow = estimates.GetBytesPerRow(table, settings.SourceName);
            var files = new List<IReadOnlyList<EntryGroup>>();
            var current = new List<EntryGroup>();
            double estimate = 0;
            long boundsBytes = BoundsOverheadBytes;
            foreach (var group in groups)
            {
                var groupBytes = group.RecordCount * bytesPerRow;
                var groupBoundsBytes = StreamReadBounds.MeasureGroup(group);
                if (current.Count > 0 && (estimate + groupBytes > settings.TargetBytes || boundsBytes + groupBoundsBytes > maxReadBoundsBytes))
                {
                    files.Add(current);
                    current = new List<EntryGroup>();
                    estimate = 0;
                    boundsBytes = BoundsOverheadBytes;
                }
                current.Add(group);
                estimate += groupBytes;
                boundsBytes += groupBoundsBytes;
            }
            if (current.Count > 0)
            {
                files.Add(current);
            }
            return files;
        }

        async Task WritePlannedFileAsync(StreamFileSettings settings, TableDeclaration table, GcapStream stream, IReadOnlyList<EntryGroup> groups, List<StreamFile> files, List<GroupShortfall> shortfalls, CancellationToken cancellationToken)
        {
            var first = groups[0].FirstEntryId;
            var last = groups[^1].LastEntryId;
            var cuttable = groups.Count == 1;
            IParquetTableWriter? writer = null;
            var fileName = string.Empty;
            var part = 1;
            ReadPosition? after = null;
            ReadPosition? lastRead = null;
            try
            {
                foreach (var group in groups)
                {
                    var statements = ReadPlanner.Plan(table, stream, group.Entries).Statements;
                    long read = 0;
                    for (var index = 0; index < statements.Count; index++)
                    {
                        var statementIndex = index;
                        await reader.ReadAsync(statements[index], (row, orderKey) =>
                        {
                            writer ??= Open(settings, table, first, last, part, out fileName);
                            writer.Append(row, group.Position);
                            read++;
                            lastRead = new ReadPosition(statementIndex, orderKey);
                            if (cuttable && writer.EstimatedBytes >= settings.TargetBytes)
                            {
                                // The cut: this part ends at this row, and the next opens at the next row, if any.
                                files.Add(Close(writer, table, fileName, first, last, part, new StreamReadBounds(table.TableName, stream.ServiceId, groups, new PartBounds(part, after, lastRead))));
                                writer.Dispose();
                                writer = null;
                                after = lastRead;
                                part++;
                            }
                        }, cancellationToken);
                    }
                    // Only an insert-only feed's count is exact: an upsert's or a reference table's rows may have moved
                    // on to a later batch, and a location intent's shortfall comes from its settled count.
                    if (stream.TableClass == GcapTableClass.InsertOnlyFeed && read < group.RecordCount)
                    {
                        shortfalls.Add(new GroupShortfall(table.TableName, group.FirstEntryId, group.LastEntryId, group.RecordCount, read));
                        logger.Warn($"{table.TableName}'s manifest entries {group.FirstEntryId.ToString(CultureInfo.InvariantCulture)} to {group.LastEntryId.ToString(CultureInfo.InvariantCulture)} record {group.RecordCount.ToString(CultureInfo.InvariantCulture)} row(s), and the adapter's table holds {read.ToString(CultureInfo.InvariantCulture)} of them.");
                    }
                }
                if (writer != null)
                {
                    var partBounds = part == 1 ? null : new PartBounds(part, after, lastRead!);
                    files.Add(Close(writer, table, fileName, first, last, part, new StreamReadBounds(table.TableName, stream.ServiceId, groups, partBounds)));
                }
            }
            finally
            {
                writer?.Dispose();
            }
        }

        IParquetTableWriter Open(StreamFileSettings settings, TableDeclaration table, long first, long last, int part, out string fileName)
        {
            fileName = OutputNames.StreamFile(table.TableName, settings.Generation, settings.GenerationToken, first, last, part);
            var identity = new OutputFileIdentity(settings.PublisherVersion, settings.AdapterDatabaseVersion, settings.SourceEngine, settings.SourceName, settings.Generation, settings.GenerationToken, OutputKind.Stream, first, last, null);
            return writers.Create(Path.Combine(settings.LocalDirectory, fileName), table, identity);
        }

        StreamFile Close(IParquetTableWriter writer, TableDeclaration table, string fileName, long first, long last, int part, StreamReadBounds bounds)
        {
            var estimatedBytes = writer.EstimatedBytes;
            var built = writer.Close();
            estimates.Record(table.TableName, estimatedBytes, built.RowCount);
            return new StreamFile(fileName, built, first, last, part, bounds);
        }
    }
}
