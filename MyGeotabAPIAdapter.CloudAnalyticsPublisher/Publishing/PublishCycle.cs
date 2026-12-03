using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Generations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Runs;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup;
using NLog;
using System.Globalization;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Publishing
{
    /// <summary>
    /// The publish cycle. It prepares on its first run and after any failed one (start-up steps 9 to 13), then checks for a
    /// clear of the adapter database, registers the runs due at its start (the snapshots due on an interval and the repairs
    /// the purge summaries need), builds its files, and commits them. A clear while the publisher runs stops it, and its
    /// next start handles the clear.
    /// <para>The build holds the services that ran on two copies at the cycle's start. A copy that started after that
    /// read could have committed a batch the build read while another copy held a lower id open; and that other copy
    /// may have committed it and stopped cleanly by the commit, as in a rolling deploy. So before the commit the
    /// statuses are read again, and if a service is held now that wasn't, or has a live copy on a machine that wasn't
    /// live at the start, or a writer status on such a machine whose heartbeat or clean stop is at or after the start's
    /// clock (a copy that started, wrote and stopped within the build) or whose start is (a copy that wrote and was
    /// restarted with the service switched off within the build), and the build holds anything of its tables, the build
    /// is discarded and the cycle ends to be built again at once. The next start holds the service while two copies
    /// run, or reads it as usual once the other has stopped, its batches committed. The adapter records a copy's writer
    /// status before that copy writes any batch, so the second read sees every copy whose batch the build could have
    /// read.</para>
    /// </summary>
    public sealed class PublishCycle : IPublishCycle
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly CyclePreparation preparation;
        readonly CycleStartRuns startRuns;
        readonly CycleBuilder builder;
        readonly CycleCommitter committer;
        readonly IPublisherStateStore state;
        readonly ISourceStateReader source;

        // The marker as the last successful run left it; null until the preparation succeeds, and after a failed run.
        MarkerRead? marker;

        // Whether a preparation has succeeded in this process. From then on a clear is the running publisher's to stop
        // for, even when a failed run makes the next one prepare again: its next start handles the clear, with every
        // start-up step.
        bool prepared;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublishCycle"/> class.
        /// </summary>
        /// <param name="preparation">Start-up steps 9 to 13.</param>
        /// <param name="startRuns">The runs due at a cycle's start.</param>
        /// <param name="builder">Builds a cycle's files.</param>
        /// <param name="committer">Commits them.</param>
        /// <param name="state"><c>gcap</c>'s state, for the clear check.</param>
        /// <param name="source">The adapter database's clear fingerprint.</param>
        public PublishCycle(CyclePreparation preparation, CycleStartRuns startRuns, CycleBuilder builder, CycleCommitter committer, IPublisherStateStore state, ISourceStateReader source)
        {
            ArgumentNullException.ThrowIfNull(preparation);
            ArgumentNullException.ThrowIfNull(startRuns);
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(committer);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(source);
            this.preparation = preparation;
            this.startRuns = startRuns;
            this.builder = builder;
            this.committer = committer;
            this.state = state;
            this.source = source;
        }

        /// <inheritdoc/>
        /// <exception cref="StartupRefusedException">The preparation refused to go on.</exception>
        /// <exception cref="PublisherStopException">The adapter database was cleared, or another writer changed the
        /// destination.</exception>
        public async Task<CycleOutcome> RunAsync(CancellationToken cancellationToken)
        {
            if (marker == null && prepared)
            {
                await CheckForClearAsync(cancellationToken);
            }
            var current = marker ?? await preparation.PrepareAsync(cancellationToken);
            prepared = true;
            // Until this run succeeds, the next one prepares again.
            marker = null;
            await CheckForClearAsync(cancellationToken);
            // Before anything is built, so no swap lands between the cycle's record and its announcement.
            var start = await startRuns.RegisterAsync(current, cancellationToken);
            current = start.Marker;
            var built = await builder.BuildAsync(current, start.HeldServices, cancellationToken);
            var started = await StartedSinceAsync(start, built.Build, cancellationToken);
            if (started.Count > 0)
            {
                // Nothing is recorded: the next run builds again from the registration's marker.
                marker = current;
                foreach (var (serviceId, machines) in started)
                {
                    logger.Info($"{serviceId} started on {ConcurrentWriters.List(machines)} while the cycle was built; the cycle is built again.");
                }
                return CycleOutcome.Rebuild;
            }
            marker = await committer.CommitAsync(built.Build, cancellationToken);
            Log(built);
            if (built.StoppedAtCap)
            {
                return CycleOutcome.StoppedAtCap;
            }
            return IsEmpty(built.Build) ? CycleOutcome.NothingToDo : CycleOutcome.Published;
        }

        // The services whose tables the build holds files or effects of, and that a copy started on since the start's
        // read: held now and not then, or, on a machine that wasn't live then, live now, or with an enabled writer
        // status whose heartbeat or clean stop is at or after the start's clock, so a copy that started, wrote and
        // stopped within the build counts too, or with any writer status whose start is at or after it; each with
        // the machines that weren't live at the start. A copy with the service switched off writes no batch of it, so
        // its heartbeat doesn't count; but a copy that wrote and was then restarted with the service switched off,
        // within the build, leaves only a switched-off status, whose start moved while its heartbeat alone never moves
        // it. Every time compared is the database's. A build with nothing to record has nothing to discard.
        async Task<IReadOnlyList<(string ServiceId, IReadOnlyList<string> Machines)>> StartedSinceAsync(CycleStart start, CycleBuild build, CancellationToken cancellationToken)
        {
            if (build.DataFiles.Count == 0 && build.Effects.Streams.Count == 0 && build.Effects.Runs.Count == 0)
            {
                return [];
            }
            var statuses = await state.ReadWriterStatusesAsync(cancellationToken);
            var databaseUtcNow = await source.ReadDatabaseUtcNowAsync(cancellationToken);
            var held = ConcurrentWriters.Find(statuses, databaseUtcNow);
            var liveNow = ConcurrentWriters.Live(statuses, databaseUtcNow);
            var writtenSince = statuses
                .Where(status => ConcurrentWriters.Tables(status.ServiceId).Count > 0
                    && ((status.Enabled && (status.HeartbeatUtc >= start.DatabaseUtcNow || status.StoppedUtc >= start.DatabaseUtcNow)) || status.StartedUtc >= start.DatabaseUtcNow))
                .GroupBy(status => status.ServiceId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(status => status.MachineName).ToList(), StringComparer.Ordinal);
            var started = new List<(string ServiceId, IReadOnlyList<string> Machines)>();
            foreach (var serviceId in liveNow.Keys.Union(writtenSince.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var live = liveNow.GetValueOrDefault(serviceId) ?? [];
                var liveAtStart = start.LiveCopies.GetValueOrDefault(serviceId) ?? [];
                var machines = live.Concat(writtenSince.GetValueOrDefault(serviceId) ?? [])
                    .Where(machine => liveAtStart.Contains(machine, StringComparer.Ordinal) == false)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                var newlyHeld = held.ContainsKey(serviceId) && start.HeldServices.ContainsKey(serviceId) == false;
                if (machines.Count == 0 && newlyHeld == false)
                {
                    continue;
                }
                var tables = ConcurrentWriters.Tables(serviceId);
                if (build.DataFiles.Any(file => tables.Contains(file.TableName, StringComparer.Ordinal))
                    || build.Effects.Streams.Any(stream => string.Equals(stream.ServiceId, serviceId, StringComparison.Ordinal))
                    || build.Effects.Runs.Any(run => tables.Contains(run.TableName, StringComparer.Ordinal)))
                {
                    started.Add((serviceId, machines.Count > 0 ? machines : live));
                }
            }
            return started;
        }

        // Each cycle first: the reset that the adapter's clear script calls, or a clear fingerprint other than the one the
        // start recorded.
        async Task CheckForClearAsync(CancellationToken cancellationToken)
        {
            var instance = await state.ReadInstanceAsync(cancellationToken);
            if (instance.ResetPending)
            {
                throw new PublisherStopException("The adapter database was cleared while the publisher ran: its clear script reset gcap. The publisher stops, and its next start publishes the cleared database under a new generation.");
            }
            if (instance.ClearFingerprintUtc is DateTime recorded)
            {
                var oldest = await source.ReadClearFingerprintAsync(cancellationToken);
                if (oldest != recorded)
                {
                    throw new PublisherStopException($"The adapter database's oldest MyGeotabVersionInfo2 row ({(oldest is DateTime time ? Time(time) : "none")}) is no longer the one recorded at the start ({Time(recorded)}): the database was cleared or replaced while the publisher ran. The publisher stops, and its next start checks the database again.");
                }
            }
        }

        void Log(BuiltCycle built)
        {
            var build = built.Build;
            var backlog = built.Backlogs.Count == 0
                ? "none"
                : string.Join(", ", built.Backlogs.Select(stream => stream.HeldService is string held
                    ? $"{stream.TableName} (held: two copies of {held})"
                    : $"{stream.TableName} {Number((long)stream.OldestEntryAge.TotalSeconds)} s{(stream.Due ? string.Empty : " (waiting for its delay)")}"));
            if (IsEmpty(build))
            {
                logger.Debug($"The publish cycle found nothing to publish. Backlog: {backlog}.");
                return;
            }
            var rows = build.DataFiles.Sum(file => file.Built.RowCount);
            var bytes = build.DataFiles.Sum(file => file.Built.SizeBytes);
            var published = build.PublishesNothing
                ? "A publish cycle applied its progress without publishing a file: manifest entries without rows, or runs past periods with none"
                : $"Cycle {Number(build.CycleNumber)} published {Number(build.DataFiles.Count)} file(s), {Number(rows)} row(s) and {Number(bytes)} byte(s), with {Number(build.Events.Count)} other event(s), in log {Number(build.LogNumber)}";
            logger.Info($"{published}{(built.StoppedAtCap ? ", and stopped at its cap with work left" : string.Empty)}. Backlog at its start: {backlog}.");
        }

        // Nothing to publish and nothing to apply.
        static bool IsEmpty(CycleBuild build) => build.PublishesNothing && build.Effects.IsEmpty;

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

        static string Time(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
    }
}
