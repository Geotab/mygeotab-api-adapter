using MyGeotabAPIAdapter.Database.Models;

namespace MyGeotabAPIAdapter
{
    /// <summary>
    /// Decides which rows of the PostgreSQL Level 2 maintenance view, <c>vwStatsForLevel2DBMaintenance</c>, are rebuilt.
    /// </summary>
    public static class PostgreSqlLevel2IndexSelection
    {
        /// <summary>
        /// Whether the index in <paramref name="row"/> should be rebuilt.
        /// <para>
        /// The view measures an index with pgstattuple, which reads it in full, only where its estimate from the catalog cannot rule it out. Every other row carries that estimate, designed to be an upper bound on the bloat ratio, and not a measurement. So a rebuild never rests on the estimate: only a measured ratio over <paramref name="bloatRatioThreshold"/> causes one, however high an estimated ratio may be.
        /// </para>
        /// </summary>
        /// <param name="row">The view's row for the index.</param>
        /// <param name="bloatRatioThreshold">The bloat ratio (free space / index size, 0..1) that a measured ratio must exceed.</param>
        /// <param name="indexSizeThresholdBytes">The size, in bytes, that the index must exceed.</param>
        /// <returns><c>true</c> if the ratio was measured, exceeds <paramref name="bloatRatioThreshold"/>, and the index is larger than <paramref name="indexSizeThresholdBytes"/>.</returns>
        public static bool ShouldReindex(DbvwStatForLevel2DBMaintenance_PG row, double bloatRatioThreshold, long indexSizeThresholdBytes)
        {
            return row.IndexBloatRatioMeasured && row.IndexBloatRatio > bloatRatioThreshold && row.IndexSize > indexSizeThresholdBytes;
        }
    }
}
