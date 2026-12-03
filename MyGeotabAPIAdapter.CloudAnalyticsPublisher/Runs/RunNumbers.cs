using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Run numbers, reserved in the marker before any run uses them: a run's number is in its files' names, and the marker
    /// never goes back, so a <c>gcap</c> restored from a backup still gets numbers its files never had.
    /// </summary>
    public static class RunNumbers
    {
        /// <summary>
        /// Reserves the next number of each table in <paramref name="tables"/>, in order, a table named twice getting two
        /// consecutive numbers. A table's next number is one above both the marker's last reserved and the highest in
        /// <c>gcap</c>, so a destination rolled back behind <c>gcap</c> can't hand out a number a run already has.
        /// </summary>
        /// <param name="content">The marker's content.</param>
        /// <param name="gcapLastNumbers">Each table's highest run number in <c>gcap</c>.</param>
        /// <param name="tables">The tables, one per run to number.</param>
        /// <returns>The content to swap in, with each table's last number raised, and the numbers in the order asked.</returns>
        public static (MarkerContent Reserved, IReadOnlyList<int> Numbers) Reserve(MarkerContent content, IReadOnlyDictionary<string, int> gcapLastNumbers, IReadOnlyList<string> tables)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentNullException.ThrowIfNull(gcapLastNumbers);
            ArgumentNullException.ThrowIfNull(tables);
            var runs = new Dictionary<string, MarkerRuns>(content.Runs, StringComparer.Ordinal);
            var numbers = new List<int>(tables.Count);
            foreach (var table in tables)
            {
                var current = runs.GetValueOrDefault(table);
                var next = checked(Math.Max(current?.LastRunNumber ?? 0, gcapLastNumbers.GetValueOrDefault(table)) + 1);
                runs[table] = current == null ? new MarkerRuns(next, null, null) : current with { LastRunNumber = next };
                numbers.Add(next);
            }
            return (content with { Runs = runs }, numbers);
        }
    }
}
