using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs
{
    /// <summary>
    /// Start-up step 12's re-export request (<c>PublisherSettings:Reexport</c>), after the table switches. A request id
    /// that the instance row doesn't hold gets a run of each named table under the current generation: an unpartitioned
    /// table's snapshot, which reads it whole, or a partitioned table's export of everything under <c>All</c>, or from the
    /// request's date. Each run takes a new number, so its files' names are new even when no batch has committed since an
    /// earlier export. Every number is reserved in one marker swap, then the runs are inserted and the id recorded as the
    /// last registered in one transaction, so a crash can't leave the request half registered and the rest taken for run:
    /// after a crash at the swap, the next start registers it whole, under new numbers. The id the instance row holds,
    /// which a clear's reset keeps, has run already, and does nothing.
    /// <para>A new request that names a switched-off table refuses the start-up: the table's run would never run, and the
    /// request would count as run.</para>
    /// </summary>
    public sealed class ReexportRequests
    {
        static readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly IPublisherStateStore state;
        readonly RunRegistrar registrar;
        readonly FirstStartPlanner scope;
        readonly ReexportSettings request;
        readonly IReadOnlyDictionary<string, bool> switches;

        /// <summary>
        /// Initializes a new instance of the <see cref="ReexportRequests"/> class.
        /// </summary>
        /// <param name="state"><c>gcap</c>'s state, for the last request registered.</param>
        /// <param name="registrar">Registers the request's runs.</param>
        /// <param name="scope">Makes each run, within the request's scope.</param>
        /// <param name="request">The request, as the settings set it.</param>
        /// <param name="switches">Each table's switch, as the settings set it.</param>
        /// <exception cref="ArgumentException">The request's scope is <c>None</c>, or it has an id and names no
        /// table.</exception>
        public ReexportRequests(IPublisherStateStore state, RunRegistrar registrar, FirstStartPlanner scope, ReexportSettings request, IReadOnlyDictionary<string, bool> switches)
        {
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(registrar);
            ArgumentNullException.ThrowIfNull(scope);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Tables);
            ArgumentNullException.ThrowIfNull(request.From);
            ArgumentNullException.ThrowIfNull(switches);
            // As the settings refuse them, so every request registers a run of each table it names.
            if (request.From.Kind == ExportStartKind.None)
            {
                throw new ArgumentException("A re-export request reads everything or from a date, never nothing.", nameof(request));
            }
            if (request.RequestId != null && request.Tables.Count == 0)
            {
                throw new ArgumentException($"Re-export request '{request.RequestId}' names no table.", nameof(request));
            }
            this.state = state;
            this.registrar = registrar;
            this.scope = scope;
            this.request = request;
            this.switches = switches;
        }

        /// <summary>
        /// Registers the request, unless there's none or it has run already.
        /// </summary>
        /// <param name="marker">The marker as last read or written.</param>
        /// <param name="cancellationToken">Cancels the work; what's done stays done, and harmless.</param>
        /// <returns>The marker the registration left; <paramref name="marker"/> itself when it registered nothing.</returns>
        /// <exception cref="StartupRefusedException">A new request names a switched-off table: nothing is
        /// registered.</exception>
        /// <exception cref="PublisherStopException">Another writer changed the marker.</exception>
        /// <exception cref="InvalidOperationException">The request was registered after it was read: nothing is
        /// registered again.</exception>
        public async Task<MarkerRead> ApplyAsync(MarkerRead marker, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(marker);
            if (request.RequestId is not string id)
            {
                return marker;
            }
            if (string.Equals((await state.ReadInstanceAsync(cancellationToken)).LastReexportRequestId, id, StringComparison.Ordinal))
            {
                logger.Info($"Re-export request '{id}' has run already, so it does nothing. A new PublisherSettings:Reexport:RequestId exports its tables again.");
                return marker;
            }
            var tables = TableDeclarations.All.Where(table => request.Tables.Contains(table.TableName, StringComparer.Ordinal)).ToList();
            var off = tables.Where(table => switches.GetValueOrDefault(table.TableName) == false).Select(table => table.TableName).ToList();
            if (off.Count != 0)
            {
                throw new StartupRefusedException($"Re-export request '{id}' names tables that PublisherSettings:Tables switches off ({string.Join(", ", off)}), whose runs would never run. Switch them on, or take them out of PublisherSettings:Reexport:Tables.");
            }

            var requests = new List<RunRequest>();
            foreach (var table in tables)
            {
                if (await scope.RequestAsync(table, RunReasons.Reexport, request.From, null, id, cancellationToken) is RunRequest run)
                {
                    requests.Add(run);
                }
            }
            var registered = await registrar.RegisterAsync(marker, requests, RunConsumption.None with { ReexportRequestId = id }, cancellationToken);
            logger.Info(Describe(id, registered.Runs));
            return registered.Marker;
        }

        string Describe(string id, IReadOnlyList<NewExportRun> runs)
        {
            var reads = request.From.Date is DateOnly date
                ? $"its exports from {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
                : "reading all its tables hold";
            var registered = string.Join(", ", runs.Select(run => $"{run.Request.Kind.ToString().ToLowerInvariant()} run {run.RunNumber.ToString(CultureInfo.InvariantCulture)} of {run.Request.TableName}"));
            return $"Registered re-export request '{id}', {reads}: {registered}. The same id at a later start does nothing.";
        }
    }
}
