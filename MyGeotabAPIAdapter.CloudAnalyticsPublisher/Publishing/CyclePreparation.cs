using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using MyGeotabAPIAdapter.Database;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// Start-up steps 9 to 13, which the publish cycle runs before its first build and again after any failed run, so
    /// their passing failures back off and retry like a cycle's while the lease and the coordinator keep running:
    /// <list type="number">
    /// <item>the generation checks; a pending cycle finished or discarded; a new generation started (steps 9 to 11);</item>
    /// <item>the missing stream progress rows, and the missing published-table rows, switched as set; then, after a
    /// restore, the unfinished runs registered again; then the tables whose switch changed, switched, and a new re-export
    /// request registered (step 12);</item>
    /// <item>the destination's temporary files and the working directory's cycle folders deleted (step 13);</item>
    /// <item>then every stream's consumed manifest rows purged, and the clear fingerprint the checks passed recorded for
    /// the cycles' check.</item>
    /// </list>
    /// A refusal, such as a stop and ask, throws a <see cref="StartupRefusedException"/>, which ends the publisher. Every
    /// step is safe to repeat.
    /// </summary>
    public sealed class CyclePreparation
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly GenerationStep generation;
        readonly IPublisherStateStore state;
        readonly RestoredRuns restored;
        readonly TableSwitches switches;
        readonly ReexportRequests reexports;
        readonly PendingCycleFinisher finisher;
        readonly IDestination destination;
        readonly string workingDirectory;
        readonly ICycleFaults faults;

        /// <summary>
        /// Initializes a new instance of the <see cref="CyclePreparation"/> class.
        /// </summary>
        /// <param name="generation">Steps 9 to 11.</param>
        /// <param name="state"><c>gcap</c>'s state.</param>
        /// <param name="restored">After a restore, the unfinished runs.</param>
        /// <param name="switches">Each table's switch, for a table with no published-table row and for the switches.</param>
        /// <param name="reexports">The re-export request.</param>
        /// <param name="finisher">Purges the consumed manifest rows.</param>
        /// <param name="destination">The destination, for its temporary files.</param>
        /// <param name="workingDirectory">Where the cycles' folders go.</param>
        /// <param name="faults">The crash tests' seam.</param>
        public CyclePreparation(GenerationStep generation, IPublisherStateStore state, RestoredRuns restored, TableSwitches switches, ReexportRequests reexports, PendingCycleFinisher finisher, IDestination destination, string workingDirectory, ICycleFaults faults)
        {
            ArgumentNullException.ThrowIfNull(generation);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(restored);
            ArgumentNullException.ThrowIfNull(switches);
            ArgumentNullException.ThrowIfNull(reexports);
            ArgumentNullException.ThrowIfNull(finisher);
            ArgumentNullException.ThrowIfNull(destination);
            ArgumentException.ThrowIfNullOrEmpty(workingDirectory);
            ArgumentNullException.ThrowIfNull(faults);
            this.generation = generation;
            this.state = state;
            this.restored = restored;
            this.switches = switches;
            this.reexports = reexports;
            this.finisher = finisher;
            this.destination = destination;
            this.workingDirectory = workingDirectory;
            this.faults = faults;
        }

        /// <summary>
        /// Runs the steps.
        /// </summary>
        /// <returns>The marker as they leave it, for the first cycle.</returns>
        /// <exception cref="StartupRefusedException">A stop and ask, the seam's precondition unmet, a marker or
        /// <c>gcap</c> state that can't be read, or a new re-export request naming a switched-off table.</exception>
        public async Task<MarkerRead> PrepareAsync(CancellationToken cancellationToken)
        {
            var result = await generation.RunAsync(cancellationToken);
            var marker = result.Marker ?? throw new InvalidOperationException("The generation checks passed without a marker at the destination.");

            await state.EnsureStreamProgressAsync(GcapStreamCatalog.Streams, cancellationToken);
            await state.EnsurePublishedTablesAsync(switches.Switches, cancellationToken);
            faults.Reached(FaultPoint.StreamProgressEnsured);
            if (result.Decision.GcapBehindMarker)
            {
                marker = await restored.ApplyAsync(marker, cancellationToken);
            }
            marker = await switches.ApplyAsync(marker, cancellationToken);
            marker = await reexports.ApplyAsync(marker, cancellationToken);

            // Step 13 comes after step 10, which may need a pending cycle's local copies.
            await DestinationCheck.CleanUpAsync(destination, cancellationToken);
            var deleted = LocalCopies.DeleteCycleDirectories(workingDirectory);
            if (deleted > 0)
            {
                logger.Info($"Deleted {deleted.ToString(CultureInfo.InvariantCulture)} cycle folder(s) an earlier run left in the working directory.");
            }

            await finisher.PurgeAsync(cancellationToken);
            await state.RecordClearFingerprintAsync(result.ClearFingerprintUtc, cancellationToken);
            return marker;
        }
    }
}
