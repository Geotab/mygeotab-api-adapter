namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// A file built in the working directory, closed and flushed to disk, as the cycle records it before publishing: a
    /// local file counts only once its writer has returned this.
    /// </summary>
    /// <param name="Path">The file's path.</param>
    /// <param name="RowCount">Its rows.</param>
    /// <param name="SizeBytes">Its size, read from the file as written.</param>
    /// <param name="Sha256">Its SHA-256 in lowercase hexadecimal, read from the file as written.</param>
    /// <param name="Md5">Its MD5 in lowercase hexadecimal, read from the file as written.</param>
    /// <param name="KeyFrom">A data file's lowest partition key value, as a UTC instant in whole microseconds; null for an
    /// unpartitioned table, a file without rows, or the log.</param>
    /// <param name="KeyTo">A data file's highest partition key value, likewise.</param>
    public sealed record BuiltFile(string Path, long RowCount, long SizeBytes, string Sha256, string Md5, DateTime? KeyFrom = null, DateTime? KeyTo = null);
}
