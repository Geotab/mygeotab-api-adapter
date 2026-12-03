using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Streams;
using System.Collections.Concurrent;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// Reads what the start-up checks compare: <c>gcap</c>'s state, the marker, the manifest rows the marker names, the
    /// identity, the oldest version row, and what the destination holds under each name of a pending cycle that will be
    /// finished from its files or its announcement. It only reads.
    /// </summary>
    public sealed class GenerationCheckReader
    {
        /// <summary>How many of a pending cycle's names are looked up at once.</summary>
        public const int ProbeParallelism = 4;

        readonly IPublisherStateStore state;
        readonly IManifestStore manifest;
        readonly ISourceStateReader source;
        readonly MarkerStore markers;
        readonly IDestination destination;

        /// <summary>
        /// Initializes a new instance of the <see cref="GenerationCheckReader"/> class.
        /// </summary>
        public GenerationCheckReader(IPublisherStateStore state, IManifestStore manifest, ISourceStateReader source, MarkerStore markers, IDestination destination)
        {
            this.state = state;
            this.manifest = manifest;
            this.source = source;
            this.markers = markers;
            this.destination = destination;
        }

        /// <summary>
        /// Reads the checks' inputs.
        /// </summary>
        /// <param name="sourceName">Today's <c>_publisher_source</c>.</param>
        /// <param name="confirmationSetting"><c>OverrideSettings:ConfirmNewGeneration</c>, or null.</param>
        /// <param name="cancellationToken">Cancels the reads.</param>
        /// <exception cref="StartupRefusedException">The marker can't be read, or <c>gcap</c>'s pending records were
        /// edited.</exception>
        public async Task<GenerationCheckInputs> ReadAsync(string sourceName, string? confirmationSetting, CancellationToken cancellationToken)
        {
            var instance = await state.ReadInstanceAsync(cancellationToken);
            var pending = await state.ReadPendingAsync(cancellationToken);
            var progress = await state.ReadStreamProgressAsync(cancellationToken);
            MarkerRead? marker;
            try
            {
                marker = await markers.ReadAsync(cancellationToken);
            }
            catch (MarkerFormatException exception)
            {
                throw new StartupRefusedException($"The marker at {destination.Description} can't be read: {exception.Message} If the settings point at the wrong destination, correct them; otherwise put back the marker's last good copy.", exception);
            }

            var rows = new Dictionary<long, ManifestEntry>();
            if (marker != null)
            {
                var ids = marker.Content.Streams.Values.Select(stream => stream.LastConsumed.Id)
                    .Concat(marker.Content.Runs.Values.Where(runs => runs.MaxTagFingerprint != null).Select(runs => runs.MaxTag!.Value))
                    .Distinct()
                    .Order();
                foreach (var id in ids)
                {
                    if (await manifest.ReadEntryAsync(id, cancellationToken) is ManifestEntry row)
                    {
                        rows[id] = row;
                    }
                }
            }
            var issuedIdentity = await manifest.ReadIssuedIdentityAsync(cancellationToken);
            var oldestVersionRowUtc = await source.ReadClearFingerprintAsync(cancellationToken);

            var states = new ConcurrentDictionary<string, DestinationFileState>(StringComparer.Ordinal);
            var pendingCycle = GenerationChecks.ClassifyPendingCycle(instance, pending, marker);
            if (pendingCycle.NeedsProbe)
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = ProbeParallelism, CancellationToken = cancellationToken };
                await Parallel.ForEachAsync(pendingCycle.Cycle!.Files, options, async (file, token) => states[file.FilePath] = await destination.GetFileAsync(file.FilePath, token));
            }

            return new GenerationCheckInputs(instance, pending, progress, marker, rows, issuedIdentity, oldestVersionRowUtc, sourceName, confirmationSetting, states);
        }
    }
}
