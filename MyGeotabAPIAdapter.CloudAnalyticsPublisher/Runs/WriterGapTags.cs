using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// A writer-gap repair's tag, fixed as it starts reading once its gap has ended: its stream's highest manifest id,
    /// when that's above every position the stream used before the cycle. Copies at those positions may predate the
    /// writes the repair recovers, so its copies must outrank them. The cycle's own stream files can't: they're read
    /// after the gap ended, so a batch they consume may carry the repair's tag too. The stream's batches are written one
    /// at a time, so any change after its highest id is read carries a higher one, and every write the repair recovers
    /// is older; two copies at that id, read in this cycle or a later one, differ only when a higher position supersedes
    /// both. It's the stream's own highest id, not the manifest's: another stream's can be issued after this stream's
    /// batch in flight took a lower one, whose change the repair wouldn't see. Until the stream has a batch above every
    /// position it used before the cycle, the repair waits.
    /// </summary>
    public static class WriterGapTags
    {
        /// <summary>
        /// The highest position <paramref name="stream"/> used before the cycle: its cursor as <c>gcap</c> holds it, its
        /// last consumed entry as the marker holds it, and every tag its table's runs carry, published or not.
        /// </summary>
        /// <param name="stream">The stream.</param>
        /// <param name="marker">The marker the cycle builds after.</param>
        /// <param name="cursor">The stream's cursor in <c>gcap</c> as the cycle started.</param>
        /// <param name="unfinished">The unfinished runs, of any table.</param>
        public static long UsedPosition(GcapStream stream, MarkerContent marker, long cursor, IReadOnlyList<ExportRunRow> unfinished)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(marker);
            ArgumentNullException.ThrowIfNull(unfinished);
            var consumed = marker.Streams.GetValueOrDefault(stream.TableName)?.LastConsumed.Id ?? 0;
            var published = marker.Runs.GetValueOrDefault(stream.TableName)?.MaxTag ?? 0;
            var tagged = unfinished.Where(run => string.Equals(run.TableName, stream.TableName, StringComparison.Ordinal)).Select(run => run.PositionTag).DefaultIfEmpty(0).Max();
            return Math.Max(Math.Max(cursor, consumed), Math.Max(published, tagged));
        }

        /// <summary>
        /// The tag a writer-gap repair takes as it starts reading, or null while it waits.
        /// </summary>
        /// <param name="highest">Its stream's highest manifest id, read before the repair starts; null when it has
        /// none.</param>
        /// <param name="used">The highest position the stream has used (<see cref="UsedPosition"/>).</param>
        public static long? Release(long? highest, long used) => highest > used ? highest : null;
    }
}
