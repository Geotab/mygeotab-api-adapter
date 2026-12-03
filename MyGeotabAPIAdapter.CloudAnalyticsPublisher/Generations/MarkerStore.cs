using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations
{
    /// <summary>
    /// The marker as read: its content, and the store's own version of it, which a swap names as its condition.
    /// </summary>
    /// <param name="Content">The content.</param>
    /// <param name="StoreVersion">The destination's version: an ETag, or on the local destination the SHA-256 of the bytes.</param>
    public sealed record MarkerRead(MarkerContent Content, string StoreVersion);

    /// <summary>
    /// Reads and writes the destination's marker. Every write sets a new write id, raises the content's version and
    /// stamps the time and this publisher's version. A write whose condition fails is checked before it counts as a
    /// conflict: the marker is read again, and if it holds the write id just written, the write committed and a retry
    /// met it. Anything else means another writer changed the marker, and the publisher stops at once. A write that
    /// fails any other way has an unknown outcome, so its caller reads the marker before its next step.
    /// </summary>
    public sealed class MarkerStore
    {
        readonly IDestination destination;
        readonly string publisherVersion;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="MarkerStore"/> class.
        /// </summary>
        /// <param name="destination">The destination whose marker this is.</param>
        /// <param name="publisherVersion">This publisher's version, recorded with every write.</param>
        /// <param name="timeProvider">The clock that stamps each write.</param>
        public MarkerStore(IDestination destination, string publisherVersion, TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentException.ThrowIfNullOrEmpty(publisherVersion);
            ArgumentNullException.ThrowIfNull(timeProvider);
            this.destination = destination;
            this.publisherVersion = publisherVersion;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// Reads the marker, or null if there's none.
        /// </summary>
        /// <exception cref="MarkerFormatException">The marker can't be read.</exception>
        public async Task<MarkerRead?> ReadAsync(CancellationToken cancellationToken)
        {
            var state = await destination.ReadMarkerAsync(cancellationToken);
            return state == null ? null : new MarkerRead(MarkerContent.Parse(state.Content), state.Version);
        }

        /// <summary>
        /// Creates the marker, only if there's none: the first write a generation's reservation makes on a new destination.
        /// </summary>
        /// <param name="content">The content; its write id, version, time and publisher version are set here.</param>
        /// <param name="cancellationToken">Cancels the write.</param>
        /// <returns>The marker as written.</returns>
        /// <exception cref="PublisherStopException">Another publisher created a marker first.</exception>
        public async Task<MarkerRead> CreateAsync(MarkerContent content, CancellationToken cancellationToken)
        {
            var written = Stamp(content, 1);
            try
            {
                var storeVersion = await destination.CreateMarkerAsync(written.ToBytes(), cancellationToken);
                return new MarkerRead(written, storeVersion);
            }
            catch (MarkerConflictException exception)
            {
                return await OwnWriteOrStopAsync(written, $"Another publisher created the marker at {destination.Description} first", exception, cancellationToken);
            }
        }

        /// <summary>
        /// Replaces the marker, only if it's still the one read.
        /// </summary>
        /// <param name="current">The marker as last read or written.</param>
        /// <param name="next">The new content; its write id, version, time and publisher version are set here.</param>
        /// <param name="cancellationToken">Cancels the write.</param>
        /// <returns>The marker as written.</returns>
        /// <exception cref="PublisherStopException">Another writer changed the marker since it was read.</exception>
        public async Task<MarkerRead> SwapAsync(MarkerRead current, MarkerContent next, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(current);
            var written = Stamp(next, checked(current.Content.Version + 1));
            try
            {
                var storeVersion = await destination.ReplaceMarkerAsync(written.ToBytes(), current.StoreVersion, cancellationToken);
                return new MarkerRead(written, storeVersion);
            }
            catch (MarkerConflictException exception)
            {
                return await OwnWriteOrStopAsync(written, $"The marker at {destination.Description} changed under this publisher, which expected its version {current.Content.Version.ToString(CultureInfo.InvariantCulture)}", exception, cancellationToken);
            }
        }

        async Task<MarkerRead> OwnWriteOrStopAsync(MarkerContent written, string conflict, MarkerConflictException exception, CancellationToken cancellationToken)
        {
            MarkerRead? found;
            try
            {
                found = await ReadAsync(cancellationToken);
            }
            catch (MarkerFormatException formatException)
            {
                throw new PublisherStopException($"{conflict}, and the marker there now can't be read: {formatException.Message}", exception);
            }
            if (found != null && string.Equals(found.Content.WriteId, written.WriteId, StringComparison.Ordinal))
            {
                // The write committed; the store's retry met it.
                return found;
            }
            var now = found == null
                ? "and now there's no marker at all"
                : $"and it's now version {found.Content.Version.ToString(CultureInfo.InvariantCulture)} of generation {found.Content.Generation.ToString(CultureInfo.InvariantCulture)}, written by publisher {found.Content.PublisherVersion} at {MarkerContent.FormatTime(found.Content.UpdatedUtc)}";
            throw new PublisherStopException($"{conflict}, {now}. Something else writes to this destination: make sure only one publisher, for one adapter database, publishes to it.", exception);
        }

        MarkerContent Stamp(MarkerContent content, long version)
        {
            ArgumentNullException.ThrowIfNull(content);
            return content with
            {
                WriteId = MarkerContent.NewWriteId(),
                Version = version,
                UpdatedUtc = timeProvider.GetUtcNow().UtcDateTime,
                PublisherVersion = publisherVersion,
            };
        }
    }
}
