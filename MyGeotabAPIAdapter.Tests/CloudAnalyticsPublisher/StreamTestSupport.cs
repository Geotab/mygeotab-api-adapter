using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace MyGeotabAPIAdapter.Tests
{
    /// <summary>
    /// The row reader over the adapter's tables in memory: each statement's rows as <see cref="InMemoryAdapterTables"/>
    /// returns them, through the real reader's resumes and splits, with the timeouts a script asks for; and
    /// <paramref name="beforeRead"/>, if given, called before each statement is read.
    /// </summary>
    sealed class FakeAdapterRowReader(InMemoryAdapterTables tables, Func<int, int?> timeoutAfter = null, Action<ReadStatement> beforeRead = null) : IAdapterRowReader
    {
        /// <summary>Every statement attempted, in order, over all reads.</summary>
        public List<ReadStatement> Attempted { get; } = [];

        /// <summary>The reads' summaries, in order.</summary>
        public List<RowReadSummary> Summaries { get; } = [];

        /// <summary>Every count, in order.</summary>
        public List<LocationCountStatement> Counted { get; } = [];

        public Task<IReadOnlyDictionary<DateTime, long>> CountAsync(LocationCountStatement count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Counted.Add(count);
            return Task.FromResult(tables.Count(count));
        }

        public async Task<RowReadSummary> ReadAsync(ReadStatement statement, Action<DbDataReader, OrderKey> onRow, CancellationToken cancellationToken)
        {
            beforeRead?.Invoke(statement);
            var summary = await AdapterRowReader.ReadStatementsAsync(statement, onRow, Attempts(tables, timeoutAfter ?? (_ => null), Attempted), tables.UuidOrder, cancellationToken);
            Summaries.Add(summary);
            return summary;
        }

        /// <summary>
        /// Attempts against the rows in memory. <paramref name="timeoutAfter"/> gives, for an attempt's number within its
        /// read, the rows it returns before it times out: 0 times out before any row, more only if the statement has more
        /// rows; null never.
        /// </summary>
        public static Func<ReadStatement, int, Action<DbDataReader, OrderKey>, CancellationToken, Task<ReadAttempt>> Attempts(InMemoryAdapterTables tables, Func<int, int?> timeoutAfter, List<ReadStatement> attempted)
        {
            return async (statement, number, onRow, cancellationToken) =>
            {
                attempted.Add(statement);
                var rows = tables.Read(statement);
                var limit = timeoutAfter(number);
                var timesOut = limit is int rowsBefore && (rowsBefore == 0 || rowsBefore < rows.Count);
                var passed = timesOut ? limit.Value : rows.Count;
                using var data = new DataTable();
                foreach (var column in statement.Table.Columns)
                {
                    data.Columns.Add(column.Name, ClrTypeOf(column.Type));
                }
                foreach (var row in rows.Take(passed))
                {
                    data.Rows.Add(statement.Table.Columns.Select(column => row[column.Name] ?? DBNull.Value).ToArray());
                }
                OrderKey lastRead = null;
                using (var reader = data.CreateDataReader())
                {
                    var index = 0;
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        lastRead = InMemoryAdapterTables.OrderKeyOf(statement, rows[index++]);
                        onRow(reader, lastRead);
                    }
                }
                var timeout = timesOut ? ExceptionDispatchInfo.Capture(new TimeoutException($"Attempt {number} timed out.")) : null;
                return new ReadAttempt(passed, lastRead, timeout);
            };
        }

        // The type a database reader returns for a column of each declared type, as the Parquet writer expects it.
        static Type ClrTypeOf(ParquetType type) => type switch
        {
            ParquetType.Int64 => typeof(long),
            ParquetType.Int32 => typeof(int),
            ParquetType.Int16 => typeof(short),
            ParquetType.Boolean => typeof(bool),
            ParquetType.Double => typeof(double),
            ParquetType.Float => typeof(float),
            ParquetType.String => typeof(string),
            ParquetType.Uuid => typeof(Guid),
            ParquetType.Bytes => typeof(byte[]),
            ParquetType.Timestamp => typeof(DateTime),
            _ => typeof(object),
        };
    }

    /// <summary>
    /// Writers that record each row's id and position and estimate a fixed size a row, so cuts fall where a test expects.
    /// </summary>
    sealed class RecordingWriterFactory(long bytesPerRow) : IParquetTableWriterFactory
    {
        public List<RecordingWriter> Created { get; } = [];

        public IParquetTableWriter Create(string path, TableDeclaration declaration, OutputFileIdentity identity)
        {
            identity.Validate();
            var writer = new RecordingWriter(path, declaration, identity, bytesPerRow);
            Created.Add(writer);
            return writer;
        }
    }

    sealed class RecordingWriter(string path, TableDeclaration declaration, OutputFileIdentity identity, long bytesPerRow) : IParquetTableWriter
    {
        public string Path { get; } = path;

        public OutputFileIdentity Identity { get; } = identity;

        public List<(long Id, long Position)> Rows { get; } = [];

        public bool Closed { get; private set; }

        public bool Disposed { get; private set; }

        public TableDeclaration Declaration { get; } = declaration;

        public long RowCount => Rows.Count;

        public long EstimatedBytes => Rows.Count * bytesPerRow;

        public void Append(DbDataReader reader, long position)
        {
            if (Closed || position < Identity.PositionFirst || position > Identity.PositionLast)
            {
                throw new InvalidOperationException($"Position {position} doesn't fit a file of {Identity.PositionFirst} to {Identity.PositionLast}, or the file is closed.");
            }
            Rows.Add((reader.GetInt64(reader.GetOrdinal("id")), position));
        }

        public BuiltFile Close()
        {
            Closed = true;
            return new BuiltFile(Path, RowCount, EstimatedBytes, $"sha-{Rows.Count}", $"md5-{Rows.Count}");
        }

        public void Dispose() => Disposed = true;
    }
}
