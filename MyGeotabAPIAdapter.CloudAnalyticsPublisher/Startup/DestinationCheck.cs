using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// The destination's start-up checks: step 9's probe and step 13's sweep of the temporary files a crash left there.
    /// </summary>
    public static class DestinationCheck
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Builds the destination and probes it.
        /// </summary>
        /// <exception cref="StartupRefusedException">It can't be built, reached or written as the publisher needs, or the
        /// probe failed for a passing reason; the message says which.</exception>
        public static async Task<IDestination> PrepareAsync(IDestinationFactory factory, CancellationToken cancellationToken)
        {
            IDestination destination;
            try
            {
                destination = factory.Create();
            }
            catch (DestinationException exception)
            {
                throw new StartupRefusedException($"The destination can't be used: {exception.Message}", exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Whatever the settings check missed, such as a name the storage client can't make an address of.
                throw new StartupRefusedException($"The destination can't be built from its settings: {exception.GetType().Name}: {exception.Message}", exception);
            }
            try
            {
                await destination.ProbeAsync(cancellationToken);
            }
            catch (DestinationException exception)
            {
                var retry = exception.IsPermanent ? string.Empty : " The failure looks passing, so starting again later may succeed.";
                throw new StartupRefusedException($"The destination, {destination.Description}, can't be used: {exception.Message}{retry}", exception);
            }
            logger.Info($"The destination, {destination.Description}, answered its probe.");
            return destination;
        }

        /// <summary>
        /// Deletes the temporary files a crash left on the destination. A failure is logged and the start goes on: a
        /// temporary file is never a published name, and the next start sweeps again.
        /// </summary>
        public static async Task CleanUpAsync(IDestination destination, CancellationToken cancellationToken)
        {
            try
            {
                var deleted = await destination.DeleteLeftoverTemporaryFilesAsync(cancellationToken);
                if (deleted > 0)
                {
                    logger.Info($"Deleted {deleted.ToString(CultureInfo.InvariantCulture)} temporary file(s) an earlier run left on the destination.");
                }
            }
            catch (DestinationException exception)
            {
                logger.Warn($"Couldn't delete the temporary files an earlier run left on the destination: {exception.Message} They're never published names; the next start tries again.");
            }
        }
    }
}
