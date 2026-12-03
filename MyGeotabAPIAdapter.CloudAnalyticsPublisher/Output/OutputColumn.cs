namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// A column of an output file: its name, its type, and whether every row has a value. Adapter columns are never
    /// required, so a later adapter release that relaxes a NOT NULL changes no file's schema; the publisher's own columns
    /// are.
    /// </summary>
    /// <param name="Name">The column's name in the file.</param>
    /// <param name="Type">The column's output type.</param>
    /// <param name="Required">Whether every row has a value (REQUIRED); otherwise the column is OPTIONAL.</param>
    public sealed record OutputColumn(string Name, ParquetType Type, bool Required);
}
