namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output
{
    /// <summary>
    /// What a data file holds: a stream's batches, or one of a run's kinds. It's in the file's name, its footer and its
    /// <c>_publisher_kind</c> column.
    /// </summary>
    public enum OutputKind
    {
        /// <summary>Rows from a stream's manifest entries.</summary>
        Stream,

        /// <summary>Rows from an export run: a table's history, period by period.</summary>
        Export,

        /// <summary>Rows from a snapshot run: a whole small table.</summary>
        Snapshot,

        /// <summary>Rows from a repair run: a range a gap or a purge left unpublished.</summary>
        Repair
    }

    /// <summary>
    /// The names the output files use for each <see cref="OutputKind"/>.
    /// </summary>
    public static class OutputKindNames
    {
        /// <summary>
        /// Returns the name <paramref name="kind"/> has in file names, footers and the <c>_publisher_kind</c> column.
        /// </summary>
        public static string ToOutputName(this OutputKind kind)
        {
            return kind switch
            {
                OutputKind.Stream => "stream",
                OutputKind.Export => "export",
                OutputKind.Snapshot => "snapshot",
                OutputKind.Repair => "repair",
                _ => throw new NotSupportedException($"The '{kind}' OutputKind is not supported.")
            };
        }
    }
}
