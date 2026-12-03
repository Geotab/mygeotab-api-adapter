using System.Data.Common;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Writes one data file of a published table: the declared columns, read by name from a database reader, then the
    /// publisher's four. Closing it returns the row count, the size, the checksums and the partition-key range.
    /// Disposing it before it's closed deletes the file.
    /// </summary>
    public interface IParquetTableWriter : IDisposable
    {
        /// <summary>
        /// The table's declaration.
        /// </summary>
        TableDeclaration Declaration { get; }

        /// <summary>
        /// The rows appended so far.
        /// </summary>
        long RowCount { get; }

        /// <summary>
        /// The estimated uncompressed size of the rows appended so far (<see cref="IParquetFileBuilder.EstimatedBytes"/>):
        /// a file cut by it is never larger than the target.
        /// </summary>
        long EstimatedBytes { get; }

        /// <summary>
        /// Appends <paramref name="reader"/>'s current row, tagged with <paramref name="position"/>. The reader's columns
        /// must be the declaration's, in order; it's checked the first time each reader is passed, so a reader moved on to
        /// another result set must not be passed again. A stream file's positions must lie within its first and last
        /// entry; a run's file takes only its position tag.
        /// </summary>
        void Append(DbDataReader reader, long position);

        /// <summary>
        /// Writes the file out, flushes it to disk and measures it.
        /// </summary>
        BuiltFile Close();
    }

    /// <summary>
    /// Creates <see cref="IParquetTableWriter"/>s.
    /// </summary>
    public interface IParquetTableWriterFactory
    {
        /// <summary>
        /// Starts a data file at <paramref name="path"/> for <paramref name="declaration"/>, identified by
        /// <paramref name="identity"/>.
        /// </summary>
        IParquetTableWriter Create(string path, TableDeclaration declaration, OutputFileIdentity identity);
    }
}
