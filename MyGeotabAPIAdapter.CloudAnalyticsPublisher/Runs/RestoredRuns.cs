using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Start-up step 12 after a restore, before the table switches. When the marker holds cycles this database never
    /// applied, the database was restored from a backup, and its unfinished runs' chunks and parts may be published past
    /// the backup, under the names their numbers and chunk numbers would use again. So every unfinished run is abandoned
    /// and registered again under a new number, in one registration: the numbers reserved in one marker swap, then the new
    /// runs inserted and the old ones abandoned in one transaction. A new run reads on from where this database stands,
    /// as the old one would have: the same table, kind, reason, request, cutoff, keys, stamps, gap and next period, from
    /// its first chunk with nothing to resume after, so an export reads the period it was in again, from that period's
    /// start. Its tag is fixed afresh, never below the old one's, so its copies rank above any the old run published past
    /// the backup, which stay at the destination as duplicates. Its owed events are any new run's: an export's start,
    /// under its new number, and a repair's gap, which a consumer may then see twice. Until a cycle applies, the next
    /// start still finds the database behind and registers the new runs again, which costs only numbers: none of their
    /// names was used.
    /// </summary>
    public sealed class RestoredRuns
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly RunRegistrar registrar;

        /// <summary>
        /// Initializes a new instance of the <see cref="RestoredRuns"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the unfinished runs.</param>
        /// <param name="registrar">Registers the runs again.</param>
        public RestoredRuns(IPublisherStateStore state, RunRegistrar registrar)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(registrar);
            this.state = state;
            this.registrar = registrar;
        }

        /// <summary>
        /// Registers every unfinished run again under a new number, abandoning it.
        /// </summary>
        /// <param name="marker">The marker as last read or written.</param>
        /// <param name="cancellationToken">Cancels the work; what's done stays done, and harmless.</param>
        /// <returns>The marker the registration left; <paramref name="marker"/> itself when no run is unfinished.</returns>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        /// <exception cref="InvalidOperationException">A run finished after it was read: nothing is registered.</exception>
        public async Task<MarkerRead> ApplyAsync(MarkerRead marker, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            var unfinished = (await state.ReadUnfinishedRunsAsync(cancellationToken)).OrderBy(run => run.TableName, StringComparer.Ordinal).ThenBy(run => run.RunNumber).ToList();
            if (unfinished.Count == 0)
            {
                return marker;
            }
            var requests = unfinished.Select(run => new RunRequest(run.TableName, run.Kind, run.Reason, run.RequestId, run.CutoffFrom, run.KeyMin, run.KeyMax, run.StampMin, run.StampMax, run.NextPeriodStart, run.GapDetail)).ToList();
            var replaced = unfinished.Select(run => new RunKey(run.TableName, run.RunNumber)).ToList();
            var registered = await registrar.RegisterAsync(marker, requests, RunConsumption.None with { Replaced = replaced }, cancellationToken);
            var runs = unfinished.Select((run, index) => $"{run.Kind.ToString().ToLowerInvariant()} run {Number(run.RunNumber)} of {run.TableName} as run {Number(registered.Runs[index].RunNumber)}");
            logger.Warn($"Registered this database's unfinished runs again under new numbers, as it was restored from a backup: {string.Join(", ", runs)}. The old runs are abandoned; their files published after the backup stay at the destination, as duplicates.");
            return registered.Marker;
        }

        static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
