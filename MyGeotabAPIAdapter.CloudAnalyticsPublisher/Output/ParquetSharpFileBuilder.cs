using NLog;
using ParquetSharp;
using ParquetSharp.Schema;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Builds a Parquet file with ParquetSharp, the only class that uses the library.
    /// <list type="bullet">
    /// <item>The schema is declared node by node, never left to the library's defaults: OPTIONAL or REQUIRED as each
    /// column says; INT64 and INT32 unannotated; INT32 annotated INT(16, signed); BOOLEAN; DOUBLE; FLOAT; BYTE_ARRAY
    /// annotated STRING for text and uuids; BYTE_ARRAY unannotated for bytes; INT64 annotated TIMESTAMP(isAdjustedToUTC =
    /// true, MICROS).</item>
    /// <item>Snappy compression, statistics, dictionaries and the page index are set explicitly; the rest, including
    /// <c>created_by</c>, are the library's.</item>
    /// <item>Timestamps are floored to a whole microsecond here, because the library's own conversion truncates toward
    /// zero, which rounds a value before 1970 up.</item>
    /// <item>Text is encoded as UTF-8 by the library, which writes an unpaired UTF-16 surrogate (only SQL Server's
    /// <c>nvarchar</c> can hold one) as U+FFFD. Such a value never fails the file; <see cref="Close"/> logs a warning per
    /// column with how many values held one.</item>
    /// <item>Values are staged per column and passed to the library in chunks, into one buffered row group at a time,
    /// which closes at the caps of <see cref="ParquetWriterOptions"/>.</item>
    /// <item><see cref="Close"/> writes the footer to the path, flushes the file to disk, then reads it once for its size,
    /// SHA-256 and MD5. Disposing the builder without closing it deletes the file: the library's own dispose writes a
    /// footer, which would make a partial file look complete.</item>
    /// </list>
    /// </summary>
    public sealed class ParquetSharpFileBuilder : IParquetFileBuilder
    {
        enum State { Open, Closed, Abandoned }

        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        readonly string path;
        readonly ParquetWriterOptions options;
        readonly Action<string> flushToDisk;
        readonly StagedColumn[] stagedColumns;
        readonly bool[] setInRow;
        readonly long[] unpairedSurrogateValues;
        readonly List<IDisposable> nativeObjects = [];
        ParquetFileWriter? writer;
        RowGroupWriter? rowGroup;
        State state;
        int setCount;
        int chunkRows;
        long chunkBytes;
        long rowGroupRows;
        long rowGroupBytes;
        long closedRowGroupBytes;

        /// <summary>
        /// Starts a file at <paramref name="path"/>, replacing any file there.
        /// </summary>
        /// <param name="path">The file's path.</param>
        /// <param name="columns">The file's columns, in order, with distinct names.</param>
        /// <param name="footer">The footer's key-value metadata.</param>
        /// <param name="options">The writer's caps.</param>
        /// <param name="flushToDisk">Flushes the closed file at a path to disk; <see cref="FlushToDisk"/> unless a test
        /// replaces it.</param>
        public ParquetSharpFileBuilder(string path, IReadOnlyList<OutputColumn> columns, IReadOnlyDictionary<string, string> footer, ParquetWriterOptions options, Action<string>? flushToDisk = null)
        {
            options.Validate();
            if (columns.Count == 0)
            {
                throw new ArgumentException("A file needs at least one column.", nameof(columns));
            }
            var duplicate = columns.GroupBy(column => column.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
            {
                throw new ArgumentException($"The column name {duplicate.Key} appears more than once.", nameof(columns));
            }
            this.path = path;
            this.options = options;
            this.flushToDisk = flushToDisk ?? FlushToDisk;
            Columns = columns;
            stagedColumns = columns.Select(column => StagedColumn.Create(column, options.MaxChunkRows)).ToArray();
            setInRow = new bool[columns.Count];
            unpairedSurrogateValues = new long[columns.Count];
            try
            {
                var fields = columns.Select(CreateNode).ToArray();
                var schema = Keep(new GroupNode("schema", Repetition.Required, fields));
                var properties = Keep(CreateWriterProperties());
                writer = new ParquetFileWriter(path, schema, properties, footer);
            }
            catch
            {
                DisposeNativeObjects();
                throw;
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<OutputColumn> Columns { get; }

        /// <inheritdoc/>
        public long RowCount { get; private set; }

        /// <inheritdoc/>
        public long EstimatedBytes => closedRowGroupBytes + rowGroupBytes + chunkBytes;

        /// <inheritdoc/>
        public void SetNull(int column)
        {
            Staged<StagedColumn>(column).AddNull();
            MarkSet(column, 0);
        }

        /// <inheritdoc/>
        public void SetInt64(int column, long value) => MarkSet(column, Staged<ValueColumn<long>>(column).Add(value));

        /// <inheritdoc/>
        public void SetInt32(int column, int value) => MarkSet(column, Staged<ValueColumn<int>>(column).Add(value));

        /// <inheritdoc/>
        public void SetInt16(int column, short value) => MarkSet(column, Staged<ValueColumn<short>>(column).Add(value));

        /// <inheritdoc/>
        public void SetBoolean(int column, bool value) => MarkSet(column, Staged<ValueColumn<bool>>(column).Add(value));

        /// <inheritdoc/>
        public void SetDouble(int column, double value) => MarkSet(column, Staged<ValueColumn<double>>(column).Add(value));

        /// <inheritdoc/>
        public void SetFloat(int column, float value) => MarkSet(column, Staged<ValueColumn<float>>(column).Add(value));

        /// <inheritdoc/>
        public void SetString(int column, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Staged<ReferenceColumn<string>>(column).Add(value);
            int valueBytes;
            try
            {
                valueBytes = StrictUtf8.GetByteCount(value);
            }
            catch (EncoderFallbackException)
            {
                // An unpaired surrogate: the library writes it as U+FFFD, the bytes the lenient encoding counts.
                valueBytes = System.Text.Encoding.UTF8.GetByteCount(value);
                unpairedSurrogateValues[column]++;
            }
            MarkSet(column, valueBytes);
        }

        /// <inheritdoc/>
        public void SetBytes(int column, byte[] value)
        {
            ArgumentNullException.ThrowIfNull(value);
            Staged<ReferenceColumn<byte[]>>(column).Add(value);
            MarkSet(column, value.Length);
        }

        /// <inheritdoc/>
        public void SetTimestamp(int column, DateTime value) => MarkSet(column, Staged<ValueColumn<DateTime>>(column).Add(OutputTimes.ToWholeMicroseconds(value)));

        /// <inheritdoc/>
        public void EndRow()
        {
            EnsureOpen();
            if (setCount != stagedColumns.Length)
            {
                var missing = Columns.Where((_, index) => setInRow[index] == false).Select(column => column.Name);
                throw new InvalidOperationException($"The row has no value for {string.Join(", ", missing)}.");
            }
            Array.Clear(setInRow);
            setCount = 0;
            RowCount++;
            chunkRows++;
            rowGroupRows++;
            if (chunkRows >= options.MaxChunkRows || chunkBytes >= options.MaxChunkBytes)
            {
                WriteChunk();
            }
            if (rowGroupRows >= options.MaxRowGroupRows || rowGroupBytes + chunkBytes >= options.MaxRowGroupBytes)
            {
                CloseRowGroup();
            }
        }

        /// <inheritdoc/>
        public BuiltFile Close()
        {
            EnsureOpen();
            if (setCount != 0)
            {
                throw new InvalidOperationException("A row was started and not ended.");
            }
            BuiltFile built;
            try
            {
                CloseRowGroup();
                writer!.Close();
                writer.Dispose();
                writer = null;
                DisposeNativeObjects();
                flushToDisk(path);
                var (sizeBytes, sha256, md5) = Measure(path);
                state = State.Closed;
                built = new BuiltFile(path, RowCount, sizeBytes, sha256, md5);
            }
            catch
            {
                Abandon();
                throw;
            }
            // After the try, so a failure to log can never delete a file that was closed.
            WarnOfUnpairedSurrogates();
            return built;
        }

        /// <summary>
        /// Deletes the file unless <see cref="Close"/> returned it.
        /// </summary>
        public void Dispose()
        {
            if (state == State.Open)
            {
                Abandon();
            }
        }

        /// <summary>
        /// Flushes the closed file at <paramref name="path"/> to disk: FlushFileBuffers on Windows, fsync elsewhere.
        /// </summary>
        public static void FlushToDisk(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.Flush(flushToDisk: true);
        }

        /// <summary>
        /// Returns the writer properties every file is written with: Snappy compression, statistics, dictionaries and the
        /// page index, each set explicitly.
        /// </summary>
        internal static WriterProperties CreateWriterProperties()
        {
            using var builder = new WriterPropertiesBuilder();
            return builder.Compression(Compression.Snappy).EnableStatistics().EnableDictionary().EnableWritePageIndex().Build();
        }

        TColumn Staged<TColumn>(int column) where TColumn : StagedColumn
        {
            EnsureOpen();
            if ((uint)column >= (uint)stagedColumns.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(column), column, $"The file has {stagedColumns.Length} columns.");
            }
            if (setInRow[column])
            {
                throw new InvalidOperationException($"The column {Columns[column].Name} was already set in this row.");
            }
            return stagedColumns[column] as TColumn ?? throw new InvalidOperationException($"The column {Columns[column].Name} is {Columns[column].Type}, which this setter can't set.");
        }

        void MarkSet(int column, long valueBytes)
        {
            setInRow[column] = true;
            setCount++;
            chunkBytes += valueBytes;
        }

        void WarnOfUnpairedSurrogates()
        {
            for (var index = 0; index < unpairedSurrogateValues.Length; index++)
            {
                if (unpairedSurrogateValues[index] > 0)
                {
                    logger.Warn($"{Path.GetFileName(path)}: {unpairedSurrogateValues[index].ToString(CultureInfo.InvariantCulture)} value(s) of column {Columns[index].Name} held an unpaired UTF-16 surrogate, which UTF-8 can't encode; each was written as U+FFFD.");
                }
            }
        }

        void EnsureOpen()
        {
            if (state != State.Open)
            {
                throw new InvalidOperationException($"The file {path} is {(state == State.Closed ? "closed" : "abandoned")}.");
            }
        }

        void WriteChunk()
        {
            if (chunkRows == 0)
            {
                return;
            }
            if (rowGroup == null)
            {
                rowGroup = writer!.AppendBufferedRowGroup();
                for (var index = 0; index < stagedColumns.Length; index++)
                {
                    stagedColumns[index].OpenWriter(rowGroup, index);
                }
            }
            foreach (var stagedColumn in stagedColumns)
            {
                stagedColumn.WriteStaged();
            }
            rowGroupBytes += chunkBytes;
            chunkRows = 0;
            chunkBytes = 0;
        }

        void CloseRowGroup()
        {
            WriteChunk();
            if (rowGroup == null)
            {
                return;
            }
            foreach (var stagedColumn in stagedColumns)
            {
                stagedColumn.CloseWriter();
            }
            rowGroup.Close();
            rowGroup.Dispose();
            rowGroup = null;
            closedRowGroupBytes += rowGroupBytes;
            rowGroupBytes = 0;
            rowGroupRows = 0;
        }

        void Abandon()
        {
            state = State.Abandoned;
            foreach (var stagedColumn in stagedColumns)
            {
                IgnoreFailure(stagedColumn.CloseWriter);
            }
            IgnoreFailure(() => rowGroup?.Dispose());
            IgnoreFailure(() => writer?.Dispose());
            rowGroup = null;
            writer = null;
            DisposeNativeObjects();
            // Best effort: a file left behind was never returned by Close, so nothing records or publishes it.
            IgnoreFailure(() => File.Delete(path));
        }

        void DisposeNativeObjects()
        {
            for (var index = nativeObjects.Count - 1; index >= 0; index--)
            {
                IgnoreFailure(nativeObjects[index].Dispose);
            }
            nativeObjects.Clear();
        }

        static void IgnoreFailure(Action action)
        {
            try
            {
                action();
            }
            catch (Exception)
            {
                // Abandoning a file must not throw: it runs while another exception is propagating.
            }
        }

        T Keep<T>(T nativeObject) where T : IDisposable
        {
            nativeObjects.Add(nativeObject);
            return nativeObject;
        }

        Node CreateNode(OutputColumn column)
        {
            var repetition = column.Required ? Repetition.Required : Repetition.Optional;
            var (logicalType, physicalType) = column.Type switch
            {
                ParquetType.Int64 => (LogicalType.None(), PhysicalType.Int64),
                ParquetType.Int32 => (LogicalType.None(), PhysicalType.Int32),
                ParquetType.Int16 => (LogicalType.Int(16, isSigned: true), PhysicalType.Int32),
                ParquetType.Boolean => (LogicalType.None(), PhysicalType.Boolean),
                ParquetType.Double => (LogicalType.None(), PhysicalType.Double),
                ParquetType.Float => (LogicalType.None(), PhysicalType.Float),
                ParquetType.String or ParquetType.Uuid => (LogicalType.String(), PhysicalType.ByteArray),
                ParquetType.Bytes => (LogicalType.None(), PhysicalType.ByteArray),
                ParquetType.Timestamp => (LogicalType.Timestamp(isAdjustedToUtc: true, TimeUnit.Micros), PhysicalType.Int64),
                _ => throw new NotSupportedException($"The '{column.Type}' ParquetType is not supported.")
            };
            Keep(logicalType);
            return Keep(new PrimitiveNode(column.Name, repetition, logicalType, physicalType));
        }

        static (long SizeBytes, string Sha256, string Md5) Measure(string path)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            var buffer = new byte[1 << 20];
            long sizeBytes = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                md5.AppendData(buffer, 0, read);
                sizeBytes += read;
            }
            return (sizeBytes, Convert.ToHexStringLower(sha256.GetHashAndReset()), Convert.ToHexStringLower(md5.GetHashAndReset()));
        }

        /// <summary>
        /// A column's staged values, between chunks, and its writer for the open row group.
        /// </summary>
        abstract class StagedColumn(OutputColumn column)
        {
            public OutputColumn Column { get; } = column;

            public abstract void AddNull();

            public abstract void OpenWriter(RowGroupWriter rowGroup, int index);

            /// <summary>Passes the staged values to the column's writer and empties the stage.</summary>
            public abstract void WriteStaged();

            public abstract void CloseWriter();

            public static StagedColumn Create(OutputColumn column, int capacity)
            {
                return column.Type switch
                {
                    ParquetType.Int64 => new ValueColumn<long>(column, capacity, 8),
                    ParquetType.Int32 => new ValueColumn<int>(column, capacity, 4),
                    ParquetType.Int16 => new ValueColumn<short>(column, capacity, 4),
                    ParquetType.Boolean => new ValueColumn<bool>(column, capacity, 1),
                    ParquetType.Double => new ValueColumn<double>(column, capacity, 8),
                    ParquetType.Float => new ValueColumn<float>(column, capacity, 4),
                    ParquetType.String or ParquetType.Uuid => new ReferenceColumn<string>(column, capacity),
                    ParquetType.Bytes => new ReferenceColumn<byte[]>(column, capacity),
                    ParquetType.Timestamp => new ValueColumn<DateTime>(column, capacity, 8),
                    _ => throw new NotSupportedException($"The '{column.Type}' ParquetType is not supported.")
                };
            }

            protected InvalidOperationException NullInRequiredColumn()
            {
                return new InvalidOperationException($"The column {Column.Name} is REQUIRED, so it can't be null.");
            }
        }

        /// <summary>
        /// A column of a value type, written as <typeparamref name="T"/> when REQUIRED and as its nullable form when
        /// OPTIONAL.
        /// </summary>
        sealed class ValueColumn<T>(OutputColumn column, int capacity, int valueBytes) : StagedColumn(column) where T : struct
        {
            readonly T?[] staged = new T?[capacity];
            readonly T[] requiredValues = column.Required ? new T[capacity] : [];
            int count;
            LogicalColumnWriter<T>? requiredWriter;
            LogicalColumnWriter<T?>? optionalWriter;

            /// <summary>Stages <paramref name="value"/> and returns its estimated size.</summary>
            public long Add(T value)
            {
                staged[count++] = value;
                return valueBytes;
            }

            public override void AddNull()
            {
                if (Column.Required)
                {
                    throw NullInRequiredColumn();
                }
                staged[count++] = null;
            }

            public override void OpenWriter(RowGroupWriter rowGroup, int index)
            {
                if (Column.Required)
                {
                    requiredWriter = rowGroup.Column(index).LogicalWriter<T>();
                }
                else
                {
                    optionalWriter = rowGroup.Column(index).LogicalWriter<T?>();
                }
            }

            public override void WriteStaged()
            {
                if (count == 0)
                {
                    return;
                }
                if (requiredWriter != null)
                {
                    for (var index = 0; index < count; index++)
                    {
                        requiredValues[index] = staged[index]!.Value;
                    }
                    requiredWriter.WriteBatch(requiredValues.AsSpan(0, count));
                }
                else
                {
                    optionalWriter!.WriteBatch(staged.AsSpan(0, count));
                }
                count = 0;
            }

            public override void CloseWriter()
            {
                requiredWriter?.Dispose();
                optionalWriter?.Dispose();
                requiredWriter = null;
                optionalWriter = null;
            }
        }

        /// <summary>
        /// A column of text or bytes. The library refuses a null in a REQUIRED column too; this refuses it first, naming
        /// the column.
        /// </summary>
        sealed class ReferenceColumn<T>(OutputColumn column, int capacity) : StagedColumn(column) where T : class
        {
            readonly T?[] staged = new T?[capacity];
            int count;
            LogicalColumnWriter<T?>? writer;

            public void Add(T value)
            {
                staged[count++] = value;
            }

            public override void AddNull()
            {
                if (Column.Required)
                {
                    throw NullInRequiredColumn();
                }
                staged[count++] = null;
            }

            public override void OpenWriter(RowGroupWriter rowGroup, int index)
            {
                writer = rowGroup.Column(index).LogicalWriter<T?>();
            }

            public override void WriteStaged()
            {
                if (count == 0)
                {
                    return;
                }
                writer!.WriteBatch(staged.AsSpan(0, count));
                Array.Clear(staged, 0, count);
                count = 0;
            }

            public override void CloseWriter()
            {
                writer?.Dispose();
                writer = null;
            }
        }
    }

    /// <summary>
    /// Creates <see cref="ParquetSharpFileBuilder"/>s with one set of caps.
    /// </summary>
    public sealed class ParquetSharpFileBuilderFactory(ParquetWriterOptions options) : IParquetFileBuilderFactory
    {
        /// <inheritdoc/>
        public IParquetFileBuilder Create(string path, IReadOnlyList<OutputColumn> columns, IReadOnlyDictionary<string, string> footer)
        {
            return new ParquetSharpFileBuilder(path, columns, footer, options);
        }
    }
}
