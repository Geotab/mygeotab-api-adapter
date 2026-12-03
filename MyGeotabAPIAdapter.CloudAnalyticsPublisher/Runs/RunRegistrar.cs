using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Runs as a registration left them, with the marker that holds their numbers.
    /// </summary>
    public sealed record RegisteredRuns(MarkerRead Marker, IReadOnlyList<NewExportRun> Runs);

    /// <summary>
    /// Registers runs: their numbers reserved in the marker in one swap, then their rows inserted, registered, in one
    /// <c>gcap</c> transaction, which also deletes the purge summaries and writer gaps they consume and changes the open
    /// writer-gap repairs' bounds. A crash between the two leaves the numbers reserved and unused, which costs nothing:
    /// the registration is made again, under new numbers.
    /// Registrations happen only between cycles, at start-up or at a cycle's start before anything is built, so a swap
    /// never lands between a cycle's record and its announcement.
    /// <para>Each run's tag is fixed here and kept for the whole run (<see cref="PositionTagAsync"/>); a class S table's is
    /// its run number, and a writer-gap repair's waits for its first read.</para>
    /// </summary>
    public sealed class RunRegistrar
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly IManifestStore manifest;
        readonly MarkerStore markers;
        readonly ICycleFaults faults;

        /// <summary>
        /// Initializes a new instance of the <see cref="RunRegistrar"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state.</param>
        /// <param name="manifest">The manifest, for the tags.</param>
        /// <param name="markers">The destination's marker.</param>
        /// <param name="faults">The crash tests' seam.</param>
        public RunRegistrar(IPublisherStateStore state, IManifestStore manifest, MarkerStore markers, ICycleFaults faults)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(manifest);
            ArgumentNullException.ThrowIfNull(markers);
            ArgumentNullException.ThrowIfNull(faults);
            this.state = state;
            this.manifest = manifest;
            this.markers = markers;
            this.faults = faults;
        }

        /// <summary>
        /// Registers <paramref name="requests"/>, in order.
        /// </summary>
        /// <param name="marker">The marker as last read or written.</param>
        /// <param name="requests">The runs to register; none leaves the marker alone.</param>
        /// <param name="cancellationToken">Cancels the registration; what's done stays done, and harmless.</param>
        /// <returns>The marker holding the numbers, and the runs as inserted.</returns>
        /// <exception cref="ArgumentException">A request names a run that can't be.</exception>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        public Task<RegisteredRuns> RegisterAsync(MarkerRead marker, IReadOnlyList<RunRequest> requests, CancellationToken cancellationToken) => RegisterAsync(marker, requests, [], cancellationToken);

        /// <summary>
        /// Registers <paramref name="requests"/> as the other overload does, and deletes the purge summaries
        /// <paramref name="consumedSummaryIds"/> names in the runs' insert transaction: those the runs repair, and those
        /// that need no repair. With no request it deletes the summaries alone, and leaves the marker as it was.
        /// </summary>
        /// <exception cref="ArgumentException">A request names a run that can't be.</exception>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        /// <exception cref="InvalidOperationException">A summary is gone: nothing is inserted or deleted.</exception>
        public Task<RegisteredRuns> RegisterAsync(MarkerRead marker, IReadOnlyList<RunRequest> requests, IReadOnlyList<long> consumedSummaryIds, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(consumedSummaryIds);
            return RegisterAsync(marker, requests, new RunConsumption(consumedSummaryIds, [], []), cancellationToken);
        }

        /// <summary>
        /// Registers <paramref name="requests"/> as the first overload does, and applies <paramref name="consumption"/> in
        /// the runs' insert transaction: the purge summaries and writer gaps it deletes, the open writer-gap repairs whose
        /// bounds it changes, the skipped keys it lowers, the tables it switches, the runs it replaces and the re-export
        /// request it records. With no request it applies the consumption alone, and leaves the marker as it was.
        /// </summary>
        /// <exception cref="ArgumentException">A request names a run that can't be, or of a table the consumption switches
        /// off, or the consumption changes a repair's bounds twice or below its start, switches a table twice, or
        /// replaces a run twice.</exception>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        /// <exception cref="InvalidOperationException">A summary or a writer gap is gone, a repair is no longer open, a
        /// switched table's row or runs aren't as read, a replaced run is no longer unfinished, or the re-export request is
        /// recorded already: nothing is inserted, deleted or changed.</exception>
        public async Task<RegisteredRuns> RegisterAsync(MarkerRead marker, IReadOnlyList<RunRequest> requests, RunConsumption consumption, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            ArgumentNullException.ThrowIfNull(requests);
            ArgumentNullException.ThrowIfNull(consumption);
            consumption.Validate();
            if (consumption.SwitchedOff.FirstOrDefault(off => requests.Any(request => string.Equals(request.TableName, off.TableName, StringComparison.Ordinal))) is { } refused)
            {
                throw new ArgumentException($"A registration can't register a run of {refused.TableName} and switch it off.", nameof(requests));
            }
            if (requests.Count == 0)
            {
                await state.RegisterRunsAsync([], consumption, cancellationToken);
                return new RegisteredRuns(marker, []);
            }
            foreach (var request in requests)
            {
                request.Validate();
            }

            var lastNumbers = await state.ReadLastRunNumbersAsync(cancellationToken);
            var (content, numbers) = RunNumbers.Reserve(marker.Content, lastNumbers, requests.Select(request => request.TableName).ToList());
            var reserved = await markers.SwapAsync(marker, content, cancellationToken);
            faults.Reached(FaultPoint.RunsReserved);

            var cursors = (await state.ReadStreamProgressAsync(cancellationToken)).ToDictionary(row => (row.TableName, row.ServiceId), row => row.LastConsumedId);
            var unfinished = await state.ReadUnfinishedRunsAsync(cancellationToken);
            var runs = new List<NewExportRun>(requests.Count);
            for (var index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                var tag = request.TagFixedWhenReading
                    ? 0
                    : GcapStreamCatalog.Streams.FirstOrDefault(stream => string.Equals(stream.TableName, request.TableName, StringComparison.Ordinal)) is GcapStream stream
                        ? await PositionTagAsync(manifest, stream, reserved.Content, cursors.GetValueOrDefault((stream.TableName, stream.ServiceId)), unfinished, cancellationToken)
                        : numbers[index];
                runs.Add(new NewExportRun(request, numbers[index], reserved.Content.Generation, tag));
            }
            await state.RegisterRunsAsync(runs, consumption, cancellationToken);
            faults.Reached(FaultPoint.RunsRegistered);
            foreach (var run in runs)
            {
                logger.Info($"Registered {Describe(run)}.");
            }
            return new RegisteredRuns(reserved, runs);
        }

        /// <summary>
        /// A streamed table's tag, P: the highest of its stream's cursor, its highest manifest id, the last id of any of its
        /// batches the adapter's safety net purged unread, and every tag its runs carry (the marker's highest published tag,
        /// and the unfinished runs'). Each is, or came from, an id the stream has committed, and the stream's batches are
        /// written one at a time, so any change after this read carries a higher id and supersedes the run's copy. And no
        /// copy the run publishes ranks below an older one: a batch purged unread, or an earlier run's, can carry an id above
        /// the cursor that no manifest row holds any more.
        /// <para>For a location table, the tag holds only because a run's pages of it read processed rows only
        /// (<c>AdapterReadSql</c>, <c>ReadShape.Paged</c>): an update to a row that commits after a page read it is then the
        /// location service's processing update, which the stream publishes. Pages that also read unprocessed rows would need
        /// this tag looked at again.</para>
        /// </summary>
        internal static async Task<long> PositionTagAsync(IManifestStore manifest, GcapStream stream, MarkerContent marker, long cursor, IReadOnlyList<ExportRunRow> unfinished, CancellationToken cancellationToken)
        {
            var highest = await manifest.ReadHighestIdAsync(stream.TableName, stream.ServiceId, cancellationToken) ?? 0;
            var purged = await manifest.ReadHighestPurgedIdAsync(stream.TableName, stream.ServiceId, cancellationToken) ?? 0;
            var published = marker.Runs.GetValueOrDefault(stream.TableName)?.MaxTag ?? 0;
            var registered = unfinished.Where(run => string.Equals(run.TableName, stream.TableName, StringComparison.Ordinal)).Select(run => run.PositionTag).DefaultIfEmpty(0).Max();
            return Math.Max(Math.Max(cursor, highest), Math.Max(purged, Math.Max(published, registered)));
        }

        static string Describe(NewExportRun run)
        {
            var request = run.Request;
            var number = run.RunNumber.ToString(CultureInfo.InvariantCulture);
            var tag = request.TagFixedWhenReading ? "its tag fixed when it starts reading" : $"tag {run.PositionTag.ToString(CultureInfo.InvariantCulture)}";
            return $"{request.Kind.ToString().ToLowerInvariant()} run {number} of {request.TableName} ({request.Reason}), {tag}";
        }
    }
}
