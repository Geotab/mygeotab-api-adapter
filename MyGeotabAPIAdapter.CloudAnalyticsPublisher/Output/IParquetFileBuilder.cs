namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// Builds one Parquet file, row by row: each column of a row is set once, through the setter of its type or as null,
    /// then the row ends. This is the seam between the publisher and its Parquet library: one class implements it, so a
    /// swap of library touches that class alone. Both the data files and the publication log are written through it.
    /// After any exception the builder can only be disposed, which deletes the file.
    /// </summary>
    public interface IParquetFileBuilder : IDisposable
    {
        /// <summary>
        /// The file's columns, in order.
        /// </summary>
        IReadOnlyList<OutputColumn> Columns { get; }

        /// <summary>
        /// The rows ended so far.
        /// </summary>
        long RowCount { get; }

        /// <summary>
        /// The estimated uncompressed size of the values set so far, as the row-group cap counts it: 8 bytes for each
        /// INT64, DOUBLE or timestamp, 4 for each INT32 or FLOAT, 1 for each BOOLEAN, the UTF-8 length of text, the length
        /// of bytes, nothing for a null. The built file is smaller, compression permitting.
        /// </summary>
        long EstimatedBytes { get; }

        /// <summary>Sets an OPTIONAL column of the current row to null.</summary>
        void SetNull(int column);

        /// <summary>Sets an INT64 column of the current row.</summary>
        void SetInt64(int column, long value);

        /// <summary>Sets an INT32 column of the current row.</summary>
        void SetInt32(int column, int value);

        /// <summary>Sets an INT(16) column of the current row.</summary>
        void SetInt16(int column, short value);

        /// <summary>Sets a BOOLEAN column of the current row.</summary>
        void SetBoolean(int column, bool value);

        /// <summary>Sets a DOUBLE column of the current row.</summary>
        void SetDouble(int column, double value);

        /// <summary>Sets a FLOAT column of the current row.</summary>
        void SetFloat(int column, float value);

        /// <summary>Sets a text or uuid column of the current row.</summary>
        void SetString(int column, string value);

        /// <summary>Sets a bytes column of the current row.</summary>
        void SetBytes(int column, byte[] value);

        /// <summary>
        /// Sets a timestamp column of the current row to the UTC instant <paramref name="value"/> holds, floored to a whole
        /// microsecond. Its <see cref="DateTime.Kind"/> is ignored: database times are UTC, never converted.
        /// </summary>
        void SetTimestamp(int column, DateTime value);

        /// <summary>
        /// Ends the current row, once every column has been set.
        /// </summary>
        void EndRow();

        /// <summary>
        /// Writes the file's last row group and footer, flushes the file to disk, and measures it from the file as written.
        /// </summary>
        BuiltFile Close();
    }

    /// <summary>
    /// Creates <see cref="IParquetFileBuilder"/>s.
    /// </summary>
    public interface IParquetFileBuilderFactory
    {
        /// <summary>
        /// Starts a file at <paramref name="path"/>, replacing any file there, with <paramref name="columns"/> and the
        /// footer metadata <paramref name="footer"/>.
        /// </summary>
        IParquetFileBuilder Create(string path, IReadOnlyList<OutputColumn> columns, IReadOnlyDictionary<string, string> footer);
    }
}
