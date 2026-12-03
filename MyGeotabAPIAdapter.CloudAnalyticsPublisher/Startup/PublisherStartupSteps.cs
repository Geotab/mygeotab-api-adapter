using Dapper;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Configuration;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Coordination;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Destinations;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Output;
using MyGeotabAPIAdapter.CloudAnalyticsPublisher.Sql;
using MyGeotabAPIAdapter.Database;
using MyGeotabAPIAdapter.Database.DataAccess;
using NLog;

namespace MyGeotabAPIAdapter.CloudAnalyticsPublisher.Startup
{
    /// <summary>
    /// Interface for the start-up steps the service runs in order once the settings (step 1) have been read: the working
    /// directory, 2-8, then the destination's probe, step 9's first part. The publish cycle's preparation runs steps 9 to
    /// 13 after them.
    /// </summary>
    public interface IStartupSteps
    {
        /// <summary>
        /// Before step 2: the working directory, created, locked against a second publisher and probed for a write.
        /// Disposing the result releases the lock.
        /// </summary>
        /// <exception cref="StartupRefusedException">Another publisher uses it, or it can't be created or written.</exception>
        IDisposable PrepareWorkingDirectory();

        /// <summary>
        /// Step 2: the adapter database's and gcap's versions. Returns the adapter database's version it confirmed, which
        /// the published files carry.
        /// </summary>
        /// <exception cref="StartupRefusedException">A version doesn't match, or couldn't be read.</exception>
        string CheckDatabaseVersions();

        /// <summary>
        /// Steps 3-6: the rights, the declarations and, on SQL Server, the reads that seek by hint and their indexes, the source
        /// and the retirement utility, on one connection whose reads wait at most the lock timeout. Returns the source name.
        /// </summary>
        /// <exception cref="StartupRefusedException">A right is missing, the login has a right it must not have, a declaration doesn't match, SQL Server can't run a hinted read for want of an index, or there's no source.</exception>
        Task<string> CheckDatabaseAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Step 7: the lease.
        /// </summary>
        /// <exception cref="StartupRefusedException">Another publisher holds it, or it can't be taken.</exception>
        Task<PublisherLease> TakeLeaseAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Step 8: the coordinator, whose first tick runs before this returns. Disposing the result stops it.
        /// </summary>
        Task<IAsyncDisposable> StartCoordinatorAsync(PublisherLease lease, CancellationToken cancellationToken);

        /// <summary>
        /// Step 9, its first part: the destination, built from the settings and probed. The marker and the generation
        /// checks come after it, with the publish cycle.
        /// </summary>
        /// <exception cref="StartupRefusedException">The destination can't be built, reached or written as the publisher
        /// needs.</exception>
        Task<IDestination> PrepareDestinationAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// The <see cref="IStartupSteps"/>. Nothing is written to the database before step 7.
    /// </summary>
    public sealed class PublisherStartupSteps : IStartupSteps
    {
        readonly Logger logger = LogManager.GetCurrentClassLogger();
        readonly PublisherSettings settings;
        readonly IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context;
        readonly IDatabaseValidator adapterDatabaseValidator;
        readonly IGcapDatabaseValidator gcapDatabaseValidator;
        readonly IPublisherLeaseStore leaseStore;
        readonly ReadGate gate;
        readonly IPublisherStopper stopper;
        readonly IDestinationFactory destinationFactory;
        readonly TimeProvider timeProvider;

        /// <summary>
        /// Initializes a new instance of the <see cref="PublisherStartupSteps"/> class.
        /// </summary>
        public PublisherStartupSteps(PublisherSettings settings, IGenericDatabaseUnitOfWorkContext<AdapterDatabaseUnitOfWorkContext> context, IDatabaseValidator adapterDatabaseValidator, IGcapDatabaseValidator gcapDatabaseValidator, IPublisherLeaseStore leaseStore, ReadGate gate, IPublisherStopper stopper, IDestinationFactory destinationFactory, TimeProvider timeProvider)
        {
            this.settings = settings;
            this.context = context;
            this.adapterDatabaseValidator = adapterDatabaseValidator;
            this.gcapDatabaseValidator = gcapDatabaseValidator;
            this.leaseStore = leaseStore;
            this.gate = gate;
            this.stopper = stopper;
            this.destinationFactory = destinationFactory;
            this.timeProvider = timeProvider;
        }

