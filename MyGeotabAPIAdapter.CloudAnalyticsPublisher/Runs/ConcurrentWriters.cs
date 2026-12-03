using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Two live copies of one adapter service. Each stream is read in manifest-id order, and its cursor moves to the
    /// last id read: with one copy per service, the service's batches commit in id order. Two copies of a service,
    /// possible only with the adapter's <c>DisableMachineNameValidation</c> on, can commit out of order: one copy can
    /// hold id x in an open transaction while the other commits a later id, and a cycle that read to the later id would
    /// move the cursor past x for good. So while two copies run, the cycles hold the tables that service writes, and
    /// resume them once one copy remains.
    /// <para>A copy is live when its writer status is enabled, records no clean stop, and was refreshed within
    /// <see cref="WriterGaps.StaleHeartbeat"/> by the database's clock, the window of the stale-heartbeat warning: a
    /// crashed copy holds its service at most that long after its last heartbeat, and a clean stop releases it at once.
    /// Only the services of the published streams count; the maintenance service writes no published table.</para>
    /// </summary>
    public static class ConcurrentWriters
    {
        static readonly HashSet<string> StreamServices = GcapStreamCatalog.Streams.Select(stream => stream.ServiceId).ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// Each streamed service with two or more live copies, with their machines in ordinal order.
        /// </summary>
        /// <param name="statuses">Every writer status.</param>
        /// <param name="databaseUtcNow">The database's clock, which stamps the heartbeats.</param>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> Find(IReadOnlyList<WriterStatusRow> statuses, DateTime databaseUtcNow) =>
            Live(statuses, databaseUtcNow).Where(entry => entry.Value.Count >= 2).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        /// <summary>
        /// Each streamed service with a live copy, with the live copies' machines in ordinal order.
        /// </summary>
        /// <param name="statuses">Every writer status.</param>
        /// <param name="databaseUtcNow">The database's clock, which stamps the heartbeats.</param>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> Live(IReadOnlyList<WriterStatusRow> statuses, DateTime databaseUtcNow)
        {
            ArgumentNullException.ThrowIfNull(statuses);
            var limit = databaseUtcNow - WriterGaps.StaleHeartbeat;
            return statuses
                .Where(status => StreamServices.Contains(status.ServiceId) && status.Enabled && status.StoppedUtc == null && status.HeartbeatUtc >= limit)
                .GroupBy(status => status.ServiceId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(status => status.MachineName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        }

        /// <summary>
        /// The tables <paramref name="serviceId"/> writes, in catalog order.
        /// </summary>
        public static IReadOnlyList<string> Tables(string serviceId) =>
            GcapStreamCatalog.Streams.Where(stream => string.Equals(stream.ServiceId, serviceId, StringComparison.Ordinal)).Select(stream => stream.TableName).ToList();

        /// <summary>
        /// Names for the log: <c>A</c>, <c>A and B</c>, <c>A, B and C</c>.
        /// </summary>
        internal static string List(IReadOnlyList<string> names) => names.Count <= 1
            ? string.Concat(names)
            : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
    }
}