        /// <inheritdoc/>
        public IDisposable PrepareWorkingDirectory() => WorkingDirectoryCheck.Prepare(settings.WorkingDirectory);

        /// <inheritdoc/>
        public string CheckDatabaseVersions()
        {
            DatabaseVersionCheck.Check(adapterDatabaseValidator, gcapDatabaseValidator);
            return DatabaseValidator.RequiredDatabaseVersion;
        }

        /// <inheritdoc/>
        public async Task<string> CheckDatabaseAsync(CancellationToken cancellationToken)
        {
            var providerType = settings.DatabaseProviderType;
            await using var connection = await PublisherConnections.OpenAsync(context);
            await using var transaction = await PublisherConnections.BeginWithLockTimeoutAsync(connection, providerType, cancellationToken);

            var missingRights = await RightsCheck.CheckAsync(connection, transaction, providerType, cancellationToken);
            if (missingRights.Count > 0)
            {
                throw new StartupRefusedException("The publisher's login lacks rights it needs on the adapter database. The publisher's schema scripts grant them to its role:", missingRights);
            }
            var excessRights = await RightsCheck.FindExcessRightsAsync(connection, transaction, providerType, cancellationToken);
            if (excessRights.Count > 0)
            {
                throw new StartupRefusedException("The publisher's login has rights it must not have. Give it only the rights in the README's section 6.3:", excessRights);
            }
            await CompatibilityLevelCheck.CheckAsync(connection, transaction, providerType, cancellationToken);
            var mismatches = await DeclarationCheck.CheckAsync(connection, transaction, providerType, TableDeclarations.All, cancellationToken);
            if (mismatches.Count > 0)
            {
                throw new StartupRefusedException("The adapter database's tables don't match what this publisher reads. Check that the adapter database is at this release's version:", mismatches);
            }
            var seekIndexes = await SeekIndexCheck.CheckAsync(connection, transaction, providerType, cancellationToken);
            if (seekIndexes.Refusals.Count > 0)
            {
                throw new StartupRefusedException("SQL Server can't run some of the publisher's reads, which tell it to seek through an index the adapter database lacks:", seekIndexes.Refusals);
            }
            foreach (var warning in seekIndexes.Warnings)
            {
                logger.Warn(warning);
            }
            var sourceName = await SourceNameReader.ReadAsync(connection, transaction, providerType, cancellationToken);
            var newestVersion = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(SourceStateReader.NewestAdapterDatabaseVersionText(providerType), null, transaction, PublisherStateStore.CommandTimeoutSeconds, cancellationToken: cancellationToken));
            if (string.Equals(newestVersion, DatabaseValidator.RequiredDatabaseVersion, StringComparison.Ordinal) == false)
            {
                // A cross-check: the adapter's validator checks the version row with the highest id, as this read does, so
                // the two should never disagree.
                logger.Warn($"The adapter database's newest version row says {newestVersion ?? "nothing"}, though its version check passed against {DatabaseValidator.RequiredDatabaseVersion}. The published files carry {DatabaseValidator.RequiredDatabaseVersion}.");
            }
            var retirementWarning = RetirementUtilityCheck.GetWarning(await RetirementUtilityCheck.CheckAsync(connection, transaction, providerType, cancellationToken), providerType);
            if (retirementWarning != null)
            {
                logger.Warn(retirementWarning);
            }
            await transaction.CommitAsync(cancellationToken);
            return sourceName;
        }

        /// <inheritdoc/>
        public async Task<PublisherLease> TakeLeaseAsync(CancellationToken cancellationToken)
        {
            var lease = new PublisherLease(leaseStore);
            await lease.TakeAsync(PublisherLease.CreateIdentity(), settings.DisableMachineNameValidation, cancellationToken);
            return lease;
        }

        /// <inheritdoc/>
        public async Task<IAsyncDisposable> StartCoordinatorAsync(PublisherLease lease, CancellationToken cancellationToken)
        {
            var leaseId = lease.LeaseId ?? throw new InvalidOperationException("The lease hasn't been taken.");
            var coordinator = new MaintenanceCoordinator(leaseStore, leaseId, gate, stopper, timeProvider);
            await coordinator.StartAsync(cancellationToken);
            return coordinator;
        }

        /// <inheritdoc/>
        public Task<IDestination> PrepareDestinationAsync(CancellationToken cancellationToken) => DestinationCheck.PrepareAsync(destinationFactory, cancellationToken);

    }
}
